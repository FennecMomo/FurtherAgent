using FurtherAgent.Core;

internal static class CodexLiteChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var streamed = Json.Node(new[] { new { id = "user", text = "Hello" }, new { id = "answer", text = "Par" } }).AsArray();
        var summary = Json.Node(new { itemsView = "summary", items = new[] { new { id = "answer", text = "Complete" } } }).AsObject();
        CodexLiveSession.MergeTurnItems(summary, streamed);
        check(summary["items"]!.AsArray().Count == 2 && summary["items"]![0]!["text"]!.ToString() == "Hello" &&
            summary["items"]![1]!["text"]!.ToString() == "Complete", "summary preserves input and updates answer");
        string root = Directory.CreateTempSubdirectory("fa-lite-").FullName;
        string home = Path.Combine(root, "codex");
        string first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
        string second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        string Request() => Guid.NewGuid().ToString("N");
        try
        {
            SessionInfo one;
            await using (var adapter = CodexDesktopAdapter.Lite(home))
            {
                check(adapter.Info.DedicatedChat && (await adapter.ListAsync(ct)).Count == 0, "Lite starts empty");
                one = await adapter.CreateAsync(Request(), "lite:open", first, ct);
                var view = await adapter.AttachAsync(one.Id, ct);
                check(view.Id == one.Id && view.CanSend && CodexWorkspaces.SamePath(view.Cwd, first), "CLI stdio live attach");
            }
            await using var restarted = CodexDesktopAdapter.Lite(home);
            check((await restarted.CreateAsync(Request(), "lite:open", first, ct)).Id == one.Id &&
                (await restarted.AttachAsync(one.Id, ct)).Id == one.Id, "persistent workspace binding");
            var two = await restarted.CreateAsync(Request(), "lite:open", second, ct);
            check(two.Id != one.Id && (await restarted.ListAsync(ct)).Count == 2, "workspace isolation");
            string reset = Request();
            var replacement = await restarted.CreateAsync(reset, "lite:reset", first, ct);
            check(replacement.Id != one.Id && (await restarted.CreateAsync(reset, "lite:reset", first, ct)).Id == replacement.Id,
                "explicit reset is idempotent");
            bool rejected = false;
            try { await restarted.AttachAsync(one.Id, ct); } catch (IOException) { rejected = true; }
            check(rejected && (await restarted.CreateAsync(Request(), "lite:open", second, ct)).Id == two.Id, "old thread hidden; second unchanged");
        }
        finally { Directory.Delete(root, true); }
    }
}
