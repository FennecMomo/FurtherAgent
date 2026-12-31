using System.Text;
using System.Text.Json.Nodes;
using FurtherAgent.Core;

internal static class CodexBackgroundChecks
{
    private const string ThreadId = "018924dc-4bac-754f-ad02-33ff2d87f128";
    private const string TurnId = "fixture-turn";

    internal static async Task Run(string root, Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        var oversized = "{\"id\":23,\"result\":{\"blob\":\"" + new string('x', 100_000) + "\"}}\n";
        using var lines = new MemoryStream(Encoding.UTF8.GetBytes(oversized + "{\"id\":24,\"result\":{}}\r\n"));
        long rejected = 0, delivered = 0;
        await CodexLiveConnection.ReadFramesAsync(lines, x => delivered = x["id"]!.GetValue<long>(), n => rejected = n, ct, 512);
        check(rejected == 23 && delivered == 24, "an oversized stdio reply is drained without losing the next reply");
        if (!OperatingSystem.IsWindows()) return;

        string home = Directory.CreateDirectory(Path.Combine(root, "stdio")).FullName;
        var executable = Path.Combine(AppContext.BaseDirectory, "FurtherAgent.SmokeTests.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("Smoke test apphost required.");
        var original = Environment.GetEnvironmentVariable("FURTHERAGENT_CODEX_EXECUTABLE");
        var originalHome = Environment.GetEnvironmentVariable("FURTHERAGENT_TEST_CODEX_HOME");
        Environment.SetEnvironmentVariable("FURTHERAGENT_CODEX_EXECUTABLE", executable);
        Environment.SetEnvironmentVariable("FURTHERAGENT_TEST_CODEX_HOME", home);
        try
        {
            var locks = Directory.CreateDirectory(Path.Combine(home, "thread-writer-locks"));
            using var owner = new FileStream(Path.Combine(locks.FullName, ThreadId + ".lock"), FileMode.Create,
                FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            owner.Lock(0, 1);
            await using var session = await CodexBackgroundSession.OpenAsync(home, ThreadId, ct);
            session.SetObserved(true);
            Task Send() => session.MutateAsync(s => s.SendAsync("isolated", ct), ct);
            async Task Wait(Func<bool> done)
            {
                while (!done()) await Task.Delay(50, ct);
            }
            bool Saw(string name) => File.Exists(Path.Combine(home, name));
            async Task<bool> Refused()
            {
                try { await Send(); return false; }
                catch (IOException ex) when (ex.Message == CodexBackgroundSession.Busy) { return true; }
            }
            check(session.View is { CanSend: false, CanConfigure: false, CanStop: false } &&
                await Refused() && !Saw("resume"), "an existing desktop writer is visible without resuming, mutating or starting a turn");
            owner.Unlock(0, 1);
            await Wait(() => session.View.CanSend);
            check(!Saw("resume") && !Saw("start"), "an empty lock file does not block automatic hand-back or start any task");
            var settings = await session.SettingsAsync(ct);
            check(settings.CanChangeModel && !Saw("resume"), "listing models remains read-only");

            var conflict = Path.Combine(home, "conflict");
            File.WriteAllText(conflict, "");
            check(await Refused() && Saw("resume") && !Saw("start") && !Saw("queued"),
                "a lost race at resume never submits or falls back to a queue");
            File.Delete(conflict);
            await Send();
            await Wait(() => session.View is { Status: "active", CanSend: true, CanStop: true });
            session.SetObserved(false);
            await Task.Delay(400, ct);
            check(Saw("start") && !Saw("released") && session.View.TurnId == TurnId,
                "an active writer survives its last controller leaving");
            session.SetObserved(true);
            await Send();
            check(Saw("steer") && !Saw("queued") && !Saw("duplicate"), "reattachment steers the exact active turn without replay");
            await session.MutateAsync(s => s.InterruptAsync(ct), ct, requireLive: true);
            await Wait(() => Saw("released") && !session.Writing);
            check(Saw("stop") && !Saw("queued"), "an interrupted turn relinquishes its writer while the controller stays attached");

            home = Directory.CreateDirectory(Path.Combine(root, "lite-stdio")).FullName;
            Environment.SetEnvironmentVariable("FURTHERAGENT_TEST_CODEX_HOME", home);
            File.WriteAllText(Path.Combine(home, "lite-sessions.json"), Json.Node(new[]
            {
                new { request = "fixture", session = new SessionInfo(ThreadId, "fixture", "", home) }
            }).ToJsonString());
            await using var lite = CodexDesktopAdapter.Lite(home);
            var initial = await lite.AttachAsync(ThreadId, ct);
            var latest = HistoryPaging.Latest(initial);
            var window = latest.History!;
            var prior = HistoryPaging.Page(initial, window.Start, window.Revision);
            check(latest.Messages.Count == 8 && prior.Messages.Count == 8 && prior.End == window.Start &&
                latest.Messages.Last().Text == "16" && prior.Messages.First().Text == "1" &&
                !Saw("resume") && lite.ReadyForLiteReset, "Lite pages backwards from the newest 16 summaries without resume");
            await lite.SendAsync("isolated", ct);
            var active = await lite.AttachAsync(ThreadId, ct);
            check(Saw("lean") && Saw("tail") && Saw("start") && active.TurnId == TurnId && !lite.ReadyForLiteReset,
                "Lite resumes without inline history, reads a deferred tail and sends once");
            await lite.SendAsync("steer", ct);
            await lite.InterruptAsync(ct);
            await Wait(() => Saw("released"));
            check(Saw("steer") && Saw("stop") && !Saw("duplicate") && !Saw("queued"),
                "Lite reconnects to the same turn, steers and releases without replay");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FURTHERAGENT_CODEX_EXECUTABLE", original);
            Environment.SetEnvironmentVariable("FURTHERAGENT_TEST_CODEX_HOME", originalHome);
        }
    }

    // This isolated stdio fixture never invokes an installed CLI or a model.
    internal static async Task RunChildAsync(string home)
    {
        if (home != Environment.GetEnvironmentVariable("CODEX_HOME") || !CodexWorkspaces.SamePath(home, Environment.CurrentDirectory))
            throw new InvalidOperationException("Unexpected fixture profile.");
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        var thread = new { id = ThreadId, status = new { type = "idle" }, name = "fixture", model = "test", modelProvider = "test" };
        var page = new { data = Array.Empty<object>() };
        bool lite = File.Exists(Path.Combine(home, "lite-sessions.json")), resumed = false;
        void Signal(string name) => File.WriteAllText(Path.Combine(home, name), "");
        void Write(object message) => Console.WriteLine(Json.Node(message).ToJsonString());
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var request = JsonNode.Parse(line)!;
            if (request["id"] is not JsonValue id) continue;
            var input = request["params"]!;
            if (input["threadId"] is { } target && target.ToString() != ThreadId) throw new InvalidOperationException();
            object result = new { };
            switch (request["method"]!.ToString())
            {
                case "initialize": break;
                case "thread/read": result = new { thread }; break;
                case "thread/turns/list" when lite:
                    if (input["limit"]?.GetValue<int>() != 16 || input["sortDirection"]?.ToString() != "desc" ||
                        input["deferImages"]?.GetValue<bool>() != true) throw new InvalidOperationException();
                    if (resumed) Signal("tail");
                    result = new { data = Enumerable.Range(1, 16).Reverse().Select(n => new
                    {
                        id = $"turn-{n}", status = "completed",
                        items = new[] { new { type = "agentMessage", text = n.ToString() } }
                    }) };
                    break;
                case "thread/turns/list" or "thread/queue/list": result = page; break;
                case "model/list": result = new { data = new[] { new { id = "test" } } }; break;
                case "account/rateLimits/read": break;
                case "thread/resume":
                    Signal("resume");
                    if (lite)
                    {
                        resumed = true;
                        if (input["excludeTurns"]?.GetValue<bool>() == true && input["initialTurnsPage"] is null) Signal("lean");
                        result = new { thread };
                        break;
                    }
                    if (File.Exists(Path.Combine(home, "conflict")))
                    {
                        Write(new { id, error = new { code = -32600, message = "Thread already has an active writer" } });
                        continue;
                    }
                    result = new { thread, initialTurnsPage = page };
                    break;
                case "turn/start":
                    if (File.Exists(Path.Combine(home, "start"))) Signal("duplicate");
                    Signal("start");
                    result = new { turn = new { id = TurnId, status = "inProgress", items = Array.Empty<object>() } };
                    break;
                case "turn/steer" when input["expectedTurnId"]?.ToString() == TurnId:
                    Signal("steer");
                    result = new { turnId = TurnId };
                    break;
                case "turn/interrupt" when input["turnId"]?.ToString() == TurnId:
                    Signal("stop");
                    Write(new { method = "turn/completed", @params = new { threadId = ThreadId, turn = new { id = TurnId, status = "interrupted" } } });
                    break;
                case "thread/unsubscribe": Signal("released"); break;
                case "thread/queue/add": Signal("queued"); break;
                default: throw new InvalidOperationException("unexpected request");
            }
            Write(new { id, result });
        }
    }
}
