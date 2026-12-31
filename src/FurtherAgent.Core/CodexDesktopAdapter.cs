using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// Prefer an explicitly shared owner, then desktop IPC, then the native background
// adapter. No path overwrites a writer lock or edits Codex history/configuration.
public sealed class CodexDesktopAdapter : IAgentAdapter
{
    private const string DesktopPipeName = "codex-ipc";
    private readonly string home;
    private readonly NamedPipeClientStream pipe = new(".", DesktopPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode>> pending = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly object gate = new();
    private string clientId = "initializing-client";
    private string? sessionId, owner;
    private JsonNode? state;
    private long revision;
    private readonly SemaphoreSlim answerWrites = new(1, 1);
    private readonly HashSet<string> submittedQuestions = [];
    private Task? reader;
    private TaskCompletionSource<SessionView>? snapshot;
    private volatile CodexBackgroundSession? background;
    private string? sharedEndpoint;
    private CodexLiveSession? live;
    private string? loginId;
    private volatile bool observed = true;
    private sealed class DesktopPipeUnavailable(Exception? cause = null)
        : IOException("无法连接 Codex 桌面。请在 B 上以同一 Windows 用户打开 Codex。", cause);
    private readonly CodexLiteCatalog? lite;
    public static CodexDesktopAdapter Lite(string directory)
    {
        Directory.CreateDirectory(directory);
        // Migrate legacy links before the first phone connects.
        CodexLiteLogin.Prepare(directory);
        return new CodexDesktopAdapter(directory, new CodexLiteCatalog(directory));
    }
    private CodexDesktopAdapter(string directory, CodexLiteCatalog catalog) : this(directory) => lite = catalog;
    public AgentInfo Info => lite is not null
        ? new("codex", "Codex Lite", true, "独立 CLI 会话", true, true, CanWorkspaces: true, DedicatedChat: true, CanReportFailures: true)
        : new("codex", "Codex 桌面", true, "普通启动即可接入 · 支持工作空间、原会话和新会话", true, true, CanWorkspaces: true);
    public event Action<SessionView>? Changed;
    public event Action<string>? Faulted;
    public event Action<SessionCompletion>? Completed;
    public event Action<SessionFailure>? Failed;
    internal bool ReportsCompletion => live is not null || background is not null;
    internal bool HasSharedSubscription => lite is null && live is not null;
    internal CodexLiteCatalog? LiteCatalog => lite;
    internal bool ReadyForLiteReset => lite is not null && background?.ReadyForReset == true;
    public void SetObserved(bool value)
    {
        observed = value;
        background?.SetObserved(value);
        live?.SetObserved(value);
    }
    public CodexDesktopAdapter(string? codexHome = null) => home = codexHome ??
        Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    internal string GeneratedImagesRoot => Path.Combine(home, "generated_images");

    public Task<IReadOnlyList<WorkspaceInfo>> WorkspacesAsync(CancellationToken ct) =>
        lite is null ? new CodexWorkspaces(home).ListAsync(ct) : Task.FromResult<IReadOnlyList<WorkspaceInfo>>(lite.Workspaces());
    public Task<WorkspaceDirectories> BrowseDirectoriesAsync(string path, CancellationToken ct) => Task.FromResult(CodexWorkspaces.Browse(path, ct));
    public Task<WorkspaceInfo> AddWorkspaceAsync(string id, string path, string folder, CancellationToken ct) => new CodexWorkspaces(home).AddAsync(id, path, folder, ct);
    public Task<SessionInfo> CreateAsync(string id, string title, string cwd, CancellationToken ct) =>
        lite is null ? new CodexWorkspaces(home).CreateAsync(id, title, cwd, ct) : lite.OpenAsync(id, cwd, title == "lite:reset", ct);

    public async Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken ct)
    {
        if (lite is not null) return lite.Sessions();
        var internalIds = CodexDesktopSidebar.ReadInternalIds(home);
        IReadOnlyList<SessionInfo>? sessions = null;
        if (Directory.Exists(home))
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await using var server = await CodexAppServer.OpenAsync(home, deadline.Token);
                sessions = await CodexSessionCatalog.ReadNativeAsync(server, internalIds, deadline.Token);
                sessions = await CodexSessionCatalog.IncludeEmptyAsync(server, home, sessions, internalIds, deadline.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or JsonException or InvalidOperationException or OperationCanceledException)) { }
        }
        sessions ??= await ReadStoredSessionsAsync(internalIds, ct);
        ct.ThrowIfCancellationRequested();

        var projectless = CodexDesktopSidebar.ReadProjectlessIds(home);
        return projectless.Count == 0 ? sessions : sessions.Select(session => projectless.Contains(session.Id)
            ? session with { IsProjectless = true }
            : session).ToArray();
    }

    private async Task<IReadOnlyList<SessionInfo>> ReadStoredSessionsAsync(IReadOnlySet<string> internalIds, CancellationToken ct)
    {
        var file = Path.Combine(home, "session_index.jsonl");
        if (!File.Exists(file)) throw new IOException("没有找到 Codex 会话索引。请先在此 Windows 用户下打开 Codex 并创建会话。");
        var entries = new Dictionary<string, SessionInfo>();
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(stream);
        while (await r.ReadLineAsync(ct) is { } line)
        {
            try
            {
                var item = JsonNode.Parse(line);
                var id = item?["id"]?.GetValue<string>();
                if (id is not null) entries[id] = new(id, Text(item!["thread_name"]), Text(item["updated_at"]));
            }
            catch (System.Text.Json.JsonException) { /* Concurrent partial last line. */ }
        }
        return CodexSessionCatalog.Enrich(home, entries.Values.Where(session => !internalIds.Contains(session.Id)))
            .OrderByDescending(x => x.SortTime).ThenBy(x => x.Id).Take(300).ToArray();
    }
    private async Task ConnectAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (reader is not null)
        {
            if (reader.IsCompleted) throw new IOException("Codex 桌面连接已断开，请重新连接远端设备。");
            return;
        }
        if (IsDesktopPipeMissing()) throw new DesktopPipeUnavailable();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try { await pipe.ConnectAsync(timeout.Token); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (OperationCanceledException or IOException or UnauthorizedAccessException))
        { throw new DesktopPipeUnavailable(ex); }
        reader = ReadLoopAsync();
        var result = await RequestAsync("initialize", new { clientType = "furtheragent" }, 0, ct, targeted: false);
        clientId = result["result"]!["clientId"]!.GetValue<string>();
    }

    internal static bool IsDesktopPipeMissing()
    {
        if (!OperatingSystem.IsWindows()) return false;
        // Newer desktops do not always start this listener. A known-absent pipe can
        // use stored history immediately, while an inconclusive check still tries IPC.
        try { return !Directory.EnumerateFiles(@"\\.\pipe\", DesktopPipeName).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    public async Task<SessionView> AttachAsync(string id, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out _)) throw new ArgumentException("会话 ID 无效。");
        if (lite is not null && !lite.Sessions().Any(s => s.Id == id))
            throw new IOException("此对话已重置，请重新选择工作区。");
        var endpoint = lite is null ? CodexSharedDesktop.Endpoint(home) : null;
        string? currentLogin = lite is null ? null : CodexLiteLogin.Prepare(home);
        if (background is { } existing)
        {
            if (existing.View.Id == id && (existing.Writing || (lite is not null
                ? loginId == currentLogin : string.IsNullOrWhiteSpace(endpoint) && IsDesktopPipeMissing())))
                return existing.AttachCached(ct);
            if (existing.Writing) throw new IOException("当前会话仍在运行，请等待任务结束。");
            background = null;
            await existing.DisposeAsync();
        }
        if (lite is not null) return await OpenBackgroundAsync(id, currentLogin, ct);
        if (live is not null && sessionId == id)
        {
            if (endpoint == sharedEndpoint || !live.ReadyForRelease)
                return await live.AttachAsync(sharedEndpoint!, ct);
            await ReleaseSharedAsync();
        }
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            if (live is not null && sessionId != id)
            {
                await live.DisposeAsync();
                live = null;
            }
            if (live is not null) return await live.AttachAsync(endpoint, ct);
            var connected = new CodexLiveSession(id);
            connected.Changed += view => { if (ReferenceEquals(live, connected)) Changed?.Invoke(view); };
            connected.Faulted += error => { if (ReferenceEquals(live, connected)) Faulted?.Invoke(error); };
            connected.Completed += completion => Completed?.Invoke(completion);
            live = connected;
            connected.SetObserved(observed);
            try
            {
                var view = await connected.AttachAsync(endpoint, ct);
                sessionId = id;
                sharedEndpoint = endpoint;
                return view;
            }
            catch { live = null; await connected.DisposeAsync(); throw; }
        }
        try { await ConnectAsync(ct); }
        catch (DesktopPipeUnavailable) when (OperatingSystem.IsWindows())
        {
            return await OpenBackgroundAsync(id, null, ct);
        }
        string discoveredOwner = await CodexThreadActivation.ActivateAsync(id, CodexThreadActivation.Open, async token =>
        {
            var discovered = await RequestAsync("thread-owner-discovery", new { hostId = "local", conversationId = id },
                1, token, false, timeoutMs: 2000, allowMissingOwner: true);
            return Text(discovered["resultType"]) == "error" ? null
                : discovered["handledByClientId"]?.GetValue<string>() ?? throw new IOException("桌面返回的会话宿主无效。");
        }, ct);
        lock (gate)
        {
            if (sessionId == id && owner == discoveredOwner && state is not null && reader?.IsCompleted == false)
                return ToView(state);
        }
        if (sessionId is not null) await FollowAsync(false, ct);
        lock (gate)
        {
            sessionId = id; owner = discoveredOwner; state = null; revision = 0;
            snapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        await FollowAsync(true, ct);
        try { return await snapshot.Task.WaitAsync(TimeSpan.FromSeconds(15), ct); }
        catch (TimeoutException) { throw new IOException("桌面会话已打开，但未及时收到快照，请稍后重新选择该会话。"); }
    }

    private async Task<SessionView> OpenBackgroundAsync(string id, string? currentLogin, CancellationToken ct)
    {
        var session = await CodexBackgroundSession.OpenAsync(home, id, ct, lite: lite is not null);
        session.Changed += view => { if (ReferenceEquals(background, session)) Changed?.Invoke(view); };
        session.Completed += completion => Completed?.Invoke(completion);
        session.Failed += failure => Failed?.Invoke(failure);
        session.Faulted += error => { if (ReferenceEquals(background, session)) Faulted?.Invoke(error); };
        background = session;
        sessionId = id;
        loginId = currentLogin;
        session.SetObserved(observed);
        return session.View;
    }

    private async Task ReleaseSharedAsync()
    {
        if (live is not { } subscription || lite is not null) return;
        live = null;
        sharedEndpoint = null;
        await subscription.UnsubscribeAsync();
        await subscription.DisposeAsync();
    }

    // Serialized with controller mutations by SharedAgentHub.Entry. A surviving
    // WebSocket alone does not mean that the launched desktop still uses it.
    internal async Task CheckSharedOwnerAsync(CancellationToken ct)
    {
        if (!HasSharedSubscription || !live!.ReadyForRelease ||
            observed && sharedEndpoint == CodexSharedDesktop.Endpoint(home)) return;
        await ReleaseSharedAsync();
        if (observed && sessionId is { } id) Changed?.Invoke(await AttachAsync(id, ct));
    }

    private Task FollowAsync(bool following, CancellationToken ct) => WriteAsync(Json.Node(new
    {
        type = "broadcast", method = "thread-stream-following-changed", sourceClientId = clientId, version = 1,
        targetClientIds = owner is null ? null : new[] { owner },
        @params = new { conversationId = sessionId, hostId = "local", following }
    }), ct);
    private async Task<JsonNode> RequestAsync(string method, object args, int version, CancellationToken ct, bool targeted = true,
        int timeoutMs = 25000, bool allowMissingOwner = false)
    {
        string id = Guid.NewGuid().ToString();
        var source = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = source;
        try
        {
            await WriteAsync(Json.Node(new { type = "request", requestId = id, sourceClientId = clientId,
                method, @params = args, version, targetClientId = targeted ? owner : null, timeoutMs }), ct);
            var reply = await source.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs + 3000), ct);
            if (Text(reply["resultType"]) != "success" &&
                !(allowMissingOwner && Text(reply["resultType"]) == "error" && Text(reply["error"]) == "no-client-found"))
                throw CodexSubmissionReceipt.RequestError(Text(reply["error"]));
            return reply;
        }
        finally { pending.TryRemove(id, out _); }
    }
    private async Task WriteAsync(JsonNode node, CancellationToken ct)
    {
        await writes.WaitAsync(ct);
        try { await Frames.WriteAsync(pipe, node, ct); }
        finally { writes.Release(); }
    }
    private async Task ReadLoopAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                var m = await Frames.ReadDesktopAsync(pipe, lifetime.Token);
                switch (Text(m["type"]))
                {
                    case "response":
                        if (pending.TryGetValue(Text(m["requestId"]), out var source)) source.TrySetResult(m);
                        break;
                    case "client-discovery-request":
                        await WriteAsync(Json.Node(new { type = "client-discovery-response", requestId = Text(m["requestId"]), response = new { canHandle = false } }), lifetime.Token);
                        break;
                    case "broadcast": await BroadcastAsync(m); break;
                }
            }
        }
        catch (Exception ex)
        {
            foreach (var source in pending.Values) source.TrySetException(new IOException("Codex 桌面连接已断开。", ex));
            snapshot?.TrySetException(ex);
            if (!lifetime.IsCancellationRequested) Faulted?.Invoke("Codex 桌面连接已断开：" + ex.Message);
        }
    }
    private async Task BroadcastAsync(JsonNode m)
    {
        var p = m["params"];
        if (Text(p?["conversationId"]) != sessionId || Text(p?["hostId"]) != "local") return;
        if (m["targetClientIds"] is JsonArray targets && !targets.Any(t => Text(t) == clientId)) return;
        if (Text(m["method"]) == "thread-stream-following-status-requested") { await FollowAsync(true, lifetime.Token); return; }
        if (Text(m["method"]) != "thread-stream-state-changed" || Text(m["sourceClientId"]) != owner) return;
        if (m["version"]?.GetValue<int>() is not (11 or 13)) throw new IOException("不兼容的 Codex 桌面流协议版本，需要更新适配器。");
        var change = p!["change"]!;
        bool resync = false;
        SessionView? view = null;
        lock (gate)
        {
            if (Text(change["type"]) == "snapshot") state = change["conversationState"]!.DeepClone();
            else if (Text(change["type"]) == "patches" && state is not null && change["baseRevision"]!.GetValue<long>() == revision)
            {
                try { StatePatches.Apply(state, change["patches"]!.AsArray()); }
                catch { state = null; resync = true; }
            }
            else resync = true;
            if (!resync && state is not null)
            {
                revision = change["revision"]!.GetValue<long>();
                view = ToView(state);
            }
        }
        if (resync) { await FollowAsync(false, lifetime.Token); await FollowAsync(true, lifetime.Token); return; }
        if (view is not null) { snapshot?.TrySetResult(view); Changed?.Invoke(view); }
    }
    public async Task<AgentSettings> SettingsAsync(CancellationToken ct)
    {
        await RefreshLiteLoginAsync(ct);
        if (live is { } liveSession) return await liveSession.SettingsAsync(ct);
        if (background is { } local) return await local.SettingsAsync(ct);
        JsonNode? value;
        lock (gate)
        {
            value = state?.DeepClone();
        }
        if (value is null) throw new IOException("请先打开会话。");
        string model = Text(value["latestCollaborationMode"]?["settings"]?["model"] ?? value["latestModel"]);
        string provider = Text(value["modelProvider"]);
        string effort = Text(value["latestCollaborationMode"]?["settings"]?["reasoning_effort"] ?? value["latestReasoningEffort"]);
        await using var metadata = await CodexAppServer.OpenAsync(home, ct);
        List<ModelOption> models = [];
        string detail = "读取远端 Codex 模型目录。空闲时修改，后续轮次生效。", usage;
        try { models = await CodexSettingsCatalog.ModelsAsync(metadata, provider, ct); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException && !ct.IsCancellationRequested)
        { detail = "模型列表读取失败，请刷新重试：" + ex.Message; }
        try { usage = CodexSettingsCatalog.Usage(await metadata.CallAsync("account/rateLimits/read", new { }, ct)); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException && !ct.IsCancellationRequested)
        { usage = "套餐限额暂不可用：" + ex.Message; }
        return new(model, provider, Text(value["latestCollaborationMode"]?["mode"]) is "plan" ? "plan" : "default",
            models, models.Count > 0, true, detail, effort, models.Any(m => m.ReasoningEfforts?.Count > 0), usage, true, CodexPermissions.Current(value), true);
    }
    public Task ConfigureAsync(string model, string provider, string mode, CancellationToken ct) => ConfigureAsync(model, provider, mode, null, ct);
    public async Task ConfigureAsync(string model, string provider, string mode, string? reasoningEffort, CancellationToken ct)
    {
        if (live is { } liveSession) { await liveSession.ConfigureAsync(model, provider, mode, reasoningEffort, ct); return; }
        if (background is { } local) { await local.MutateAsync(s => s.ConfigureAsync(model, provider, mode, reasoningEffort, ct), ct); return; }
        lock (gate) _ = RequireLiveState();
        reasoningEffort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim();
        await using var metadata = await CodexAppServer.OpenAsync(home, ct);
        var models = await CodexSettingsCatalog.ModelsAsync(metadata, provider, ct);
        var selected = models.SingleOrDefault(m => m.Id == model.Trim()) ?? throw new ArgumentException("该模型不在远端可用目录中，请刷新后选择。");
        if (reasoningEffort is not null && selected.ReasoningEfforts?.Contains(reasoningEffort) != true)
            throw new ArgumentException("该模型不支持所选思考强度，请刷新后选择。");
        JsonNode collaboration;
        string id;
        lock (gate)
        {
            var value = RequireLiveState();
            if (ToView(value) is { } view && (view.Status == "active" || view.TurnId is not null)) throw new IOException("请等待当前任务结束后修改模型、模式或思考强度。");
            if (string.IsNullOrWhiteSpace(model) || mode is not ("default" or "plan")) throw new ArgumentException("模型或模式无效。");
            id = sessionId!;
            collaboration = value["latestCollaborationMode"]?.DeepClone() ?? throw new IOException("桌面快照缺少协作模式，请升级适配器。");
            collaboration["mode"] = mode;
            collaboration["settings"]!["model"] = model.Trim();
            string previousEffort = Text(collaboration["settings"]!["reasoning_effort"]);
            reasoningEffort = CodexSettingsCatalog.SelectEffort(selected, reasoningEffort, previousEffort);
            collaboration["settings"]!["reasoning_effort"] = reasoningEffort;
            // Let Codex apply its native mode instructions, rather than copying instructions from a different mode.
            collaboration["settings"]!["developer_instructions"] = null;
        }
        var result = await RequestAsync("thread-follower-update-thread-settings", new { conversationId = id,
            threadSettings = new { model = model.Trim(), effort = reasoningEffort, collaborationMode = collaboration }, activeTurnId = (string?)null }, 2, ct);
        if (result["result"]?["applied"]?.GetValue<bool>() != true) throw new IOException("桌面未应用会话设置。");
    }
    public async Task ConfigurePermissionsAsync(string permission, CancellationToken ct)
    {
        if (live is { } liveSession) { await liveSession.ConfigurePermissionsAsync(permission, ct); return; }
        if (background is { } local) { await local.MutateAsync(s => s.ConfigurePermissionsAsync(permission, ct), ct); return; }
        var settings = CodexPermissions.Build(permission);
        string id;
        lock (gate)
        {
            var view = ToView(RequireLiveState());
            if (view.Status == "active" || view.TurnId is not null) throw new IOException("请等待当前任务结束后修改权限。");
            id = sessionId!;
        }
        var result = await RequestAsync("thread-follower-update-thread-settings", new { conversationId = id,
            threadSettings = settings, activeTurnId = (string?)null }, 2, ct);
        if (result["result"]?["applied"]?.GetValue<bool>() != true) throw new IOException("桌面未应用会话权限。");
    }
    public Task SendAsync(string text, CancellationToken ct) => SendMessageAsync(text, false, ct);
    private async Task RefreshLiteLoginAsync(CancellationToken ct)
    {
        // An already-open CLI caches its account. Reopen the same idle thread
        // before submission, never interrupt an active turn or replay a request.
        if (lite is null || sessionId is null || CodexLiteLogin.Prepare(home) == loginId) return;
        if (background?.Writing == true) throw new IOException("桌面登录已更换，请等待当前任务结束后再试。");
        var resumed = await AttachAsync(sessionId, ct);
        Changed?.Invoke(resumed);
    }
    private async Task SendMessageAsync(string text, bool questionReply, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 100000) throw new ArgumentException("消息不能为空或超过 100000 字符。");
        await RefreshLiteLoginAsync(ct);
        if (live is { } liveSession) { await liveSession.SendAsync(text, ct, questionReply); return; }
        if (background is { } local) { await local.MutateAsync(s => s.SendAsync(text, ct, questionReply), ct); return; }
        SessionView view;
        lock (gate) view = ToView(RequireLiveState());
        var request = CodexMessageSubmission.Build(view, text, questionReply);
        string messageId = Text(request.Parameters["clientUserMessageId"] ?? request.Parameters["turnStart"]?["request"]?["clientUserMessageId"]);
        await CodexSubmissionReceipt.WaitAsync(
            RequestAsync(request.Method, request.Parameters, request.Version, ct),
            () => { lock (gate) return sessionId == view.Id && CodexSubmissionReceipt.Contains(state, messageId); }, ct);
    }
    public async Task InterruptAsync(CancellationToken ct)
    {
        if (live is { } liveSession) { await liveSession.InterruptAsync(ct); return; }
        if (background is { } local) { await local.MutateAsync(s => s.InterruptAsync(ct), ct, requireLive: true); return; }
        SessionView view;
        lock (gate) view = ToView(RequireLiveState());
        if (view.Status != "active" || view.TurnId is null) throw new IOException("没有可停止的活动任务。");
        await RequestAsync("thread-follower-interrupt-turn", new { conversationId = sessionId, mode = "user-stop", expectedTurnId = view.TurnId }, 4, ct);
    }
    public async Task RespondAsync(string requestId, string decision, JsonNode? response, CancellationToken ct)
    {
        if (requestId.StartsWith("codex-recovery:", StringComparison.Ordinal)) await RefreshLiteLoginAsync(ct);
        if (live is { } liveSession) { await liveSession.RespondAsync(requestId, decision, response, ct); return; }
        if (background is { } local)
        {
            await local.MutateAsync(s => s.RespondAsync(requestId, decision, response, ct), ct,
                requireLive: !requestId.StartsWith("codex-recovery:", StringComparison.Ordinal) &&
                    !requestId.StartsWith("codex-async:", StringComparison.Ordinal));
            return;
        }
        lock (gate) _ = RequireLiveState();
        if (requestId.StartsWith("codex-recovery:", StringComparison.Ordinal))
        {
            if (decision != "continue") throw new ArgumentException("无效恢复操作。");
            await answerWrites.WaitAsync(ct);
            try
            {
                lock (gate)
                {
                    var view = ToView(RequireLiveState());
                    if (submittedQuestions.Contains(requestId) || view.TurnId is not null ||
                        !view.Prompts.Any(p => p.Id == requestId && p.Kind == CodexRecovery.Kind))
                        throw new IOException("该任务状态已变化，请刷新后再操作。");
                    // Reserve before submission: an uncertain receipt must not replay this action.
                    submittedQuestions.Add(requestId);
                }
                await SendMessageAsync(CodexRecovery.ContinueText, false, ct);
            }
            finally { answerWrites.Release(); }
            return;
        }
        if (requestId.StartsWith("codex-async:", StringComparison.Ordinal))
        {
            await answerWrites.WaitAsync(ct);
            try
            {
                PendingPrompt prompt;
                lock (gate) prompt = !submittedQuestions.Contains(requestId)
                    ? ToView(RequireLiveState()).Prompts.SingleOrDefault(p => p.Id == requestId)
                        ?? throw new IOException("该问题已回答或失效，请刷新。")
                    : throw new IOException("该问题的回答已提交，请等待同步。");
                await SendMessageAsync(CodexQuestions.Reply(prompt, response), true, ct);
                lock (gate) submittedQuestions.Add(requestId);
            }
            finally { answerWrites.Release(); }
            return;
        }
        JsonNode request;
        lock (gate)
            request = state?["requests"]?.AsArray().FirstOrDefault(r => Text(r?["id"]) == requestId)?.DeepClone()
                ?? throw new IOException("该确认已经处理或失效，请刷新状态。");
        string method = Text(request["method"]);
        string follower = method switch
        {
            "item/commandExecution/requestApproval" => "thread-follower-command-approval-decision",
            "item/fileChange/requestApproval" => "thread-follower-file-approval-decision",
            "item/tool/requestUserInput" => "thread-follower-submit-user-input",
            CodexPermissionRequests.Kind => "thread-follower-permissions-request-approval-response",
            _ => throw new IOException("第一版暂不支持此类确认，请在 B 的 Codex 桌面处理。")
        };
        if (method is not ("item/tool/requestUserInput" or CodexPermissionRequests.Kind) && decision is not ("accept" or "decline" or "cancel")) throw new ArgumentException("无效审批决定。");
        var args = new JsonObject { ["conversationId"] = sessionId, ["requestId"] = request["id"]!.DeepClone() };
        if (method == "item/tool/requestUserInput") args["response"] = response?.DeepClone() ?? throw new ArgumentException("需要回答内容。");
        else if (method == CodexPermissionRequests.Kind) args["response"] = CodexPermissionRequests.BuildResponse(request["params"], decision);
        else args["decision"] = decision;
        await RequestAsync(follower, args, 1, ct);
    }
    private JsonNode RequireLiveState()
    {
        return state ?? throw new IOException("请先选择会话。");
    }

    public static SessionView ToView(JsonNode s) => ToView(s, null);

    internal static SessionView ToView(JsonNode s, IReadOnlyDictionary<string, List<ChatEntry>>? projected)
    {
        var turns = s["turnHistory"]?["history"]?["entitiesByKey"] is JsonObject entities
            ? entities.Select(p => p.Value!).OrderBy(t => t["turnStartedAtMs"]?.GetValue<double>() ?? 0).ToArray()
            : s["turns"]?.AsArray().Select(t => t!).ToArray() ?? [];
        var messages = new List<ChatEntry>();
        var ordinaryIds = turns.SelectMany(t => t["items"]?.AsArray() ?? []).Where(i => Text(i?["type"]) == "userMessage")
            .SelectMany(i => new[] { Text(i?["id"]), Text(i?["clientId"]), Text(i?["clientUserMessageId"]) }).Where(id => id.Length > 0).ToHashSet();
        // Keep projected history on the host. Controllers receive bounded pages.
        foreach (var t in turns.Reverse())
        {
            if (projected is not null && projected.TryGetValue(Text(t["id"]), out var previous))
            {
                for (int i = previous.Count - 1; i >= 0; i--) messages.Add(previous[i]);
                continue;
            }
            foreach (var item in (t["items"]?.AsArray() ?? []).Reverse())
            {
                string kind = Text(item?["type"]);
                if (kind == "steeringUserMessage" && (Text(item?["status"]) != "accepted"
                    || ordinaryIds.Contains(Text(item?["serverUserMessageId"])) || ordinaryIds.Contains(Text(item?["clientUserMessageId"])))) continue;
                string content = kind switch
                {
                    "userMessage" => CodexQuestions.DisplayReply(string.Join("\n", item?["content"]?.AsArray().Where(c => Text(c?["type"]) == "text").Select(c => Text(c?["text"])) ?? [])),
                    "steeringUserMessage" => CodexQuestions.DisplayReply(string.Join("\n", item?["input"]?.AsArray().Where(c => Text(c?["type"]) == "text").Select(c => Text(c?["text"])) ?? [])),
                    "agentMessage" => Text(item?["text"]),
                    "error" => CodexRecovery.ErrorText(item),
                    "reasoning" => Text(item?["summary"] ?? item?["text"] ?? item?["content"]),
                    "commandExecution" => Text(item?["command"]) + "\n" + Text(item?["aggregatedOutput"]),
                    "mcpToolCall" => Text(item?["server"]) + "/" + Text(item?["tool"]) + " · " + Text(item?["status"]),
                    "fileChange" => "文件修改 · " + Text(item?["status"]) + "\n" + string.Join("\n", item?["changes"]?.AsArray().Select(c => Text(c?["path"])) ?? []),
                    "contextCompaction" => "上下文已压缩，完整对话记录仍可向上翻阅。",
                    _ => ""
                };
                if (!string.IsNullOrWhiteSpace(content))
                {
                    string? detail = kind is "userMessage" or "steeringUserMessage" or "agentMessage" or "contextCompaction" or "error" ? null : item?.ToJsonString();
                    if (detail?.Length > 20000) detail = detail[..20000] + "\n[详情截断]";
                    var entry = new ChatEntry(kind is "userMessage" or "steeringUserMessage" ? "你" : kind == "agentMessage" ? "Codex" : kind == "reasoning" ? "推理摘要" : kind is "contextCompaction" or "error" ? "系统" : "工具", content.Length > 20000 ? content[..20000] + "\n[输出截断，请在桌面查看全文]" : content, detail);
                    messages.Add(entry);
                }
            }
        }
        messages.Reverse();
        var prompts = (s["requests"]?.AsArray() ?? []).Select(r => Text(r?["method"]) == CodexPermissionRequests.Kind
            ? CodexPermissionRequests.Pending(Text(r?["id"]), r?["params"])
            : new PendingPrompt(Text(r?["id"]), Text(r?["method"]), Text(r?["method"]),
                r?["params"]?.ToJsonString() ?? "", r?["params"]?.DeepClone())).ToList();
        prompts.AddRange(CodexQuestions.Pending(turns));
        var latest = turns.LastOrDefault();
        var last = Text(latest?["status"]) == "inProgress" ? latest : null;
        string runtime = Text(s["threadRuntimeStatus"]?["type"]);
        var recovery = CodexRecovery.Pending(latest, runtime);
        if (recovery is not null) prompts.Add(recovery);
        string detailText = CodexRecovery.TurnDetail(latest);
        return new(Text(s["id"]), Text(s["title"]), Text(s["cwd"]), last is not null ? "active" : runtime == "systemError" ? "error" : runtime,
            last is null ? null : Text(last["turnId"] ?? last["id"]), messages, prompts,
            StatusDetail: recovery?.Detail ?? (detailText.Length == 0 ? null : detailText),
            CanSteer: true, CanStop: last is not null, CanSend: last is not null || runtime != "active",
            Model: Text(s["latestCollaborationMode"]?["settings"]?["model"] ?? s["latestModel"]), Mode: Text(s["latestCollaborationMode"]?["mode"]));
    }
    internal static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var text) ? text : n?.ToJsonString() ?? "";
    public async ValueTask DisposeAsync()
    {
        if (pipe.IsConnected && sessionId is not null)
            try { using var timeout = new CancellationTokenSource(1000); await FollowAsync(false, timeout.Token); } catch { }
        lifetime.Cancel(); pipe.Dispose();
        if (reader is not null) await reader;
        if (live is { } liveSession) await liveSession.DisposeAsync();
        var local = background;
        background = null;
        if (local is not null) await local.DisposeAsync();
    }
}

