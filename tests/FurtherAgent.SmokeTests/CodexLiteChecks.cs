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
            // A fresh CLI profile can start a plugin marketplace git ls-remote
            // that survives the app-server and holds this temporary directory.
            // These offline session tests never use marketplace plugins.
            Directory.CreateDirectory(home);
            File.WriteAllText(Path.Combine(home, "config.toml"), "[features]\nplugins = false\n");
            if (OperatingSystem.IsWindows()) LoginLinks(root, check);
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
            await using var hub = new SharedAgentHub(() => CodexDesktopAdapter.Lite(home));
            await using var a = await hub.ConnectAsync(ct);
            await using var b = await hub.ConnectAsync(ct);
            await a.AttachAsync(replacement.Id, ct);
            await b.AttachAsync(replacement.Id, ct);
            SessionView? retired = null;
            b.Changed += v => retired = v;
            var nextRequest = Request();
            var next = await a.CreateAsync(nextRequest, "lite:reset", first, ct);
            check(next.Id != replacement.Id && retired is { Status: "readOnly", CanSend: false, CanConfigure: false },
                "reset retires a second controller's old Lite view");
            check((await a.CreateAsync(nextRequest, "lite:reset", first, ct)).Id == next.Id,
                "retry after the reset response was lost returns the same replacement");
            static async Task<bool> Rejected(Task action)
            {
                try { await action; return false; }
                catch (IOException) { return true; }
            }
            check(await Rejected(b.SettingsAsync(ct)) && await Rejected(b.CreateAsync(Request(), "lite:reset", first, ct)),
                "retired controller cannot operate or overwrite the newer conversation");
            check(await Rejected(a.AttachAsync(replacement.Id, ct)) && (await a.AttachAsync(next.Id, ct)).Id == next.Id,
                "invalidated links stay closed and the new Lite session attaches");
            check(await Rejected(a.CreateAsync(reset, "lite:reset", first, ct)) &&
                (await b.CreateAsync(Request(), "lite:open", first, ct)).Id == next.Id,
                "late replay of an older reset cannot undo the latest one");
            File.Delete(Path.Combine(home, "furtheragent", "create-requests", reset + ".previous"));
            check(await Rejected(a.CreateAsync(reset, "lite:reset", first, ct)) &&
                (await restarted.ListAsync(ct)).Any(s => s.Id == next.Id),
                "older unmarked creation requests cannot revive retired Lite threads");
        }
        finally
        {
            // The CLI can create read-only Git pack files in this disposable profile.
            if (OperatingSystem.IsWindows())
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
                    if (file.IsReadOnly) file.IsReadOnly = false;
            }
            Directory.Delete(root, true);
        }
    }

    private static void LoginLinks(string root, Action<bool, string> check)
    {
        string owner = Directory.CreateDirectory(Path.Combine(root, "desktop")).FullName;
        string follower = Directory.CreateDirectory(Path.Combine(root, "lite-login")).FullName;
        string file = Path.Combine(owner, "auth.json"), link = Path.Combine(follower, "auth.json");
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (IOException) { return true; }
        }
        File.WriteAllText(file, "sample");
        File.WriteAllText(link, "independent");
        check(CodexLiteLogin.Prepare(follower) is null && Rejected(() => CodexLiteLogin.Bind(owner, follower)) &&
            File.ReadAllText(link) == "independent", "unrelated profiles and independent Lite logins are left untouched");
        File.Move(link, link + ".orig");
        var initial = CodexLiteLogin.Bind(owner, follower);
        File.WriteAllText(file, "change");
        check(File.ReadAllText(link) == "change" && CodexLiteLogin.Bind(owner, follower) == initial,
            "shared login follows the same NTFS file without making a credential copy");
        var previous = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file + ".next", "rotate");
        File.SetLastWriteTimeUtc(file + ".next", previous);
        File.Move(file + ".next", file, true);
        var rotated = CodexLiteLogin.Bind(owner, follower);
        check(initial != rotated && File.ReadAllText(link) == "rotate" && File.ReadAllText(link + ".orig") == "independent",
            "atomic desktop login replacement rebinds Lite even with identical length and timestamps");
        File.Move(file, file + ".out");
        check(Rejected(() => CodexLiteLogin.Bind(owner, follower)), "desktop logout blocks stale shared-login submissions");
        File.Move(file + ".out", file);
        File.WriteAllText(link + ".local", "other");
        File.Move(link + ".local", link, true);
        check(Rejected(() => CodexLiteLogin.Bind(owner, follower)) && File.ReadAllText(link) == "other" &&
            File.ReadAllText(file) == "rotate", "a conflicting local replacement cannot overwrite either login");
    }
}
