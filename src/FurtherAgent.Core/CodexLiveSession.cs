using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// A subscription to one exact thread on its owning App Server.
internal sealed class CodexLiveSession : IAsyncDisposable
{
    private readonly CodexLiveConnection connection;
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly string id;
    private readonly string threadId;
    private readonly Dictionary<string, (JsonNode Id, PendingPrompt Prompt)> requests = [];
    private readonly List<(string Method, JsonNode Args, JsonNode? Request)> early = [];
    private readonly HashSet<string> completed = [];
    private JsonObject? thread;
    private JsonObject settings = [];
    private Task? earlierHistory;
    private TaskCompletionSource? unobserved;
    private readonly Dictionary<string, List<ChatEntry>> projectedHistory = new(StringComparer.Ordinal);
    private string? historyWarning;
    private int deltaPending;
    private bool waitingForTurn;
    private long settingsRevision;
    private string? inactiveTurnId;
    private readonly bool lite;
    private readonly bool background;
    internal int TraceId => connection.TraceId;
    internal CodexLiteLogin.Login? Login => connection.Login;
    private string? retryingTurn;
    internal bool ReadyForReset
    {
        get
        {
            lock (gate) return thread is not null && !waitingForTurn && CodexRecovery.CanReplaceLiteChat(View());
        }
    }
    internal bool ReadyForRelease
    {
        get
        {
            // An idle status may arrive just before turn/completed. Wait for
            // the terminal event and any outstanding native approvals.
            lock (gate) return thread is not null && !waitingForTurn && requests.Count == 0 &&
                Text(thread["status"]?["type"]) != "active" && Text(Turns.LastOrDefault()?["status"]) != "inProgress";
        }
    }

    public event Action<SessionView>? Changed;
    public event Action<string>? Faulted;
    public event Action<SessionCompletion>? Completed;
    public event Action<SessionFailure>? Failed;

    public CodexLiveSession(string id, string? backgroundHome = null, bool lite = false)
    {
        this.lite = lite;
        background = backgroundHome is not null;
        connection = new(backgroundHome, background, liteWriter: lite);
        this.id = id;
        threadId = Guid.Parse(id).ToString("D");
        connection.Received += Receive;
        connection.Faulted += error => Faulted?.Invoke(error);
    }

