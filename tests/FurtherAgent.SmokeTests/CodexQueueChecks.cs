using System.Text.Json.Nodes;
using FurtherAgent.Core;

internal static class CodexQueueChecks
{
    private const string ThreadId = "018924dc-4bac-754f-ad02-33ff2d87f128";
    private const string MessageId = "018924dc-4bac-754f-ad02-33ff2d87f129";
    private const string QueuedId = "018924dc-4bac-754f-ad02-33ff2d87f130";
    private const string Message = "继续原会话。\n请保留这段换行。";

    internal static async Task Run(Action<bool, string> check)
    {
        var bridge = new Metadata(method => method switch
        {
            "thread/read" => SavedThread(),
            "thread/turns/list" => TurnPage(SavedTurn()),
            "thread/queue/list" => Json.Node(new { data = new[] { QueuedSubmission(MessageId) } }),
            _ => throw new InvalidOperationException("Unexpected Codex method: " + method)
        });
        var initial = await CodexQueuedSession.ReadInitialAsync(bridge, ThreadId, default);
        var attached = initial.View;
        check(attached.Id == ThreadId && attached.Title == "Saved Codex thread" &&
            attached.Messages.Single().Text == "原会话中的回复" && !attached.CanSend && attached.CanSteer == false && attached.CanConfigure == false,
            "stored history never grants input or model changes through the Codex queue");
        check(attached.Status == "idle" && attached.PendingMessages == 1 && attached.CanStop == false && attached.TurnId is null &&
            attached.Prompts.Count == 0,
            "Codex queue view reports pending input without a live turn or approval controls");
        check(bridge.Calls.Count == 3 &&
            bridge.Calls.Select(call => call.Method).ToHashSet().SetEquals(["thread/read", "thread/turns/list", "thread/queue/list"]) &&
            bridge.Calls[0].Parameters["includeTurns"]?.GetValue<bool>() == false &&
            bridge.Calls[1].Parameters["limit"]?.GetValue<int>() == CodexQueuedHistory.PageSize &&
            bridge.Calls[1].Parameters["itemsView"]?.ToString() == "summary" &&
            bridge.Calls[1].Parameters["deferImages"]?.GetValue<bool>() == true &&
            bridge.Calls.All(call => call.Parameters["threadId"]?.ToString() == ThreadId),
            "Codex queue attachment reads a bounded first page for the selected thread without resuming it");

        var legacy = CodexDirectInput.Normalize(new AgentInfo("codex", "fixture", true, ""),
            attached with { CanSend = true, Status = "codexStatePending", CanConfigure = true });
        check(!legacy.CanSend && legacy.CanConfigure == false && legacy.Status == "readOnly" &&
            !CodexDirectInput.Unavailable(new AgentInfo("antigravity", "fixture", true, ""), attached),
            "a legacy queue host cannot send through a new controller and other adapters retain their capabilities");

        var older = new Metadata(method => method switch
        {
            "thread/read" => SavedThread(),
            "thread/queue/list" or "thread/turns/list" => throw new CodexAppServerRequestException(method, "Method not found", -32601),
            _ => throw new InvalidOperationException("Unexpected Codex method: " + method)
        });
        var readOnly = await CodexQueuedSession.ReadAsync(older, ThreadId, default);
        check(readOnly.Id == ThreadId && readOnly.Status == "idle" && !readOnly.CanSend &&
            readOnly.CanStop == false && readOnly.Messages.Single().Text == "原会话中的回复" &&
            older.Calls.Any(call => call.Method == "thread/read" && call.Parameters["includeTurns"]?.GetValue<bool>() == true),
            "legacy Codex without native paging and queue falls back to the original full read-only history");

        await CheckCachedAttachAsync(initial, check);
        await CheckSavedStateAsync(check);
        await CheckOlderExpansionAsync(check);
        await CheckStableBackfillAsync(check);
        await CheckWatchedTurnAfterLeaveAsync(initial, check);
    }

