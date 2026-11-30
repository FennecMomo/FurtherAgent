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
            void Metadata(string id, object source) => File.WriteAllText(Path.Combine(home, "sessions", $"rollout-{id}.jsonl"),
                Json.Node(new { type = "session_meta", payload = new { id, cwd = "D:/project", source } }).ToJsonString() + "\n");
            Metadata(ordinary, "cli"); Metadata(guardian, new { subagent = new { other = "guardian" } }); Metadata(worker, new { subagent = new { thread_spawn = new { parent_thread_id = ordinary } } });
            var listed = CodexSessionCatalog.Enrich(home, [new(ordinary, "Guardian review", ""), new(guardian, "renamed review", ""), new(worker, "worker", "")]).ToList();
            check(listed.Count == 1 && listed[0].Id == ordinary && listed[0].Cwd == "D:/project", "catalog filters internal source metadata, not ordinary user titles");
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
        var native = await CodexSessionCatalog.ReadNativeAsync(server, default);
        check(native.Select(thread => thread.Id).SequenceEqual(new[] { "ordinary", "archived", "older" }) && native[0].Title == "Guardian review",
            "native catalog excludes internal records without rollouts and retains normal and archived user chats");
        check(native[2].Title == "older title…" && SessionInfo.FormatListLabel(new string('a', 158) + "📎extra").Length == 159,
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
                          {"id":"older","preview":"older title\nsecond line of the prompt","updatedAt":10,"source":"appServer"}],"nextCursor":null}
                """;
            return Task.FromResult(JsonNode.Parse(page)!);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