    public async Task<SessionView> AttachAsync(string endpoint, CancellationToken ct, CodexQueuedHistory? stored = null)
    {
        lock (gate)
        {
            if (thread is not null) return View();
        }
        await connection.OpenAsync(endpoint, ct);
        // The Lite reader already owns history. Resume without inline images,
        // then read a fresh, deferred tail to pick up intervening turns.
        var reply = lite
            ? await connection.CallAsync("thread/resume", new { threadId, excludeTurns = true }, ct)
            : await CodexLiveHistory.ResumeAsync(connection, threadId, ct);
        if (reply["thread"] is not JsonObject snapshot || Text(snapshot["id"]) != threadId)
            throw new IOException("共享 Codex App Server 返回了不同的会话。");
        var page = reply["initialTurnsPage"];
        if (page is null)
        {
            try { page = await CodexLiveHistory.ReadPageAsync(connection, threadId, null, ct); }
            catch (CodexAppServerRequestException ex) when (ex.MethodNotFound) { /* Legacy thread/read below. */ }
        }
        if (page?["data"] is JsonArray recent)
            snapshot["turns"] = new JsonArray(recent.Reverse().Select(turn => turn?.DeepClone()).ToArray());
        else snapshot = await CodexSavedSession.ReadThreadAsync(connection, id, ct);
        lock (gate)
        {
            thread = (JsonObject)snapshot.DeepClone();
            thread["turns"] ??= new JsonArray();
            if (stored is not null) RestoreHistory(stored);
            settings = new JsonObject(reply.AsObject()
                .Where(p => p.Key is not ("thread" or "initialTurnsPage"))
                .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
            foreach (var update in early) Apply(update.Method, update.Args, update.Request, bootstrap: true);
            early.Clear();
            string cursor = Text(page?["nextCursor"]);
            bool readOlder = !background || (!lite && (stored?.HasOlder == true || stored?.MoreDetails == true));
            if (readOlder && (cursor.Length > 0 || Turns.Any(NeedsItems)))
                earlierHistory = ReadEarlierAsync(cursor, lifetime.Token);
            return View();
        }
    }

    // The independent observer already owns the history cache. A short-lived
    // writer needs the latest state, not a second copy of every native page.
    private void RestoreHistory(CodexQueuedHistory stored)
    {
        if (Turns.Count == 0 || stored.Turns.Count == 0) return;
        var ids = Turns.Select(CodexQueuedHistory.TurnId).ToArray();
        // Only restore a contiguous overlap. A rollback or a replaced branch
        // must never bring removed turns back into the current conversation.
        int prefix = stored.Turns.TakeWhile(t => CodexQueuedHistory.TurnId(t) != ids[0]).Count();
        if (prefix == stored.Turns.Count || stored.Turns.Count - prefix > ids.Length ||
            !stored.Turns.Skip(prefix).Select(CodexQueuedHistory.TurnId).SequenceEqual(ids.Take(stored.Turns.Count - prefix))) return;
        var combined = new JsonArray();
        foreach (var turn in stored.Turns.Take(prefix)) combined.Add(turn?.DeepClone());
        foreach (var turn in Turns.OfType<JsonObject>())
        {
            var recent = (JsonObject)turn.DeepClone();
            var previous = stored.Turns.LastOrDefault();
            if (NeedsItems(recent) && Text(recent["id"]) == CodexQueuedHistory.TurnId(previous) &&
                previous?["status"]?.ToString() == "completed" && previous["items"] is JsonArray items)
                MergeTurnItems(recent, items);
            combined.Add(recent);
        }
        thread!["turns"] = combined;
        foreach (var (key, messages) in stored.Projected) projectedHistory[key] = messages;
    }

    public void SetObserved(bool observed)
    {
        // A viewer leaving must not cancel the shared subscription or the turn.
        // Pause background hydration only, and resume from the same page.
        if (observed) Interlocked.Exchange(ref unobserved, null)?.TrySetResult();
        else Interlocked.CompareExchange(ref unobserved, new(TaskCreationOptions.RunContinuationsAsynchronously), null);
    }

    private Task WaitForObserverAsync(CancellationToken ct) =>
        Volatile.Read(ref unobserved)?.Task.WaitAsync(ct) ?? Task.CompletedTask;

    private static bool NeedsItems(JsonNode? turn) => Text(turn?["itemsView"]) is "summary" or "notLoaded";

    private async Task ReadEarlierAsync(string cursor, CancellationToken ct)
    {
        long started = Environment.TickCount64;
        try
        {
            await Task.Delay(250, ct);
            await WaitForObserverAsync(ct);
            var turns = new List<JsonNode>();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            while (cursor.Length > 0)
            {
                if (!cursors.Add(cursor)) throw new IOException("Codex 历史分页游标重复。");
                await WaitForObserverAsync(ct);
                var page = await CodexLiveHistory.ReadPageAsync(connection, threadId, cursor, ct);
                if (page["data"] is not JsonArray entries) throw new IOException("Codex 返回了无效的历史页。");
                turns.AddRange(entries.OfType<JsonObject>());
                cursor = Text(page["nextCursor"]);
            }
            string[] summaries;
            lock (gate)
            {
                var known = Turns.Select(t => Text(t?["id"])).ToHashSet(StringComparer.Ordinal);
                var older = turns.AsEnumerable().Reverse().Where(t => known.Add(Text(t["id"]))).ToList();
                if (older.Count > 0)
                {
                    var combined = new JsonArray(older.Select(t => t.DeepClone()).ToArray());
                    var recent = Turns.ToArray();
                    Turns.Clear();
                    foreach (var turn in recent) combined.Add(turn);
                    thread!["turns"] = combined;
                    Changed?.Invoke(View());
                }
                summaries = Turns.Reverse().Where(NeedsItems)
                    .Select(t => Text(t?["id"])).Where(key => key.Length > 0 && !projectedHistory.ContainsKey(key)).ToArray();
            }
            turns.Clear();
            await HydrateItemsAsync(summaries, ct);
            ConnectionDiagnostics.Record("codex", historyWarning is null ? "history-ready" : "history-partial",
                connection.TraceId, started, count: summaries.Length);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConnectionDiagnostics.Record("codex", "history-partial", connection.TraceId, started, ex);
            lock (gate)
            {
                if (ct.IsCancellationRequested) return;
                historyWarning = "部分历史暂未加载，实时会话仍可使用。";
                Changed?.Invoke(View());
            }
        }
    }

    private async Task HydrateItemsAsync(string[] summaries, CancellationToken ct)
    {
        if (summaries.Length == 0) return;
        var completedHistory = new Dictionary<string, List<ChatEntry>>(StringComparer.Ordinal);
        foreach (string turnId in summaries)
        {
            await WaitForObserverAsync(ct);
            JsonArray items;
            try { items = await CodexLiveHistory.ReadItemsAsync(connection, threadId, turnId, ct); }
            catch (CodexAppServerRequestException ex) when (ex.MethodNotFound)
            {
                lock (gate) historyWarning = "当前 Codex 仅支持历史摘要。";
                break;
            }
            catch (CodexHistoryPageTooLargeException ex)
            {
                // A single unsplittable item still has its readable turn summary.
                ConnectionDiagnostics.Record("codex", "history-item-skipped", connection.TraceId, error: ex);
                lock (gate) historyWarning = "部分超大历史项未完整加载，实时会话仍可使用。";
                continue;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                // Preserve all the pages already read even when a later item fails.
                ConnectionDiagnostics.Record("codex", "history-items-partial", connection.TraceId, error: ex);
                lock (gate) historyWarning = "部分历史仅显示摘要，实时会话仍可使用。";
                break;
            }
            if (items.Count == 0) continue;
            lock (gate)
            {
                if (Turns.LastOrDefault() is JsonObject latest && Text(latest["id"]) == turnId)
                {
                    // Deltas and steering received while paging take precedence over
                    // their stored copies. Never restore a turn's old status or id.
                    var merged = new JsonObject { ["itemsView"] = "summary", ["items"] = latest["items"]?.DeepClone() };
                    MergeTurnItems(merged, items);
                    latest["items"] = merged["items"]?.DeepClone();
                    Changed?.Invoke(View());
                    continue;
                }
                // A partial detail page must not erase user text or the final
                // answer that was already present in a completed turn's summary.
                if (FindTurn(turnId)?["items"] is JsonArray { Count: > 0 } summary)
                {
                    var ids = items.Select(i => Text(i?["id"])).ToHashSet(StringComparer.Ordinal);
                    foreach (var item in summary.OfType<JsonObject>())
                    {
                        if (ids.Contains(Text(item["id"])) || CodexLiveHistory.Compact(item) is not { } missing) continue;
                        if (Text(item["type"]) == "userMessage") items.Insert(0, missing);
                        else items.Add(missing);
                    }
                }
            }
            var history = new JsonObject { ["turns"] = new JsonArray(new JsonObject { ["items"] = items }) };
            var entries = CodexDesktopAdapter.ToView(history).Messages.Select(OperationSummary.ForTransport).ToList();
            if (entries.Count > 0) completedHistory[turnId] = entries;
        }
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (turn, messages) in completedHistory) projectedHistory[turn] = messages;
            if (completedHistory.Count > 0 || historyWarning is not null) Changed?.Invoke(View());
        }
    }

    private static string Text(JsonNode? node) => CodexDesktopAdapter.Text(node);
    private JsonArray Turns => thread!["turns"]!.AsArray();
    private JsonNode? FindTurn(string turnId) => Turns.LastOrDefault(t => Text(t?["id"]) == turnId);
    // Older history may still contain a stale inProgress record. Only the
    // latest live turn can receive steering or interruption.
    private JsonNode? ActiveTurn => Turns.LastOrDefault() is JsonObject last &&
        Text(last["status"]) == "inProgress" && Text(last["id"]) != inactiveTurnId ? last : null;
    private string ActiveTurnId => Text(ActiveTurn?["id"]);

    private SessionView View()
    {
        if (thread is null) throw new IOException("请先打开 Codex 会话。");
        var projected = CodexDesktopAdapter.ToView(thread, projectedHistory);
        var latest = Turns.LastOrDefault();
        string runtime = Text(thread["status"]?["type"]);
        string status = ActiveTurn is not null || runtime == "active" ? "active"
            : runtime == "systemError" || Text(latest?["status"]) == "failed" ? "error" : "idle";
        string title = Text(thread["name"]);
        if (title.Length == 0) title = Text(thread["preview"]);
        var prompts = projected.Prompts.Concat(requests.Values.Select(value => value.Prompt)).DistinctBy(p => p.Id).ToList();
        var recovery = CodexRecovery.Pending(latest, status);
        if (recovery is not null && prompts.All(p => p.Id != recovery.Id)) prompts.Add(recovery);
        string detail = status == "active" && retryingTurn is not null && retryingTurn == ActiveTurnId
            ? "正在重试模型请求，请勿重复发送。"
            : status == "error" ? CodexRecovery.TurnDetail(latest) : "";
        if (status == "error" && detail.Length == 0)
            detail = CodexRecovery.ErrorText(thread["status"]?["error"] ?? thread["status"]?["message"]);
        return projected with
        {
            Id = id, Title = title.Length == 0 ? "Codex 会话" : title, Status = status,
            Model = Text(settings["model"] ?? thread["model"]), Mode = Text(settings["collaborationMode"]?["mode"]),
            TurnId = ActiveTurnId is { Length: > 0 } activeId ? activeId : null,
            CanSend = !waitingForTurn && (status != "active" || ActiveTurnId.Length > 0) && thread["canAcceptDirectInput"]?.GetValue<bool>() != false,
            CanStop = ActiveTurnId.Length > 0, CanSteer = true, CanConfigure = true,
            Prompts = prompts, StatusDetail = detail.Length == 0 ? historyWarning : detail
        };
    }

    private void Receive(string method, JsonNode? args, JsonNode? request)
    {
        if (args is not JsonObject || Text(args["threadId"]) != threadId) return;
        lock (gate)
        {
            if (thread is null)
            {
                early.Add((method, args, request));
                return;
            }
            if (!Apply(method, args, request, bootstrap: false)) return;
            if (method.EndsWith("/delta", StringComparison.Ordinal))
            {
                if (Interlocked.Exchange(ref deltaPending, 1) == 0) _ = PublishDeltaAsync();
            }
            else Changed?.Invoke(View());
        }
    }

    private async Task PublishDeltaAsync()
    {
        try
        {
            await Task.Delay(120, lifetime.Token);
            lock (gate)
            {
                Interlocked.Exchange(ref deltaPending, 0);
                if (!lifetime.IsCancellationRequested) Changed?.Invoke(View());
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private bool Apply(string method, JsonNode args, JsonNode? request, bool bootstrap)
    {
        if (request is not null)
        {
            string key = RequestKey(request);
            var prompt = method == CodexPermissionRequests.Kind ? CodexPermissionRequests.Pending(key, args)
                : new PendingPrompt(key, method, method, args.ToJsonString(), args.DeepClone());
            requests[key] = (request.DeepClone(), prompt);
            return true;
        }

        switch (method)
        {
            case "serverRequest/resolved":
                return args["requestId"] is { } resolved && requests.Remove(RequestKey(resolved));
            case "thread/status/changed":
                if (Text(args["status"]?["type"]) is "idle" or "systemError")
                {
                    if (ActiveTurn is { } ended) inactiveTurnId = Text(ended["id"]);
                    waitingForTurn = false;
                }
                thread!["status"] = args["status"]?.DeepClone();
                return true;
            case "thread/name/updated":
                thread!["name"] = args["threadName"]?.DeepClone();
                return true;
            case "thread/settings/updated":
                if (args["threadSettings"] is not JsonObject values) return false;
                settingsRevision++;
                foreach (var (key, value) in values) settings[key] = value?.DeepClone();
                return true;
            case "turn/started":
            case "turn/completed":
                if (args["turn"] is not JsonObject nativeTurn) return false;
                string turnId = Text(nativeTurn["id"]);
                if (turnId.Length == 0) return false;
                var previous = FindTurn(turnId);
                if (method == "turn/started" && previous is not null) return false;
                if (!bootstrap) waitingForTurn = false;
                var turn = (JsonObject)nativeTurn.DeepClone();
                if (turnId == retryingTurn) retryingTurn = null;
                if (Text(turn["status"]) == "failed" && CodexRecovery.ErrorText(turn["error"]).Length == 0 && previous?["error"] is { } priorError)
                    turn["error"] = priorError.DeepClone();
                if (previous?["items"] is JsonArray existing) MergeTurnItems(turn, existing);
                turn["items"] ??= new JsonArray();
                if (previous is null) Turns.Add(turn);
                else Turns[Turns.IndexOf(previous)] = turn;
                thread!["status"] = new JsonObject { ["type"] = ActiveTurn is null ? "idle" : "active" };
                if (method == "turn/completed")
                {
                    foreach (string key in requests.Where(p => Text(p.Value.Prompt.Payload?["turnId"]) == turnId).Select(p => p.Key).ToArray())
                        requests.Remove(key);
                    if (bootstrap || Text(previous?["status"]) is "completed" or "failed" or "interrupted" ||
                        !completed.Add(turnId)) return true;
                    if (Text(turn["status"]) == "completed")
                    {
                        string title = Text(thread!["name"] ?? thread["preview"]);
                        Completed?.Invoke(new SessionCompletion(Guid.NewGuid().ToString("N"), id, title, turnId));
                    }
                    else if (Text(turn["status"]) == "failed")
                    {
                        Failed?.Invoke(new SessionFailure(Guid.NewGuid().ToString("N"), id, turnId, CodexRecovery.TurnDetail(turn)));
                    }
                }
                return true;
            case "item/started":
            case "item/completed":
                if (args["item"] is not JsonObject item || FindTurn(Text(args["turnId"]))?["items"] is not JsonArray items) return false;
                var existingItem = items.FirstOrDefault(i => Text(i?["id"]) == Text(item["id"]));
                // Controllers only receive operation summaries. Do not retain or
                // repeatedly serialize a tool's entire output during streaming.
                var stored = CodexLiveHistory.Compact(item);
                if (stored is null) return false;
                if (existingItem is null) items.Add(stored);
                else if (method == "item/completed") items[items.IndexOf(existingItem)] = stored;
                return true;
            case "item/agentMessage/delta":
                return !bootstrap && ApplyDelta(args, "agentMessage", "text");
            case "item/commandExecution/outputDelta":
                if (bootstrap || retryingTurn != Text(args["turnId"])) return false;
                retryingTurn = null;
                return true;
            case "error":
                if (FindTurn(Text(args["turnId"])) is not JsonObject failed || Text(failed["status"]) != "inProgress") return false;
                retryingTurn = args["willRetry"] is JsonValue flag && flag.TryGetValue<bool>(out var retry) && retry
                    ? Text(args["turnId"]) : null;
                // Retrying errors are provisional. Do not attribute them to a later
                // terminal failure without a reason, especially after output resumed.
                if (retryingTurn is null) failed["error"] = args["error"]?.DeepClone();
                return true;
            default:
                return false;
        }
    }

    // New CLI versions can finish a turn with just its final answer. Preserve streamed
    // user input and earlier items while still accepting corrections to the answer.
    internal static void MergeTurnItems(JsonObject turn, JsonArray existing)
    {
        if (turn["items"] is not JsonArray { Count: > 0 } items)
        {
            turn["items"] = existing.DeepClone();
            return;
        }
        if (Text(turn["itemsView"]) != "summary") return;
        var merged = existing.DeepClone().AsArray();
        foreach (var item in items.OfType<JsonObject>())
        {
            var id = Text(item["id"]);
            var prior = id.Length == 0 ? null : merged.FirstOrDefault(x => Text(x?["id"]) == id);
            if (prior is null) merged.Add(item.DeepClone());
            else merged[merged.IndexOf(prior)] = item.DeepClone();
        }
        turn["items"] = merged;
    }

    private bool ApplyDelta(JsonNode args, string type, string field)
    {
        if (FindTurn(Text(args["turnId"])) is not JsonObject turn || Text(turn["status"]) != "inProgress" ||
            turn["items"] is not JsonArray items) return false;
        string itemId = Text(args["itemId"]);
        if (itemId.Length == 0) return false;
        if (retryingTurn == Text(args["turnId"])) retryingTurn = null;
        var item = items.OfType<JsonObject>().FirstOrDefault(i => Text(i["id"]) == itemId);
        if (item is null)
        {
            item = new JsonObject { ["id"] = itemId, ["type"] = type };
            items.Add(item);
        }
        item[field] = Text(item[field]) + Text(args["delta"]);
        return true;
    }

    public async Task SendAsync(string text, CancellationToken ct, bool questionReply = false)
    {
        SessionView view;
        lock (gate)
        {
            view = View();
            if (!view.CanSend) throw new IOException("当前 Codex 会话暂不可发送，请等待状态同步。");
            if (view.TurnId is null) waitingForTurn = true;
        }
        string messageId = Guid.NewGuid().ToString("D");
        var input = new[] { new { type = "text", text, text_elements = Array.Empty<object>() } };
        string method = view.TurnId is null ? "turn/start" : "turn/steer";
        object args = view.TurnId is null
            ? new { threadId, input, clientUserMessageId = messageId,
                turnTrigger = questionReply ? "send_user_message_async_question" : "composer" }
            : new { threadId, input, clientUserMessageId = messageId, expectedTurnId = view.TurnId };
        try
        {
            async Task SubmitAsync()
            {
                var result = await connection.CallAsync(method, args, ct);
                lock (gate)
                {
                    if (view.TurnId is null)
                    {
                        // The start receipt may arrive before turn/started. Do not
                        // start another turn or lose the ability to stop this one.
                        if (result["turn"] is not JsonObject started || Text(started["id"]).Length == 0)
                            throw new SubmissionUncertainException("Codex 未返回启动轮次，请先核对原会话。");
                        if (FindTurn(Text(started["id"])) is null && !lifetime.IsCancellationRequested &&
                            Apply("turn/started", result, null, false))
                            Changed?.Invoke(View());
                    }
                    else if (Text(result["turnId"]) != view.TurnId)
                        throw new SubmissionUncertainException("追加回执与当前轮次不符，请先核对原会话。");
                    else if (!lifetime.IsCancellationRequested && ActiveTurnId == view.TurnId &&
                        ActiveTurn?["items"] is JsonArray items && !CodexSubmissionReceipt.Contains(thread, messageId))
                    {
                        // A steer receipt precedes the native user item while the model is busy.
                        // Project it locally. ToView de-duplicates the eventual echo by client ID.
                        items.Add(Json.Node(new { type = "steeringUserMessage", status = "accepted",
                            id = "steer:" + messageId, clientUserMessageId = messageId, input }));
                        Changed?.Invoke(View());
                    }
                }
            }
            await CodexSubmissionReceipt.WaitAsync(SubmitAsync(),
                () => { lock (gate) return CodexSubmissionReceipt.Contains(thread, messageId); }, ct);
        }
        catch (IOException ex) when (ex is not (SubmissionUncertainException or CodexAppServerRequestException) && !ct.IsCancellationRequested)
        {
            throw new SubmissionUncertainException("Codex 发送回执未确认。请先核对原会话，避免重复提交。", ex);
        }
        finally
        {
            // A rejected or lost start receipt must not permanently disable the
            // session. The controller still protects unconfirmed drafts from replay.
            lock (gate)
            {
                if (view.TurnId is null && waitingForTurn)
                {
                    waitingForTurn = false;
                    if (!lifetime.IsCancellationRequested) Changed?.Invoke(View());
                }
            }
        }
    }

    public Task InterruptAsync(CancellationToken ct)
    {
        string turnId;
        lock (gate) turnId = ActiveTurnId;
        if (turnId.Length == 0) throw new IOException("没有可停止的活动任务。");
        return connection.CallAsync("turn/interrupt", new { threadId, turnId }, ct);
    }

    public async Task RespondAsync(string requestId, string decision, JsonNode? response, CancellationToken ct)
    {
        (JsonNode Id, PendingPrompt Prompt) request;
        lock (gate)
        {
            if (!requests.TryGetValue(requestId, out request))
                request = (null!, View().Prompts.SingleOrDefault(p => p.Id == requestId)
                    ?? throw new IOException("此请求已处理或失效，请刷新。"));
        }

        if (request.Prompt.Kind == CodexRecovery.Kind)
        {
            if (decision != "continue") throw new ArgumentException("无效的恢复操作。");
            await SendAsync(CodexRecovery.ContinueText, ct);
        }
        else if (request.Prompt.Kind == CodexQuestions.AsyncKind)
            await SendAsync(CodexQuestions.Reply(request.Prompt, response), ct, questionReply: true);
        else
        {
            var result = request.Prompt.Kind switch
            {
                CodexPermissionRequests.Kind => CodexPermissionRequests.BuildResponse(request.Prompt.Payload, decision),
                "item/tool/requestUserInput" or "tool/requestUserInput" =>
                    response?["answers"] is JsonObject ? response : throw new ArgumentException("请回答待处理的问题。"),
                "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" when
                    decision is "accept" or "acceptForSession" or "decline" or "cancel" => Json.Node(new { decision }),
                _ => throw new IOException("请在 Codex 桌面处理此请求。")
            };
            await connection.RespondAsync(request.Id, result, ct);
        }
    }

    public async Task<AgentSettings> SettingsAsync(CancellationToken ct)
    {
        JsonObject current;
        lock (gate) current = (JsonObject)settings.DeepClone();
        string model = Text(current["model"]), provider = Text(current["modelProvider"]);
        string mode = Text(current["collaborationMode"]?["mode"]) is "plan" ? "plan" : "default";
        string effort = Text(current["effort"] ?? current["reasoningEffort"] ?? current["collaborationMode"]?["settings"]?["reasoning_effort"]);
        var models = await CodexSettingsCatalog.ModelsAsync(connection, provider, ct);
        string? usage;
        try { usage = CodexSettingsCatalog.Usage(await connection.CallAsync("account/rateLimits/read", new { }, ct)); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException) { usage = "套餐限额暂不可读。"; }
        return new AgentSettings(model, provider, mode, models, models.Count > 0, true,
            "修改将应用于原 Codex 会话的后续轮次。", effort, models.Any(m => m.ReasoningEfforts?.Count > 0), usage,
            true, CodexPermissions.Current(Json.Node(new { latestThreadSettings = current })), true);
    }

    public async Task ConfigureAsync(string model, string provider, string mode, string? effort, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || mode is not ("default" or "plan")) throw new ArgumentException("模型或模式无效。");
        string previous;
        lock (gate)
        {
            if (lite) RequireIdle();
            previous = Text(settings["effort"] ?? settings["reasoningEffort"]);
        }
        var models = await CodexSettingsCatalog.ModelsAsync(connection, provider, ct);
        var selected = models.FirstOrDefault(m => m.Id == model.Trim())
            ?? throw new IOException("该模型不在当前 Codex 模型列表。");
        string? reasoning = CodexSettingsCatalog.SelectEffort(selected, effort, previous);
        var collaboration = new { mode, settings = new { model = selected.Id, reasoning_effort = reasoning, developer_instructions = (string?)null } };
        long revision;
        lock (gate)
        {
            if (lite) RequireIdle();
            revision = settingsRevision;
        }
        await connection.CallAsync("thread/settings/update", new { threadId, model = selected.Id, effort = reasoning, collaborationMode = collaboration }, ct);
        lock (gate)
        {
            // Some versions acknowledge settings without broadcasting an update
            // to the sender. A newer native notification always wins.
            if (settingsRevision != revision) return;
            settings["model"] = selected.Id;
            settings["effort"] = reasoning;
            settings["reasoningEffort"] = reasoning;
            settings["collaborationMode"] = Json.Node(collaboration);
            settingsRevision++;
            Changed?.Invoke(View());
        }
    }

    public Task ConfigurePermissionsAsync(string permission, CancellationToken ct)
    {
        lock (gate) RequireIdle();
        var settings = CodexPermissions.Build(permission);
        return connection.CallAsync("thread/settings/update", new { threadId, permissions = permission,
            approvalPolicy = settings["approvalPolicy"] }, ct);
    }

    private void RequireIdle()
    {
        if (View().Status == "active") throw new IOException("请等待当前任务结束后修改会话设置。");
    }

    private static string RequestKey(JsonNode request) => "codex-live:" + request.ToJsonString();

    internal async Task UnsubscribeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await connection.CallAsync("thread/unsubscribe", new { threadId }, timeout.Token); }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            // Disposing our own transport also drops this subscription.
            ConnectionDiagnostics.Record("codex", "unsubscribe-failed", connection.TraceId, error: ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        if (earlierHistory is not null) await earlierHistory;
        await connection.DisposeAsync();
        lifetime.Dispose();
    }
}
