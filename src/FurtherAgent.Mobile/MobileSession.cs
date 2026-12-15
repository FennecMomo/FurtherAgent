using System.Text.Json.Nodes;
using FurtherAgent.Core;

namespace FurtherAgent.Mobile;

// All UI changes are marshalled by the application. No Windows settings or credentials are read.
public sealed class MobileSession(Action<Action> dispatch, HistoryCache? cache = null) : IAsyncDisposable
{
    private string cacheScope = "";
    private bool paging, readingOlder;
    private string? selecting;
    private SessionView? selectingUpdate;
    private SessionView? latest;
    public bool HasOlder => View?.History?.Start > 0;
    public bool ReadingOlder => readingOlder;
    private static IReadOnlyList<SessionInfo> Sorted(JsonNode? node) => Json.Read<SessionInfo[]>(node).OrderByDescending(s => s.SortTime).ThenBy(s => s.Id).ToArray();
    private void Accept(SessionView incoming, bool reset = false)
    {
        if (incoming.Id != View?.Id || incoming.CanConfigure != View?.CanConfigure || incoming.CanSteer != View?.CanSteer ||
            incoming.Model is { } model && Settings is { } settings && settings.Model != model)
            Settings = null;
        // Older Codex hosts omit files in snapshots. Preserve the separately queried list.
        if (incoming.OutputFiles is null && View?.Id == incoming.Id)
            incoming = incoming with { OutputFiles = View.OutputFiles };
        // Even a legacy host must not hand megabytes of history to the WebView.
        if (incoming.History is null) incoming = HistoryPaging.Latest(incoming, includeOperations: true, conversationBudget: true) with { History = null };
        latest = incoming;
        if (reset || !readingOlder) { View = incoming; readingOlder = false; }
        else if (View is { } current) View = incoming with { Messages = current.Messages, History = current.History };
        if (cache is not null) _ = cache.SaveLatestAsync(cacheScope, incoming);
    }
    private async Task NegotiateAsync(RpcPeer peer)
    {
        paging = false;
        try { paging = await OperationGroups.NegotiateAsync(peer); }
        catch (IOException) { /* Older hosts still work with a bounded local view. */ }
    }
    public Task ClearCacheAsync() => cache?.ClearAsync() ?? Task.CompletedTask;
    public void ShowLatest() { if (latest is not null) { View = latest; readingOlder = false; Notify(); } }
    public Task LoadOlderAsync() => Run(async () =>
    {
        if (!paging || View is not { History: { Start: > 0 } h } view) return;
        if (latest?.History?.Revision != h.Revision) { ShowLatest(); Status = "历史已更新，已返回最新记录，请重新上滑加载。"; return; }
        var page = await OperationGroups.LoadBatchAsync(view.Id, h, async before =>
        {
            if (View?.Id != view.Id || latest?.History?.Revision != h.Revision) throw new IOException("历史已更新，请返回最新。");
            var part = cache is null ? null : await cache.ReadPageAsync(cacheScope, view.Id, h.Revision, before);
            if (part is null)
            {
                part = Json.Read<HistoryPage>(await SessionHistory.ReadAsync(Peer, "history", new { session = view.Id, revision = h.Revision, before }));
                if (cache is not null) await cache.SavePageAsync(cacheScope, part);
            }
            return part;
        });
        if (View?.Id != view.Id || latest?.History?.Revision != h.Revision) { ShowLatest(); return; }
        readingOlder = true;
        View = view with { Messages = OperationGroups.TakeConversations(page.Messages.Concat(view.Messages), 32), History = h with { Start = page.Start } };
    });
    private RegistryClient? registry;
    private RemoteDevice? remote;
    private ConnectionHeartbeat? heartbeat;
    private readonly SemaphoreSlim operation = new(1, 1);
    private long generation;
    private string? selected;
    public bool RequireDedicatedChat { get; init; }
    private string? pendingCreate;
    private (string Path, bool Reset, string Id)? pendingLite;

