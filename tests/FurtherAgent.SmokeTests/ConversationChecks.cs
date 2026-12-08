using FurtherAgent.Core;
using FurtherAgent.Mobile;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class ConversationChecks
{
    public static void Run(Action<bool, string> check)
    {
        string home = Path.Combine(Path.GetTempPath(), "fa-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, "sessions"));
        try
        {
            string ordinary = Guid.NewGuid().ToString(), guardian = Guid.NewGuid().ToString(), worker = Guid.NewGuid().ToString();
            string headless = Guid.NewGuid().ToString(), desktopExec = Guid.NewGuid().ToString();
            void Metadata(string id, object source, string? originator = null) => File.WriteAllText(Path.Combine(home, "sessions", $"rollout-{id}.jsonl"),
                Json.Node(new { type = "session_meta", payload = new { id, cwd = "D:/project", source, originator } }).ToJsonString() + "\n");
            Metadata(ordinary, "cli"); Metadata(guardian, new { subagent = new { other = "guardian" } }); Metadata(worker, new { subagent = new { thread_spawn = new { parent_thread_id = ordinary } } });
            Metadata(headless, "exec", "codex_exec"); Metadata(desktopExec, "exec", "Codex Desktop");
            var listed = CodexSessionCatalog.Enrich(home, [new(ordinary, "Guardian review", ""), new(guardian, "renamed review", ""), new(worker, "worker", ""),
                new(headless, "background command", ""), new(desktopExec, "desktop exec", "")]).ToList();
            check(listed.Select(s => s.Id).ToHashSet().SetEquals([ordinary, desktopExec]) && listed.All(s => s.Cwd == "D:/project"),
                "stored catalog hides internal and headless rollouts while retaining ordinary titles and desktop exec");
        }
        finally { Directory.Delete(home, true); }
        RunCatalogAsync(check).GetAwaiter().GetResult();
        var entries = new List<ChatEntry>();
        for (int i = 0; i < 12; i++)
        {
            entries.Add(new("user", "question " + i));
            entries.Add(new("工具", new string('x', 100000), "private tool details"));
            entries.Add(new("推理摘要", "reasoning payload"));
            entries.Add(new("assistant", "answer " + i, "extra process detail"));
        }
        var source = new SessionView("s", "s", "", "active", "turn", entries, [new("approve", "command", "Approval", "decision", null)]);
        var latest = HistoryPaging.Latest(source);
        check(latest.Messages.Count == 8 && latest.History?.Total == 24 && latest.Messages.All(HistoryPaging.IsConversation), "eight-record page counts only human and assistant messages");
        check(latest.Messages.All(m => m.Detail is null) && JsonSerializer.SerializeToUtf8Bytes(latest, Json.Options).Length < 4096,
            "tool bodies and process details are removed before network serialization");
        check(latest.Prompts.Count == 1 && latest.TurnId == "turn", "conversation filtering preserves approvals and running state");
        var toolOnlyChange = source with { Messages = entries.Select(m => m.Role == "工具" ? m with { Text = "new tool output" } : m).ToList() };
        check(HistoryPaging.Latest(toolOnlyChange).History!.Revision == latest.History!.Revision, "tool-only updates do not invalidate conversation cache");
        var previous = HistoryPaging.Page(source, latest.History!.Start, latest.History.Revision);
        check(previous.Messages.Count == 8 && previous.Messages[0].Text == "question 4", "filtered history paginates without losing conversation messages");
        var html = Transcript.Render(source);
        check(!html.Contains("private tool details") && !html.Contains("reasoning payload") && html.Contains("分析任务与规划步骤") && html.Contains("class='operations'") && !html.Contains("extra process detail"), "process entries are available inside collapsed groups without leaking assistant detail");
    }

    public static async Task RunCatalogAsync(Action<bool, string> check)
    {
        await using var server = new CatalogMetadata();
        var native = await CodexSessionCatalog.ReadNativeAsync(server, new HashSet<string> { "headless-indexed" }, default);
        check(native.Select(thread => thread.Id).SequenceEqual(new[] { "ordinary", "archived", "desktop-exec", "older" }) && native[0].Title == "Guardian review",
            "native catalog filters headless exec from source metadata or the state index and preserves desktop exec");
        check(native[^1].Title == "older title…" && SessionInfo.FormatListLabel(new string('a', 158) + "📎extra").Length == 159,
            "native title fallback stays on one bounded line and never splits a surrogate pair");
        check(server.Calls.Select(call => (call["archived"]!.GetValue<bool>(), call["cursor"]?.GetValue<string>())).SequenceEqual(
            new (bool, string?)[] { (false, null), (false, "next"), (true, null) }) &&
            server.Calls.All(call => call["useStateDbOnly"]!.GetValue<bool>() &&
                call["sourceKinds"]!.AsArray().Select(value => value!.GetValue<string>()).SequenceEqual(["cli", "vscode", "exec", "appServer", "unknown"])),
            "native catalog reads top-level sources, including app-server creations, from the paginated state index");
    }

    private sealed class CatalogMetadata : ICodexMetadata
    {
        public List<JsonNode> Calls { get; } = [];

        public Task<JsonNode> CallAsync(string method, object args, CancellationToken ct)
        {
            if (method != "thread/list") throw new InvalidOperationException(method);
            var call = Json.Node(args);
            Calls.Add(call);
            string page = call["archived"]!.GetValue<bool>() ? """
                {"data":[{"id":"archived","preview":"archived title","updatedAt":20,"source":"vscode"},
                          {"id":"guardian-legacy","name":"review renamed","updatedAt":40,"threadSource":"subagent"}],"nextCursor":null}
                """ : call["cursor"] is null ? """
                {"data":[{"id":"guardian","name":"internal","updatedAt":50,"threadSource":"guardian_review"},
                          {"id":"compact","name":"internal","updatedAt":40,"source":{"subAgent":"compact"}},
                          {"id":"ordinary","name":"Guardian review","updatedAt":15,"recencyAt":30,"source":"vscode"}],"nextCursor":"next"}
                """ : """
                {"data":[{"id":"worker","name":"worker","updatedAt":17,"parentThreadId":"ordinary"},
                          {"id":"headless-indexed","name":"indexed","updatedAt":48,"source":"exec","threadSource":"user"},
                          {"id":"headless-native","name":"shell","updatedAt":45,"source":"exec","originator":"codex_exec","threadSource":"user"},
                          {"id":"desktop-exec","name":"desktop","updatedAt":18,"source":"exec","originator":"Codex Desktop"},
                          {"id":"older","preview":"older title\nsecond line of the prompt","updatedAt":10,"source":"appServer"}],"nextCursor":null}
                """;
            return Task.FromResult(JsonNode.Parse(page)!);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