public static class StatePatches
{
    public static void Apply(JsonNode root, JsonArray patches)
    {
        foreach (var p in patches)
        {
            var path = p!["path"]!.AsArray();
            if (path.Count == 0) throw new IOException("不支持替换状态根节点。");
            JsonNode parent = root;
            for (int i = 0; i < path.Count - 1; i++) parent = Child(parent, path[i]!) ?? throw new IOException("补丁路径不存在。");
            string op = p["op"]!.GetValue<string>();
            if (op is not ("add" or "replace" or "remove")) throw new IOException("未知补丁操作。");
            var value = p["value"]?.DeepClone();
            if (parent is JsonArray array)
            {
                if (path[^1]!.ToString() == "length")
                {
                    int count = value!.GetValue<int>();
                    if (count < 0 || count > array.Count) throw new IOException("无效数组长度。");
                    while (array.Count > count) array.RemoveAt(array.Count - 1);
                }
                else
                {
                    int index = path[^1]!.GetValue<int>();
                    if (op == "remove") array.RemoveAt(index);
                    else if (op == "add") array.Insert(index, value);
                    else array[index] = value;
                }
            }
            else if (parent is JsonObject obj)
            {
                string key = path[^1]!.GetValue<string>();
                if (op == "remove") obj.Remove(key); else obj[key] = value;
            }
            else throw new IOException("补丁父节点无效。");
        }
    }
    private static JsonNode? Child(JsonNode node, JsonNode key) => node is JsonArray a ? a[key.GetValue<int>()] : node[key.GetValue<string>()];
}