    private void ValidateAgent(AgentInfo? agent)
    {
        if (RequireDedicatedChat && agent?.DedicatedChat != true)
            throw new IOException("请使用电脑上 Codex Lite 专用接入端的授权码。");
    }
    public event Action? Changed;
    public event Action<SessionCompletion>? Completed;
    private readonly HashSet<string> seenCompletions = [];
    private readonly Queue<string> completionOrder = new();
    private readonly HashSet<(string Scope, string Session)> uncertainSends = [];
    public AgentSettings? Settings { get; private set; }
    public AgentInfo? Agent { get; private set; }
    public SessionView? View { get; private set; }
    public IReadOnlyList<SessionInfo> Sessions { get; private set; } = [];
    public IReadOnlyList<WorkspaceInfo> Workspaces { get; private set; } = [];
    public string Status { get; private set; } = "尚未连接";
    public string DeviceName => remote?.Device?.Name ?? "远程设备";
    public bool Connected => remote?.IsConnected == true;
    public bool Connecting => remote?.IsReconnecting == true || Busy && remote is not null && !Connected;
    public bool HasConnection => remote is not null;
    public AgentIndicator Indicator => AgentIndicator.From(Connected, Connecting, View);
    public bool Busy { get; private set; }
    public bool CanConfigure => View is { } view && (view.CanConfigure ?? Agent?.CanConfigure) == true;
    public bool SendUncertain => View is { } view && uncertainSends.Contains((cacheScope, view.Id));
    public string Heartbeat => heartbeat is null ? Status : $"中继 {heartbeat.Relay.State} · 设备 {heartbeat.Host.State}";
    public string Traffic => remote is null ? "" : $"↓ {remote.ReceivedBytes / 1024d:N0} KB  ↑ {remote.SentBytes / 1024d:N0} KB";
    public void AcknowledgeUncertain()
    {
        if (View is { } view && uncertainSends.Remove((cacheScope, view.Id))) Notify();
    }
    private void Notify() => Changed?.Invoke();
    private RpcPeer Peer => remote is { IsConnected: true } r ? r.Peer : throw new IOException("连接已断开，请等待恢复后再操作。");
    public RpcPeer? ImagePeer(string sessionId) =>
        selecting is null && selected == sessionId && remote is { IsConnected: true } owner ? owner.Peer : null;

    private async Task Run(Func<Task> action)
    {
        if (!await operation.WaitAsync(0)) throw new IOException("上一项操作仍在等待确认。");
        Busy = true; Notify();
        try { await action(); }
        finally { Busy = false; operation.Release(); Notify(); }
    }