    private static async Task CheckStableBackfillAsync(Action<bool, string> check)
    {
        const int count = CodexQueuedHistory.DetailBatch * 3 + 2;
        string live = "current";
        var requests = new Metadata((method, args) =>
        {
            if (method == "thread/read") return SavedThread();
            if (method == "thread/turns/list")
            {
                int offset = int.Parse(args["cursor"]?.ToString() ?? "0");
                int take = Math.Min(count - offset, args["limit"]!.GetValue<int>());
                var turns = new JsonArray();
                foreach (int index in Enumerable.Range(offset, take))
                {
                    var turn = SavedTurn(index == 0 ? live : "summary", index.ToString());
                    turn["itemsView"] = "summary";
                    if (index == 0) turn["status"] = "inProgress";
                    turns.Add(turn);
                }
                return new JsonObject { ["data"] = turns,
                    ["nextCursor"] = offset + take < count ? (offset + take).ToString() : null };
            }
            if (method != "thread/items/list") throw new InvalidOperationException(method);
            string id = args["turnId"]!.ToString();
            if (id == "1") return Json.Node(new { data = Array.Empty<object>() });
            return Json.Node(new { data = new[] { new { turnId = id, item = new
                { type = "agentMessage", id = "extra", text = "detail-" + id } } } });
        });
        static SessionView Snapshot(CodexQueuedHistory h) => CodexSavedSession.ToView(h.Thread, h.Visible);
        var start = await CodexQueuedHistory.OpenAsync(requests, ThreadId, default);
        var first = await start.RefreshAsync(requests, ThreadId, default);
        var window = HistoryPaging.Latest(Snapshot(first)).History!;
        var second = await first.RefreshAsync(requests, ThreadId, default);
        check(first.MoreDetails && second.MoreDetails && second.Projected.Count > first.Projected.Count &&
            HistoryPaging.Page(Snapshot(second), window.Start, window.Revision).End == window.Start,
            "a second background detail batch keeps the first paging revision valid");
        live = "updated";
        var next = await second.RefreshAsync(requests, ThreadId, default);
        check(next.MoreDetails && Snapshot(next).Messages.Last().Text == live,
            "a stable history preview still follows a change in the active turn");
        for (int i = 0; next.MoreDetails && i < count; i++)
            next = await next.RefreshAsync(requests, ThreadId, default);
        check(!next.MoreDetails && Snapshot(next).Messages.Any(m => m.Text == "detail-" + (count - 1)) &&
            requests.Calls.Count(c => c.Method == "thread/items/list" && c.Parameters["turnId"]?.ToString() == "1") == 1,
            "empty details cannot starve older turns and the final history includes the oldest detail");
    }

