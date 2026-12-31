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
            if (OperatingSystem.IsWindows()) await LoginSnapshots(root, check, ct);
            SessionInfo one;
            await using (var adapter = CodexDesktopAdapter.Lite(home))
            {
                check(adapter.Info.DedicatedChat && (await adapter.ListAsync(ct)).Count == 0, "Lite starts empty");
                one = await adapter.CreateAsync(Request(), "lite:open", first, ct);
                var view = await adapter.AttachAsync(one.Id, ct);
                check(view.Id == one.Id && view.CanSend && CodexWorkspaces.SamePath(view.Cwd, first) &&
                    !CodexBackgroundSession.HasWriter(home, one.Id), "Lite browses the real CLI without taking a writer");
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

    private static async Task LoginSnapshots(string root, Action<bool, string> check, CancellationToken ct)
    {
        string owner = Directory.CreateDirectory(Path.Combine(root, "desktop")).FullName;
        string follower = Directory.CreateDirectory(Path.Combine(root, "lite-login")).FullName;
        string file = Path.Combine(owner, "auth.json"), link = Path.Combine(follower, "auth.json");
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (IOException) { return true; }
        }
        static string Login(string name, string user = "test-user")
        {
            string claims = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
                $$$"""{"sub":"{{{user}}}","email":"{{{name}}}@example.invalid","https://api.openai.com/auth":{"chatgpt_account_id":"{{{name}}}","chatgpt_plan_type":"plus"}}"""))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string jwt = $"e30.{claims}.test";
            return System.Text.Json.JsonSerializer.Serialize(new { auth_mode = "chatgpt", tokens = new
                { access_token = jwt, id_token = jwt, account_id = name, refresh_token = "desktop-only" },
                last_refresh = "2026-12-28T00:00:00Z" });
        }
        string state = Path.Combine(follower, ".desktop-login-id");
        string first = Login("sample"), second = Login("change");
        File.WriteAllText(file, first);
        File.WriteAllText(link, "independent");
        check(CodexLiteLogin.Prepare(follower) is null && Rejected(() => CodexLiteLogin.Bind(owner, follower)) &&
            File.ReadAllText(link) == "independent", "unrelated profiles and independent Lite logins are left untouched");
        File.Move(link, link + ".orig");
        check(Rejected(() => CodexLiteLogin.Bind(owner, owner)) && File.ReadAllText(file) == first,
            "a shared directory can never replace the desktop file");
        string originalId = CodexLiteLogin.Identity(file);
        if (!CreateHardLink(link, file, IntPtr.Zero)) throw new IOException("Cannot create legacy fixture");
        File.WriteAllText(state, originalId);
        var initial = CodexLiteLogin.Bind(owner, follower);
        check(CodexLiteLogin.Identity(link) != originalId && CodexLiteLogin.Identity(file) == originalId &&
            File.ReadAllText(file) == first && !File.ReadAllText(link).Contains("desktop-only") &&
            !File.ReadAllText(state).Contains("sample"), "migration detaches only Lite and excludes desktop refresh credentials");
        check(CodexLiteLogin.Bind(owner, follower) == initial, "unchanged login does not restart the CLI");
        File.WriteAllText(Path.Combine(follower, "config.toml"), "[features]\nplugins = false\n");
        var start = new System.Diagnostics.ProcessStartInfo(CodexAppServer.FindExecutable(), "login status")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true
        };
        start.Environment["CODEX_HOME"] = follower;
        start.Environment.Remove("OPENAI_API_KEY");
        start.Environment.Remove("CODEX_API_KEY");
        using (var cli = System.Diagnostics.Process.Start(start)!)
        {
            var stderr = cli.StandardError.ReadToEndAsync(ct);
            var stdout = cli.StandardOutput.ReadToEndAsync(ct);
            await cli.WaitForExitAsync(ct);
            check(cli.ExitCode == 0 && (await stderr + await stdout).Contains("ChatGPT", StringComparison.OrdinalIgnoreCase),
                "real CLI recognizes a synthetic ChatGPT login without a refresh token");
        }
        File.WriteAllText(file, first.Replace(".test", ".renewed"));
        var renewed = CodexLiteLogin.Bind(owner, follower);
        check(renewed != initial && initial.SameAccount(renewed) && File.ReadAllText(link).Contains(".renewed"),
            "renewed tokens update the snapshot without changing the active Lite identity");
        File.WriteAllText(file, Login("sample", "another-user"));
        check(!initial.SameAccount(CodexLiteLogin.Bind(owner, follower)),
            "different users in one workspace cannot share an active turn");
        File.WriteAllText(file, second);
        check(File.ReadAllText(link).Contains("sample") && !initial.SameAccount(CodexLiteLogin.Bind(owner, follower)) &&
            File.ReadAllText(link).Contains("change"), "in-place changes sync only at a Lite boundary");
        var previous = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file + ".next", first);
        File.SetLastWriteTimeUtc(file + ".next", previous);
        File.Move(file + ".next", file, true);
        var rotated = CodexLiteLogin.Bind(owner, follower);
        check(initial != rotated && File.ReadAllText(link).Contains("sample") && File.ReadAllText(link + ".orig") == "independent",
            "atomic desktop login replacement updates Lite even with identical length and timestamps");
        File.Delete(link);
        if (!CreateHardLink(link, file, IntPtr.Zero)) throw new IOException("Cannot create legacy fixture");
        File.WriteAllText(state, CodexLiteLogin.Identity(link));
        File.WriteAllText(file + ".next", second);
        File.Move(file + ".next", file, true);
        CodexLiteLogin.Bind(owner, follower);
        check(File.ReadAllText(link).Contains("change") && CodexLiteLogin.Identity(link) != CodexLiteLogin.Identity(file),
            "legacy detached login migrates without relinking the new desktop account");
        File.Move(file, file + ".out");
        check(Rejected(() => CodexLiteLogin.Bind(owner, follower)) && !File.Exists(link), "logout clears managed snapshot");
        File.Move(file + ".out", file);
        CodexLiteLogin.Bind(owner, follower);
        var before = File.ReadAllText(link);
        File.WriteAllText(file, "{");
        check(Rejected(() => CodexLiteLogin.Bind(owner, follower)) && File.ReadAllText(link) == before,
            "a partial desktop write blocks use without publishing broken credentials");
        File.WriteAllText(file, """{"OPENAI_API_KEY":"fixture-key","extra":"unrelated"}""");
        CodexLiteLogin.Bind(owner, follower);
        check(File.ReadAllText(link).Contains("fixture-key") && !File.ReadAllText(link).Contains("unrelated"),
            "API key profiles share only the required login fields");
        var oldKey = CodexLiteLogin.Bind(owner, follower);
        File.WriteAllText(file, """{"OPENAI_API_KEY":"replacement-key"}""");
        check(!oldKey.SameAccount(CodexLiteLogin.Bind(owner, follower)), "API key changes cannot bypass account checks");
        File.WriteAllText(file, second);
        using (var held = File.Open(link, FileMode.Open, FileAccess.Read, FileShare.Read))
            check(Rejected(() => CodexLiteLogin.Bind(owner, follower)) && File.ReadAllText(file) == second,
                "a locked Lite file cannot block or alter desktop login");
        CodexLiteLogin.Bind(owner, follower);
        check(File.ReadAllText(link) == before && !Directory.EnumerateFiles(follower, "*.tmp").Any(),
            "a failed atomic update retries cleanly without leaving temporary credentials");
        File.WriteAllText(link, "local");
        check(Rejected(() => CodexLiteLogin.Bind(owner, follower)) && File.ReadAllText(link) == "local" &&
            File.ReadAllText(file) == second, "local in-place edits cannot overwrite either login");
        File.WriteAllText(link + ".local", "other");
        File.Move(link + ".local", link, true);
        check(Rejected(() => CodexLiteLogin.Bind(owner, follower)) && File.ReadAllText(link) == "other" &&
            File.ReadAllText(file) == second, "a conflicting local replacement cannot overwrite either login");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool CreateHardLink(string path, string existing, IntPtr security);
}