    public Task ConnectAsync(string url, string code, string? profileServer = null) => Run(async () =>
    {
        await CloseConnectionAsync();
        selected = null; View = null; Settings = null; Agent = null; Sessions = []; Workspaces = []; pendingCreate = null;
        latest = null; readingOlder = false;
        cacheScope = (profileServer ?? url).TrimEnd('/').ToLowerInvariant() + "\n" + code.Replace("-", "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("请输入远端显示的授权码。");
        var owner = new RemoteDevice();
        var client = new RegistryClient(url);
        registry = client; remote = owner;
        Status = "正在连接中继…"; Notify();
        owner.Notification += (method, node) =>
        {
            if (method == "session-completed" && node is not null)
            {
                var completion = Json.Read<SessionCompletion>(node);
                dispatch(() =>
                {
                    if (remote != owner || string.IsNullOrWhiteSpace(completion.EventId)
                        || string.IsNullOrWhiteSpace(completion.SessionId) || !seenCompletions.Add(completion.EventId)) return;
                    completionOrder.Enqueue(completion.EventId);
                    if (completionOrder.Count > 512) seenCompletions.Remove(completionOrder.Dequeue());
                    Completed?.Invoke(completion);
                });
                return;
            }
            if (method != "session" || node is null) return;
            var incoming = Json.Read<SessionView>(node);
            dispatch(() =>
            {
                if (remote != owner) return;
                if (incoming.Id == selecting) selectingUpdate = incoming;
                else if (selecting is null && incoming.Id == selected) { Accept(incoming); Notify(); }
            });
        };
        owner.ConnectionChanged += (_, message) => dispatch(() =>
        {
            if (remote != owner) return;
            Status = message; Notify();
        });
        owner.Reconnected += () => dispatch(() => _ = RestoreAsync(owner));
        try
        {
            await owner.ConnectAsync(client, code.Trim());
            await NegotiateAsync(Peer);
            Agent = Json.Read<AgentInfo[]>(await Peer.CallAsync("agents", null)).FirstOrDefault(a => a.Available)
                ?? throw new IOException("远端尚无可用 Agent。");
            ValidateAgent(Agent);
            Sessions = Sorted(await Peer.CallAsync("sessions", null));
            await RefreshWorkspaceListAsync();
            heartbeat = new(client, owner); heartbeat.Start();
            Status = "已连接 · " + owner.ConnectionKind + " · " + Agent.Name;
        }
        catch { await CloseConnectionAsync(); Status = "连接失败，请检查地址与授权码"; throw; }
    });

    private async Task RestoreAsync(RemoteDevice owner)
    {
        // Reconnection is read-only. Wait for the uncertain operation to settle first.
        await operation.WaitAsync();
        try
        {
            if (remote != owner || !Connected) return;
            var id = selected; long revision = generation;
            await NegotiateAsync(owner.Peer);
            var agent = Json.Read<AgentInfo[]>(await owner.Peer.CallAsync("agents", null)).FirstOrDefault(a => a.Available);
            ValidateAgent(agent);
            var sessions = Sorted(await owner.Peer.CallAsync("sessions", null));
            SessionView? view = id is null ? null : Json.Read<SessionView>(await SessionHistory.ReadAsync(owner.Peer, "attach", new { id }));
            if (remote != owner || revision != generation) return;
            Agent = agent; Sessions = sessions; if (view is not null) Accept(view, true); Status = "已恢复连接 · " + owner.ConnectionKind + " · 未重发任何操作";
            await RefreshWorkspaceListAsync();
            await RefreshFilesCoreAsync();
        }
        catch (Exception ex) { if (remote == owner) Status = "恢复读取失败：" + ex.Message; }
        finally { operation.Release(); Notify(); }
    }

    public Task RefreshAsync() => Run(async () =>
    {
        Sessions = Sorted(await Peer.CallAsync("sessions", null));
        await RefreshWorkspaceListAsync();
        if (selected is { } id) Accept(Json.Read<SessionView>(await SessionHistory.ReadAsync(Peer, "attach", new { id })), true);
        await RefreshFilesCoreAsync();
    });

    public async Task ResumeAsync()
    {
        var owner = remote;
        if (owner is null) return; // Explicit disconnect must never be undone.
        // Read-only liveness must run even while a send is awaiting acknowledgement.
        // If the transport died, aborting it settles the uncertain send; it is never replayed.
        if (!await owner.CheckConnectionAsync() || remote != owner) return;
        if (!await operation.WaitAsync(0)) return; // Do not disturb an uncertain send or file transfer.
        Busy = true; Notify();
        try
        {
            if (remote != owner || !owner.IsConnected) return;
            if (selected is { } id)
            {
                var view = Json.Read<SessionView>(await SessionHistory.ReadAsync(owner.Peer, "attach", new { id }));
                if (remote == owner && selected == id) Accept(view);
            }
        }
        catch (Exception ex) { if (remote == owner) Status = "恢复读取中：" + ex.Message; }
        finally { Busy = false; operation.Release(); Notify(); }
    }

    public Task SelectAsync(string id) => Run(async () =>
    {
        long revision = ++generation;
        // Preserve the old selection when a backend refuses switching during a running task.
        var oldView = View; selecting = id;
        try
        {
            var saved = cache is null ? null : await cache.ReadLatestAsync(cacheScope, id);
            if (saved is not null && saved.Id == id)
            { View = saved with { CanSend = false, CanStop = false, Prompts = [] }; Status = "显示本地缓存 · 正在同步最新状态…"; Notify(); }
            var view = Json.Read<SessionView>(await SessionHistory.ReadAsync(Peer, "attach", new { id }));
            if (revision != generation) return;
            selected = id; Settings = null; Accept(selectingUpdate ?? view, true); Status = "已同步最新记录";
            selecting = null; selectingUpdate = null;
            await RefreshFilesCoreAsync();
        }
        catch { View = oldView; throw; }
        finally { selecting = null; selectingUpdate = null; }
    });

    public Task RefreshWorkspacesAsync() => Run(() => RefreshWorkspaceListAsync(required: true));

    private async Task RefreshWorkspaceListAsync(bool required = false)
    {
        try
        {
            Workspaces = Agent?.CanWorkspaces == true
                ? Json.Read<WorkspaceInfo[]>(await Peer.CallAsync("workspaces/list", null)) : [];
        }
        catch (IOException) when (!required) { /* A workspace lookup must not prevent opening the session list. */ }
    }

    public Task OpenLiteAsync(string cwd, bool reset = false) => Run(async () =>
    {
        if (Agent?.DedicatedChat != true) throw new IOException("未连接 Lite 接入端。");
        if (string.IsNullOrWhiteSpace(cwd)) throw new ArgumentException("请选择工作区。");
        if (reset && (View is null || View.Cwd != cwd || View.CanStop == true || View.Status == "active" || View.Prompts.Count != 0 || SendUncertain))
            throw new IOException("请先完成当前任务或处理待确认操作。");
        if (pendingLite is not { } pending || pending.Path != cwd || pending.Reset != reset)
            pendingLite = (cwd, reset, Guid.NewGuid().ToString("N"));
        var created = Json.Read<SessionInfo>(await Peer.CallAsync("create",
            new { id = pendingLite.Value.Id, title = reset ? "lite:reset" : "lite:open", cwd },
            responseTimeout: TimeSpan.FromMinutes(1)));
        var view = Json.Read<SessionView>(await SessionHistory.ReadAsync(Peer, "attach", new { id = created.Id }));
        pendingLite = null;
        ++generation;
        selected = created.Id;
        Settings = null;
        Accept(view, true);
        Sessions = Sorted(await Peer.CallAsync("sessions", null));
        await RefreshFilesCoreAsync();
    });

    public Task CreateAsync(string cwd = "") => Run(async () =>
    {
        if (Agent?.CanCreate != true) throw new NotSupportedException("此 Agent 请先在电脑端新建会话。");
        pendingCreate ??= Guid.NewGuid().ToString("N");
        var created = Json.Read<SessionInfo>(await Peer.CallAsync("create", new { id = pendingCreate, title = "手机新会话", cwd }));
        pendingCreate = null;
        var view = Json.Read<SessionView>(await SessionHistory.ReadAsync(Peer, "attach", new { id = created.Id }));
        ++generation; selected = created.Id; Accept(view, true);
        Sessions = Sorted(await Peer.CallAsync("sessions", null));
    });

    public Task SendAsync(string text, IReadOnlyList<string> fileIds) => Run(async () =>
    {
        if (SendUncertain) throw new IOException("上次提交结果未知，请先核对远端历史，再解除发送保护。");
        if (View is not { CanSend: true } view) throw new IOException("当前会话暂不可发送。");
        if (string.IsNullOrWhiteSpace(text) && fileIds.Count == 0) throw new ArgumentException("请输入内容或添加文件。");
        if (text.Length > 100000) throw new ArgumentException("消息过长。");
        if (Agent?.CanFiles != true && fileIds.Count > 0) throw new NotSupportedException("此 Agent 不支持文件。");
        var peer = Peer;
        try
        {
            Status = "正在提交，请等待确认…"; Notify();
            if (Agent?.CanFiles == true) await new FileTransferClient(peer).SendAsync(view.Id,
                string.IsNullOrWhiteSpace(text) ? "请查看所附文件。" : text, fileIds, responseTimeout: TimeSpan.FromMinutes(3));
            else
                await peer.CallAsync("send", new { text }, responseTimeout: TimeSpan.FromMinutes(3));
            Status = view.CanSteer == false ? "消息已进入远端队列" : "已收到提交确认 · 等待 Agent 输出";
        }
        catch
        {
            uncertainSends.Add((cacheScope, view.Id));
            Status = "提交结果未知 · 草稿已保留，请先核对历史";
            throw;
        }
    });

    public Task StopAsync() => Run(async () =>
    {
        if (View?.CanStop != true) throw new IOException("当前运行不可从此端停止。");
        await Peer.CallAsync("interrupt", null); Status = "已提交停止请求";
    });

    public Task RespondAsync(string id, string decision, JsonNode? response = null) => Run(async () =>
    {
        if (View?.Prompts.Any(p => p.Id == id) != true) throw new IOException("该确认已失效，请刷新。");
        await Peer.CallAsync("respond", new { id, decision, response });
    });

    public async Task<RemoteFile> UploadAsync(string path, IProgress<FileProgress> progress)
    {
        RemoteFile? uploaded = null;
        await Run(async () =>
        {
            if (Agent?.CanFiles != true || View is null) throw new IOException("请先打开支持附件的会话。");
            uploaded = await new FileTransferClient(Peer).UploadAsync(View.Id, path, progress);
        });
        return uploaded!;
    }

    public async Task<List<RemoteFile>> ListOutputFilesAsync()
    {
        List<RemoteFile> output = [];
        await Run(async () =>
        {
            if (Agent?.CanFiles != true || View is null) throw new IOException("请先打开支持附件的会话。");
            var workspace = Json.Read<FileWorkspace>(await Peer.CallAsync("files/list", new { session = View.Id }));
            output = workspace.Files.Where(f => f.Id.StartsWith("outbox/", StringComparison.Ordinal)).ToList();
            SetOutputFiles(output);
        });
        return output;
    }

    private void SetOutputFiles(List<RemoteFile> output)
    {
        if (View is null) return;
        var inlineFiles = View.OutputFiles?.Where(file => !file.Id.StartsWith("outbox/", StringComparison.Ordinal)) ?? [];
        var visibleFiles = output.Concat(inlineFiles).ToList();
        View = View with { OutputFiles = visibleFiles };
        if (latest is not null && latest.Id == View.Id && (latest.OutputFiles is null || !latest.OutputFiles.SequenceEqual(visibleFiles)))
        {
            latest = latest with { OutputFiles = visibleFiles };
            if (cache is not null) _ = cache.SaveLatestAsync(cacheScope, latest);
        }
    }
    private async Task RefreshFilesCoreAsync()
    {
        if (Agent?.CanFiles != true || View is null) return;
        try
        {
            var workspace = await new FileTransferClient(Peer).ListAsync(View.Id);
            SetOutputFiles(workspace.Files.Where(f => f.Id.StartsWith("outbox/", StringComparison.Ordinal)).ToList());
        }
        catch (IOException) { Status += " · 文件列表暂不可用，可点附件重试"; }
        catch (TimeoutException) { Status += " · 文件列表读取超时，可点附件重试"; }
    }

    public async Task<FileThumbnail> ThumbnailAsync(string sessionId, RemoteFile file, CancellationToken ct = default)
    {
        var peer = ImagePeer(sessionId) ?? throw new IOException("请先打开对应会话再读取图片。");
        var result = await new FileTransferClient(peer).ThumbnailAsync(sessionId, file.Id, ct);
        if (result.MediaType != "image/jpeg" || result.Width <= 0 || result.Height <= 0 || result.Width > 320 || result.Height > 240 ||
            result.Data.Length > (ImageThumbnail.MaxEncodedBytes + 2) / 3 * 4 ||
            !string.IsNullOrEmpty(file.Version) && result.Version != file.Version)
            throw new IOException("缩略图数据无效。");
        Convert.FromBase64String(result.Data);
        return result;
    }

    public Task DownloadAsync(RemoteFile file, string destination, IProgress<FileProgress> progress, CancellationToken ct = default) => Run(async () =>
    {
        if (View is null) throw new IOException("请先打开会话。");
        await new FileTransferClient(Peer).DownloadAsync(View.Id, file.Id, destination, progress, ct);
    });

    public Task DownloadPreviewAsync(RemoteFile file, string destination, IProgress<FileProgress> progress, CancellationToken ct = default) => Run(async () =>
    {
        if (View is null) throw new IOException("请先打开会话。");
        await new FileTransferClient(Peer).DownloadPreviewAsync(View.Id, file, destination, progress, ct);
    });

    public async Task<AgentSettings> GetSettingsAsync()
    {
        AgentSettings? settings = null;
        await Run(async () =>
        {
            if (!CanConfigure) throw new NotSupportedException("此会话暂不提供设置。");
            Settings = settings = Json.Read<AgentSettings>(await Peer.CallAsync("settings", null, responseTimeout: TimeSpan.FromMinutes(1)));
        });
        return settings!;
    }
    public Task ConfigureAsync(string model, string provider, string mode, string? reasoningEffort = null) => Run(async () =>
    {
        if (!CanConfigure || Settings is { CanChangeModel: false, CanChangeMode: false, CanChangeReasoning: false })
            throw new NotSupportedException("此会话的设置可查看，请在远端修改。");
        await Peer.CallAsync("configure", new { model, provider, mode, reasoningEffort });
        if (Settings is { } current) Settings = current with { Model = model, Provider = provider, Mode = mode, ReasoningEffort = reasoningEffort };
    });
    public Task ConfigurePermissionsAsync(string permission) => Run(async () =>
    {
        if (!CanConfigure || Settings?.CanChangePermissions != true) throw new NotSupportedException("当前会话无法从此端修改权限。");
        await Peer.CallAsync("configure-permissions", new { permission });
        if (Settings is { } current) Settings = current with { Permission = permission };
    });
    public Task ArchiveAsync() => Run(async () =>
    {
        if (Agent?.CanArchive != true || View is null) throw new NotSupportedException("当前不支持归档。");
        await Peer.CallAsync("archive", new { session = View.Id, archived = true });
        ++generation; selected = null; View = null; Settings = null;
        Sessions = Sorted(await Peer.CallAsync("sessions", null));
    });

    public Task DisconnectAsync() => Run(async () =>
    {
        await CloseConnectionAsync(); View = null; latest = null; readingOlder = false; selected = null; Settings = null; Sessions = []; Workspaces = []; Agent = null; Status = "已断开 · 远端任务不受影响";
    });
    private async Task CloseConnectionAsync()
    {
        ++generation;
        var old = remote; remote = null;
        if (heartbeat is not null) { await heartbeat.DisposeAsync(); heartbeat = null; }
        if (old is not null) await old.DisposeAsync();
        registry?.Dispose(); registry = null;
    }
    public async ValueTask DisposeAsync() => await CloseConnectionAsync();
}