    private static async Task CheckCachedAttachAsync(CodexQueuedSession.Initial initial, Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var extraOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int opens = 0;
        initial = initial with { View = initial.View with { Status = "idle", PendingMessages = 0 } };
        const string refreshedReply = "刷新后的回复";
        await using var session = new CodexQueuedSession(initial, async ct =>
        {
            if (Interlocked.Increment(ref opens) > 1) extraOpen.TrySetResult();
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new Metadata(method => method switch
            {
                "thread/read" => SavedThread(),
                "thread/turns/list" => TurnPage(SavedTurn(refreshedReply)),
                "thread/queue/list" => Json.Node(new { data = Array.Empty<object>() }),
                _ => throw new InvalidOperationException("Unexpected Codex method: " + method)
            });
        }, view => refreshed.TrySetResult(view));

        var cached = await Task.Run(() => session.AttachCached(deadline.Token)).WaitAsync(deadline.Token);
        await entered.Task.WaitAsync(deadline.Token);
        check(cached.Id == ThreadId && cached.Messages.Single().Text == "原会话中的回复" && !cached.CanSend &&
            !refreshed.Task.IsCompleted,
            "reopening Codex immediately returns the cached history and keeps sending disabled during blocked metadata refresh");
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => session.AttachCached(deadline.Token))))
            .WaitAsync(deadline.Token);

        release.SetResult();
        var latest = await refreshed.Task.WaitAsync(deadline.Token);
        check(latest.Id == ThreadId && latest.Messages.Single().Text == refreshedReply && !latest.CanSend,
            "Codex publishes refreshed read-only history for the same thread");
        await Task.WhenAny(extraOpen.Task, Task.Delay(TimeSpan.FromMilliseconds(500), deadline.Token));
        check(Volatile.Read(ref opens) == 1, "repeated Codex attachments share a single outstanding metadata refresh");
    }

    private static async Task CheckSavedStateAsync(Action<bool, string> check)
    {
        var metadata = SavedThread();
        metadata["thread"]!["turns"]![0]!["status"] = "interrupted";
        var bridge = new Metadata(method => method switch
        {
            "thread/read" => (JsonObject)metadata.DeepClone(),
            "thread/turns/list" => TurnPage(metadata["thread"]!["turns"]![0]!.DeepClone()),
            "thread/queue/list" => Json.Node(new { data = Array.Empty<object>() }),
            _ => throw new InvalidOperationException(method)
        });
        var view = await CodexQueuedSession.ReadAsync(bridge, ThreadId, default);
        check(view.Status == "readOnly" && !view.CanSend && view.CanStop == false,
            "storage-only interruption without a terminal timestamp does not claim Codex has stopped");
        var path = Path.Combine(Path.GetTempPath(), $"rollout-{Guid.NewGuid():N}.jsonl");
        static string Event(string type, string turnId) => Json.Node(new { type = "event_msg",
            payload = new { type, turn_id = turnId } }).ToJsonString() + "\n";
        try
        {
            metadata["thread"]!["path"] = path;
            await File.WriteAllTextAsync(path, Json.Node(new { type = "session_meta", payload = new { id = ThreadId } })
                .ToJsonString() + "\n" + Event("task_started", "old-turn") + Event("task_complete", "another"));
            view = await CodexQueuedSession.ReadAsync(bridge, ThreadId, default);
            check(view.Status == "active" && !view.CanSend && view.CanStop == false,
                "only the matching lifecycle event identifies a running turn from an unloaded reader");
            await File.AppendAllTextAsync(path, new string('x', 2_450_000) + "\n");
            metadata["thread"]!["turns"]![0]!["items"]![0]!["phase"] = "final_answer";
            var tracking = await CodexQueuedSession.ReadInitialAsync(bridge, ThreadId, default);
            check(tracking.View.Status == "active", "a summary marked final cannot hide an active native turn behind a large tool result");
            await File.AppendAllTextAsync(path, Event("task_complete", "old-turn") + Event("task_started", "another") + "{");
            check(tracking.History.Lifecycle.Read(tracking.History.Thread, "old-turn") == "idle",
                "lifecycle tracking reads newly appended records and ignores another turn and incomplete JSON");
            metadata["thread"]!["turns"]![0]!["items"]![0]!.AsObject().Remove("phase");
            view = await CodexQueuedSession.ReadAsync(bridge, ThreadId, default);
            check(view.Status == "idle", "matching completion wins over an unrelated turn and a partial final line");
            await File.WriteAllTextAsync(path, Json.Node(new { type = "session_meta", payload = new { id = "different" } })
                .ToJsonString() + "\n" + Event("task_started", "old-turn"));
            view = await CodexQueuedSession.ReadAsync(bridge, ThreadId, default);
            check(view.Status == "readOnly", "a different session's history cannot supply lifecycle evidence");
        }
        finally
        {
            File.Delete(path);
            metadata["thread"]!.AsObject().Remove("path");
        }
        var turn = metadata["thread"]!["turns"]![0]!;
        turn["status"] = "inProgress";
        view = await CodexQueuedSession.ReadAsync(bridge, ThreadId, default);
        check(view.Status == "active" && !view.CanSend && view.CanStop == false, "stored in-progress turn is active without claiming a live controller");
        turn["items"]![0]!["phase"] = "final_answer";
        turn["status"] = "interrupted";
        view = await CodexQueuedSession.ReadAsync(bridge, ThreadId, default);
        check(view.Status == "idle", "a final answer resolves ambiguous interrupted storage without waiting indefinitely");
        turn["status"] = "failed";
        turn["error"] = Json.Node(new { codexErrorInfo = "rateLimitExceeded", message = "fixture rate limited" });
        view = await CodexQueuedSession.ReadAsync(bridge, ThreadId, default);
        check(view.Status == "error" && view.Prompts.Count == 0,
            "read-only failure never offers a recovery action that would enqueue input");
    }

    private static async Task CheckOlderExpansionAsync(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        int notifications = 0;
        var newest = SavedTurn("最新正文", "latest");
        var requests = new Metadata((method, args) => method switch
        {
            "thread/read" => SavedThread(),
            "thread/turns/list" when args["cursor"]?.GetValue<string>() == "older-cursor" => TurnPage(
                Enumerable.Range(1, 10).Reverse().Select(i => SavedTurn($"较早正文 {i}", $"older-{i}")).ToArray()),
            "thread/turns/list" => new JsonObject
            {
                ["data"] = new JsonArray(newest.DeepClone()), ["nextCursor"] = "older-cursor"
            },
            "thread/queue/list" => Json.Node(new { data = Array.Empty<object>() }),
            _ => throw new InvalidOperationException(method)
        });
        var seed = await CodexQueuedSession.ReadInitialAsync(requests, ThreadId, timeout.Token);
        check(seed.View.Messages.Single().Text == "最新正文" && seed.History.HasOlder &&
            requests.Calls.All(call => call.Parameters["cursor"] is null),
            "cold Codex attach returns newest history without fetching any older native page");

        var expanded = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = new CodexQueuedSession(seed, _ => Task.FromResult<ICodexMetadata>(requests),
            value => expanded.TrySetResult(value), _ => Interlocked.Increment(ref notifications));
        var history = await expanded.Task.WaitAsync(timeout.Token);
        var latest = HistoryPaging.Latest(history);
        var earlier = HistoryPaging.Page(history, latest.History!.Start, latest.History.Revision);
        check(history.Messages.Count == 11 && history.Messages[0].Text == "较早正文 1" &&
            earlier.Total == 11 && earlier.End == latest.History.Start &&
            earlier.Messages[0].Text == "较早正文 1" && Volatile.Read(ref notifications) == 0,
            "background expansion restores the controller's exact older page without notifying historical completed turns");
    }

    private static async Task CheckWatchedTurnAfterLeaveAsync(CodexQueuedSession.Initial initial, Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var detected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<SessionCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        int observations = 0;
        initial = initial with { View = initial.View with { Status = "idle", PendingMessages = 0 } };
        await using var session = new CodexQueuedSession(initial, _ =>
        {
            int index = Interlocked.Increment(ref observations);
            var external = SavedTurn("B 侧回复", "b-turn");
            external["status"] = index == 1 ? "interrupted" : "completed";
            return Task.FromResult<ICodexMetadata>(new Metadata(method => method switch
            {
                "thread/read" => SavedThread(),
                "thread/turns/list" => TurnPage(external, SavedTurn()),
                "thread/queue/list" => Json.Node(new { data = Array.Empty<object>() }),
                _ => throw new InvalidOperationException(method)
            }));
        }, snapshot =>
        {
            if (snapshot.Status == "readOnly") detected.TrySetResult();
        }, notice => completed.TrySetResult(notice));

        session.SetObserved(true);
        session.AttachCached(timeout.Token);
        await detected.Task.WaitAsync(timeout.Token);
        session.SetObserved(false);
        var notice = await completed.Task.WaitAsync(timeout.Token);
        check(notice.TurnId == "b-turn" && session.View.Status == "idle",
            "a detected turn begun directly in Codex continues monitoring after the last viewer leaves");
    }

    private static JsonNode TurnPage(params JsonNode[] turns) => new JsonObject
    { ["data"] = new JsonArray(turns), ["nextCursor"] = null };

    private static JsonNode SavedThread(string reply = "原会话中的回复") => Json.Node(new
    {
        thread = new
        {
            id = ThreadId, name = "Saved Codex thread", cwd = "E:/fixture", status = new { type = "notLoaded" },
            turns = new[] { SavedTurn(reply) }
        }
    });

    private static JsonNode SavedTurn(string reply = "原会话中的回复", string id = "old-turn", string? submitted = null)
    {
        var items = new JsonArray();
        if (submitted is not null) items.Add(Json.Node(new
        {
            type = "userMessage", id = "input", clientId = submitted, content = new[] { new { type = "text", text = Message } }
        }));
        items.Add(Json.Node(new { type = "agentMessage", id = "answer", text = reply }));
        return new JsonObject { ["id"] = id, ["status"] = "completed", ["items"] = items };
    }

    private static object QueuedSubmission(string clientUserMessageId) => new
    {
        id = QueuedId, clientUserMessageId,
        input = new[] { new { type = "text", text = Message, textElements = Array.Empty<object>() } }
    };

    private sealed class Metadata(Func<string, JsonNode, JsonNode> result) : ICodexMetadata
    {
        public Metadata(Func<string, JsonNode> result) : this((method, _) => result(method)) { }
        public List<(string Method, JsonNode Parameters)> Calls { get; } = [];

        public Task<JsonNode> CallAsync(string method, object args, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var parameters = Json.Node(args);
            Calls.Add((method, parameters));
            return Task.FromResult(result(method, parameters));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
