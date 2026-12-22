using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using FurtherAgent.Core;

internal static class CodexLiveChecks
{
    private const string Id = "018924dc-4bac-754f-ad02-33ff2d87f128";
    private const string Turn = "fixture-turn";

    public static async Task Run(Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        await using var oversized = new OversizedSummary();
        var index = await CodexLiveHistory.ReadPageAsync(oversized, Id, "same-cursor", ct);
        check(oversized.Limits.SequenceEqual([64, 32, 16, 8, 4, 2, 1, 1]) &&
            index["nextCursor"]?.ToString() == "next-page",
            "one unsplittable summary falls back to the turn index without losing its continuation cursor");
        var portPicker = new TcpListener(IPAddress.Loopback, 0);
        portPicker.Start();
        int port = ((IPEndPoint)portPicker.LocalEndpoint).Port;
        portPicker.Stop();
        using var server = new HttpListener();
        server.Prefixes.Add($"http://127.0.0.1:{port}/");
        server.Start();
        await using var controller = new CodexLiveSession(Id);
        var streamed = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var olderReady = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<SessionCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += view =>
        {
            if (view.Messages.Any(message => message.Text == "第一段第二段")) streamed.TrySetResult(view);
            if (view.Messages.Any(message => message.Text == "旧回复")) olderReady.TrySetResult(view);
            if (view.Prompts.Count > 0) approval.TrySetResult(view);
        };
        controller.Completed += item => finished.TrySetResult(item);
        var failures = new System.Collections.Concurrent.ConcurrentQueue<SessionFailure>();
        controller.Failed += failures.Enqueue;
        var attach = controller.AttachAsync($"ws://127.0.0.1:{port}/", ct);
        var web = await (await server.GetContextAsync().WaitAsync(ct)).AcceptWebSocketAsync(null);
        using var socket = web.WebSocket;
        async Task<JsonNode> ReadAsync()
        {
            using var message = new MemoryStream();
            byte[] buffer = new byte[4096];
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (part.MessageType != WebSocketMessageType.Text) throw new IOException("Fixture socket closed.");
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;
                message.Position = 0;
                return JsonNode.Parse(message)!;
            }
        }
        Task WriteAsync(object value) => socket.SendAsync(Encoding.UTF8.GetBytes(Json.Node(value).ToJsonString(Json.Options)).AsMemory(),
            WebSocketMessageType.Text, true, ct).AsTask();
        Task ReplyAsync(JsonNode request, object result) => WriteAsync(new { id = request["id"], result });
        Task NotifyAsync(string method, object parameters) => WriteAsync(new { method, @params = parameters });
        async Task OversizedResultAsync(JsonNode request)
        {
            var prefix = Encoding.UTF8.GetBytes("{\"id\":" + request["id"] + ",\"result\":{\"ignored\":\"");
            await socket.SendAsync(prefix.AsMemory(), WebSocketMessageType.Text, false, ct);
            var chunk = Enumerable.Repeat((byte)'x', 64 * 1024).ToArray();
            for (int size = 0; size < Frames.MaxBytes; size += chunk.Length)
                await socket.SendAsync(chunk.AsMemory(), WebSocketMessageType.Text, false, ct);
            await socket.SendAsync("\"}}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
        }

        var init = await ReadAsync();
        check(init["method"]?.ToString() == "initialize", "shared Codex endpoint uses native initialization");
        await ReplyAsync(init, new { });
        var initialized = await ReadAsync();
        var resume = await ReadAsync();
        check(initialized["method"]?.ToString() == "initialized" && resume["method"]?.ToString() == "thread/resume" &&
            resume["params"]?["initialTurnsPage"]?["itemsView"]?.ToString() == "summary" &&
            resume["params"]?["threadId"]?.ToString() == Id, "shared endpoint subscribes to the exact saved Codex thread");
        await OversizedResultAsync(resume);
        var metadata = await ReadAsync();
        check(metadata["method"]?.ToString() == "thread/resume" && metadata["params"]?["threadId"]?.ToString() == Id &&
            metadata["params"]?["excludeTurns"]?.GetValue<bool>() == true && metadata["params"]?["initialTurnsPage"] is null,
            "an oversized first screen resumes only metadata on the existing live socket");
        await ReplyAsync(metadata, new { thread = new { id = Id, name = "已有会话", status = new { type = "idle" }, turns = Array.Empty<object>() },
            model = "fixture", modelProvider = "openai" });
        var deferred = await ReadAsync();
        check(deferred["method"]?.ToString() == "thread/turns/list" && deferred["params"]?["cursor"] is null &&
            deferred["params"]?["deferImages"]?.GetValue<bool>() == true,
            "the replacement first screen explicitly defers inline images");
        await ReplyAsync(deferred, new { data = Array.Empty<object>(), nextCursor = "older" });
        var ready = await attach;
        check(ready.Id == Id && ready.CanSend && ready.CanSteer == true && ready.CanStop == false, "shared thread reports exact live capabilities");
        var older = await ReadAsync();
        check(ready.Messages.Count == 0 && older["method"]?.ToString() == "thread/turns/list" &&
            older["params"]?["cursor"]?.ToString() == "older" && older["params"]?["deferImages"]?.GetValue<bool>() == true &&
            older["params"]?["itemsView"]?.ToString() == "summary", "shared attach loads compact history without inline image data");
        // Reproduce a native page crossing 32 MiB. The reader must drain to
        // EndOfMessage, retry only this cursor and process subsequent live frames.
        await OversizedResultAsync(older);
        var retry = await ReadAsync();
        check(retry["method"]?.ToString() == "thread/turns/list" && retry["params"]?["cursor"]?.ToString() == "older" &&
            retry["params"]?["limit"]?.GetValue<int>() < older["params"]?["limit"]?.GetValue<int>(),
            "oversized local history result retries the same cursor at a smaller size on the original live socket");
        older = retry;
        var detailed = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += view => { if (view.Messages.Any(m => m.Text == "追加输入")) detailed.TrySetResult(view); };
        await ReplyAsync(older, new { data = new object[] { new { id = "old-turn", status = "completed",
            itemsView = "summary", items = new[] { new { id = "old-reply", type = "agentMessage", text = "旧回复" } } },
            new { id = "stale", status = "inProgress", items = Array.Empty<object>() } } });
        var hydrated = await olderReady.Task.WaitAsync(ct);
        check(hydrated.Status == "idle" && hydrated.TurnId is null && hydrated.CanStop == false,
            "an unfinished historical turn cannot hijack steering or stop after a later completion");
        check(!finished.Task.IsCompleted, "hydrating older completed turns does not emit a completion notification");
        var details = await ReadAsync();
        check(details["method"]?.ToString() == "thread/items/list" && details["params"]?["turnId"]?.ToString() == "old-turn" &&
            details["params"]?["deferOutput"]?["commandExecution"]?.GetValue<bool>() == true,
            "item hydration defers raw command output and addresses the exact turn");
        await ReplyAsync(details, new { data = new[] { new { turnId = "old-turn",
            item = new { id = "steer", type = "steeringUserMessage", status = "accepted", input = new[] { new { type = "text", text = "追加输入" } } } } },
            nextCursor = "more-items" });
        var more = await ReadAsync();
        check(more["params"]?["cursor"]?.ToString() == "more-items", "turn details follow the item continuation cursor");
        // This partial page omits the answer already available in the summary.
        await ReplyAsync(more, new { data = new object[] {
            new { turnId = "old-turn", item = new { id = "c", type = "commandExecution", command = "git status", aggregatedOutput = "private-output" } } } });
        var expanded = await detailed.Task.WaitAsync(ct);
        check(expanded.Messages.First().Text == "追加输入" && expanded.Messages.Last().Text == "旧回复" &&
            expanded.Messages.Count == 3 && !Json.Node(expanded).ToJsonString().Contains("private-output"),
            "deferred item pages restore steering and operation order without retaining tool payloads");

        var uncertain = controller.SendAsync("未收到确认", ct);
        await ReplyAsync(await ReadAsync(), new { });
        try { await uncertain; throw new InvalidOperationException("Missing turn receipt was treated as accepted."); }
        catch (SubmissionUncertainException) { }
        var afterUncertain = await controller.AttachAsync("", ct);
        check(afterUncertain.CanSend && afterUncertain.Messages.All(m => m.Text != "未收到确认"),
            "an unconfirmed start leaves no false echo and does not permanently lock the session");

        var submit = controller.SendAsync("开始这一轮", ct);
        var start = await ReadAsync();
        check(start["method"]?.ToString() == "turn/start" && start["params"]?["threadId"]?.ToString() == Id, "idle Codex input starts a turn on the existing server");
        object turn = new { id = Turn, status = "inProgress", items = Array.Empty<object>() };
        await ReplyAsync(start, new { turn });
        await submit;
        var acknowledged = await controller.AttachAsync("", ct);
        check(acknowledged.Status == "active" && acknowledged.CanStop == true && acknowledged.TurnId == Turn,
            "a start receipt immediately exposes the running turn before the event arrives");
        var retrying = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += v => { if (v.StatusDetail?.Contains("正在重试") == true) retrying.TrySetResult(v); };
        await NotifyAsync("turn/started", new { threadId = Id, turn });
        await NotifyAsync("error", new { threadId = Id, turnId = Turn, willRetry = true, error = new { message = "request timed out" } });
        check((await retrying.Task.WaitAsync(ct)).Status == "active", "transient timeout is shown as retrying without terminal failure");
        await NotifyAsync("item/agentMessage/delta", new { threadId = Id, turnId = Turn, itemId = "answer", delta = "第一段" });
        await NotifyAsync("item/agentMessage/delta", new { threadId = Id, turnId = Turn, itemId = "answer", delta = "第二段" });
        var active = await streamed.Task.WaitAsync(ct);
        check(active.StatusDetail is null, "resumed output clears the retry notice");
        check(active.TurnId == Turn && active.CanStop == true && active.Messages.Last().Text == "第一段第二段",
            "native deltas update the live reply and retain the active turn identity");

        var change = controller.ConfigureAsync("fixture-next", "openai", "plan", "high", ct);
        var catalog = await ReadAsync();
        check(catalog["method"]?.ToString() == "model/list", "model selection uses the live endpoint");
        await ReplyAsync(catalog, new { data = new[] { new { model = "fixture-next", supportedReasoningEfforts = new[] { new { reasoningEffort = "high" } } } } });
        var update = await ReadAsync();
        check(update["method"]?.ToString() == "thread/settings/update" &&
            update["params"]?["threadId"]?.ToString() == Id && update["params"]?["model"]?.ToString() == "fixture-next" &&
            update["params"]?["effort"]?.ToString() == "high", "model and effort target the selected thread without stopping the current turn");
        await ReplyAsync(update, new { });
        await change;
        var switched = await controller.AttachAsync("", ct);
        check(switched.Model == "fixture-next" && switched.Mode == "plan" && switched.TurnId == Turn,
            "model acknowledgement persists even without a settings broadcast");

        var steer = controller.SendAsync("补充指令", ct);
        var follow = await ReadAsync();
        check(follow["method"]?.ToString() == "turn/steer" && follow["params"]?["expectedTurnId"]?.ToString() == Turn,
            "active Codex input steers the exact current turn");
        await ReplyAsync(follow, new { turnId = Turn });
        await steer;
        check((await controller.AttachAsync("", ct)).Messages.Count(m => m.Text == "补充指令") == 1,
            "steering receipt shows input immediately before the native echo");
        await NotifyAsync("item/completed", new { threadId = Id, turnId = Turn,
            item = new { id = "native-steer", clientId = follow["params"]?["clientUserMessageId"]?.ToString(), type = "userMessage",
                content = new[] { new { type = "text", text = "补充指令" } } } });

        await WriteAsync(new
        {
            id = 804, method = CodexPermissionRequests.Kind,
            @params = new { threadId = Id, turnId = Turn, reason = "fixture",
                permissions = new { network = new { enabled = true } } }
        });
        var prompted = await approval.Task.WaitAsync(ct);
        check(prompted.Messages.Count(m => m.Text == "补充指令") == 1,
            "the native item replaces the receipt without duplicating user text");
        var answer = controller.RespondAsync(prompted.Prompts.Single().Id, "acceptForSession", null, ct);
        var response = await ReadAsync();
        check(response["id"]?.ToString() == "804" && response["result"]?["scope"]?.ToString() == "session" &&
            response["result"]?["permissions"]?["network"]?["enabled"]?.GetValue<bool>() == true,
            "live native permission reply retains the request ID, requested scope and explicit session grant");
        await answer;
        await NotifyAsync("serverRequest/resolved", new { threadId = Id, requestId = 804 });

        var stop = controller.InterruptAsync(ct);
        var interrupt = await ReadAsync();
        check(interrupt["method"]?.ToString() == "turn/interrupt" && interrupt["params"]?["turnId"]?.ToString() == Turn,
            "stop targets the native active turn");
        await ReplyAsync(interrupt, new { });
        await stop;
        var stopped = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += v => { if (v.Status == "idle") stopped.TrySetResult(v); };
        await NotifyAsync("thread/status/changed", new { threadId = Id, status = new { type = "idle" } });
        var statusOnly = await stopped.Task.WaitAsync(ct);
        check(statusOnly.CanStop == false && statusOnly.TurnId is null && statusOnly.CanSend,
            "native idle clears the stale active turn before the final turn payload arrives");
        await NotifyAsync("turn/completed", new { threadId = Id, turn = new { id = Turn, status = "completed", items = Array.Empty<object>() } });
        var completion = await finished.Task.WaitAsync(ct);
        check(completion.SessionId == Id && completion.TurnId == Turn, "completion notification uses the authoritative live turn event");
        var idle = await controller.AttachAsync("", ct);
        check(idle.Status == "idle" && idle.CanStop == false && idle.TurnId is null && idle.Model == "fixture-next",
            "completion clears the stop target and retains the selected model");
        check(failures.IsEmpty, "history, transient retries and restored output never emit a failure");

        var configure = controller.ConfigurePermissionsAsync(":workspace", ct);
        var settings = await ReadAsync();
        check(settings["method"]?.ToString() == "thread/settings/update" &&
            settings["params"]?["threadId"]?.ToString() == Id &&
            settings["params"]?["permissions"]?.ToString() == ":workspace" &&
            settings["params"]?["approvalPolicy"]?.ToString() == "on-request",
            "permission settings change is scoped to the original idle thread");
        await ReplyAsync(settings, new { });
        await configure;
        var failed = new TaskCompletionSource<SessionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += v => { if (v.Status == "error") failed.TrySetResult(v); };
        await NotifyAsync("turn/started", new { threadId = Id, turn = new { id = "failed", status = "inProgress", items = Array.Empty<object>() } });
        await NotifyAsync("error", new { threadId = Id, turnId = "failed", willRetry = false,
            error = new { message = "unexpected status 401 Unauthorized: missing bearer, url: http://localhost/?token=private" } });
        await NotifyAsync("turn/completed", new { threadId = Id, turn = new { id = "failed", status = "failed" } });
        var failure = await failed.Task.WaitAsync(ct);
        check(failure.StatusDetail?.Contains("登录") == true && !failure.StatusDetail.Contains("private") && !failure.Prompts.Any(),
            "sparse terminal turn preserves the login explanation without forwarding headers or suggesting an automatic retry");
        check(failures.Single() is { SessionId: Id, TurnId: "failed" } first && first.Detail == failure.StatusDetail,
            "terminal failure notification agrees with the sanitized session status");
        var nextFailure = new TaskCompletionSource<SessionFailure>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Failed += f => { if (f.TurnId == "again") nextFailure.TrySetResult(f); };
        await NotifyAsync("turn/completed", new { threadId = Id, turn = new { id = "failed", status = "failed" } });
        await NotifyAsync("turn/completed", new { threadId = Id, turn = new { id = "cancel", status = "interrupted" } });
        await NotifyAsync("turn/completed", new { threadId = Id, turn = new { id = "again", status = "failed",
            error = new { message = "Your access token could not be refreshed because your refresh token was already used." } } });
        var second = await nextFailure.Task.WaitAsync(ct);
        check(failures.Count == 2 && second.Detail.Contains("已被使用") && second.EventId != failures.First().EventId,
            "duplicate turn callbacks and interruptions are silent while a new failed turn has its own reason");
    }

    private sealed class OversizedSummary : ICodexMetadata
    {
        public List<int> Limits { get; } = [];
        public Task<JsonNode> CallAsync(string method, object args, CancellationToken ct)
        {
            var request = Json.Node(args);
            if (method != "thread/turns/list" || request["cursor"]?.ToString() != "same-cursor" ||
                request["threadId"]?.ToString() != Id || Limits.Count >= 8) throw new InvalidOperationException();
            Limits.Add(request["limit"]!.GetValue<int>());
            if (request["itemsView"]?.ToString() != "notLoaded") throw new CodexHistoryPageTooLargeException();
            return Task.FromResult(Json.Node(new { data = new[] { new { id = "large", itemsView = "notLoaded" } }, nextCursor = "next-page" }));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
