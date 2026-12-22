using System.Text.Json.Nodes;
using FurtherAgent.Core;
using FurtherAgent.Mobile;

internal static class MobileChecks
{
    public static async Task RunAsync(RegistryClient registry, string url, Action<bool, string> check)
    {
        var adapter = new Adapter();
        string filesRoot = Path.Combine(Path.GetTempPath(), "fa-mobile-files-" + Guid.NewGuid().ToString("N"));
        await using var host = new DeviceHost(registry, () => adapter, filesRoot);
        await host.StartAsync("Android controller test");
        await using var mobile = new MobileSession(a => a());
        await mobile.ConnectAsync(url, host.Lease!.Code);
        check(mobile.Connected && mobile.Sessions.Count == 2, "mobile pairs and lists sessions through real relay");
        await mobile.SelectAsync("one");
        check(mobile.View?.Id == "one" && mobile.HasConfirmedSelection, "mobile opens remote session");
        var lite = new AgentInfo("codex", "Lite", true, "", DedicatedChat: true);
        var problem = mobile.View! with { Status = "error", StatusDetail = "401 Unauthorized Bearer private" };
        var notice = SessionNotice.For(problem, lite);
        check(notice?.Summary.Contains("登录") == true && notice.Detail.Contains("授权码") && !notice.Detail.Contains("private"),
            "legacy Lite authentication failure explains how to recover without echoing credentials");
        var renewal = SessionNotice.Failure("Your access token could not be refreshed because your refresh token was already used.", lite);
        check(renewal.Summary.Contains("已被使用") && renewal.Detail.Contains("重新登录") && renewal.Detail.Contains("配对仍然有效"),
            "the failed renewal reason appears in the notification preview and the action in the expanded notice");
        check(SessionNotice.Failure("", lite).Summary.Contains("没有返回原因") &&
            SessionNotice.Failure("backend unavailable, url: https://private.example", lite).Summary == "backend unavailable",
            "failure preview distinguishes missing reasons from redacted provider messages");
        check(SessionNotice.For(problem with { Status = "idle" }, lite) is null &&
            SessionNotice.For(problem with { Status = "active", StatusDetail = "正在重试，第 2 次" }, lite)?.Summary.Contains("重试") == true,
            "mobile status notice distinguishes a retry from a recovered task");
        await mobile.GetSettingsAsync();
        check(mobile.Settings?.ReasoningEffort == "high", "composer gets actual remote model and reasoning settings");
        await mobile.ConfigureAsync("other", "fixture", "default", "low");
        check(mobile.Settings is { Model: "other", ReasoningEffort: "low" }, "composer settings refresh after acknowledged configuration");
        check(mobile.View!.Messages.Any(m => m.Operations?.Any(op => op.Role == "工具" && op.Detail is null && op.Text == "执行了一项操作") == true), "v3 negotiation transports grouped operation details through the real relay");
        await mobile.ResumeAsync();
        check(mobile.Connected && mobile.View?.Id == "one" && adapter.Sends == 0,
            "foreground resume retains selected session without submitting a message");
        var pick = Path.Combine(filesRoot, "picked.txt");
        await File.WriteAllTextAsync(pick, "picked in Android");
        adapter.HoldNextAttach = true;
        var resume = mobile.ResumeAsync();
        await adapter.Attaching.Task.WaitAsync(TimeSpan.FromSeconds(8));
        var upload = mobile.UploadAsync(pick, new Progress<FileProgress>());
        check(!upload.IsCompleted, "picker upload waits for the foreground attach");
        using (var stop = new CancellationTokenSource())
        {
            var cancelled = mobile.UploadAsync(pick, new Progress<FileProgress>(), stop.Token);
            stop.Cancel();
            try { await cancelled; } catch (OperationCanceledException) { }
            check(cancelled.IsCanceled, "user can cancel before foreground attach completes");
        }
        adapter.ResumeAttach.TrySetResult();
        await resume;
        check((await upload).Name == "picked.txt" && mobile.View?.Id == "one", "picker upload resumes to its original conversation");
        var running = mobile.View! with { Prompts = [] };
        check(AgentIndicator.From(false, false, running) is { Label: "已断连", Color: "#DC2626" }
            && AgentIndicator.From(false, true, running).Label == "连接中", "connection state overrides stale executing snapshot");
        check(AgentIndicator.From(true, false, running).Label == "执行中"
            && AgentIndicator.From(true, false, running with { Status = "idle" }).Label == "空闲"
            && AgentIndicator.From(true, false, mobile.View).Label == "等待确认"
            && AgentIndicator.From(true, false, running with { Status = "unknown" }).Label == "状态未知",
            "both clients distinguish executing, idle, approval and unknown agent states");
        using (var files = new FileTransferStore(filesRoot))
        {
            string output = Path.Combine(files.List("one").Outbox, "new-output.txt");
            await File.WriteAllTextAsync(output, "created after attach");
            var listed = await mobile.ListOutputFilesAsync();
            check(listed.Any(f => f.Name == "new-output.txt") && mobile.View!.OutputFiles!.Count == 1,
                "mobile refreshes files created after attach without a conversation update");
            File.Delete(output);
            check((await mobile.ListOutputFilesAsync()).Count == 0, "mobile file refresh removes stale outputs");
        }
        try { await mobile.SendAsync("too many", Enumerable.Repeat("file", 21).ToList()); }
        catch (ArgumentException) { }
        check(!mobile.SendUncertain && adapter.Sends == 0, "attachment count errors are local and never lock the next send");
        await mobile.SendAsync("手机中文 🚀", []);
        for (int i = 0; i < 50 && mobile.View?.Messages.Any(m => m.Text.StartsWith("手机中文 🚀", StringComparison.Ordinal)) != true; i++) await Task.Delay(100);
        check(adapter.Sends == 1 && mobile.View?.Messages.Any(m => m.Text.StartsWith("手机中文 🚀", StringComparison.Ordinal)) == true, "mobile receives real relay incremental update after send");
        adapter.Emit("unselected", "must not appear"); await Task.Delay(600);
        check(mobile.View?.Id == "one" && mobile.View.Messages.All(m => m.Text != "must not appear"), "mobile ignores updates from unselected session");
        bool rejected = false;
        try { await mobile.SelectAsync("locked"); } catch { rejected = true; }
        check(rejected && mobile.View?.Id == "one" && mobile.HasConfirmedSelection, "rejected mobile switch preserves previous selection");
        check(mobile.Settings?.Model == "other", "rejected session switch preserves current model settings");
        adapter.FailAfterAccept = true;
        try { await mobile.SendAsync("accepted but lost response", []); } catch { }
        check(mobile.SendUncertain && adapter.Sends == 2, "mobile retains uncertain send state");
        await mobile.ResumeAsync();
        check(mobile.SendUncertain && adapter.Sends == 2, "foreground resume never replays an uncertain submission");
        var transport = (RemoteDevice)typeof(MobileSession).GetField("remote", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(mobile)!;
        int attachedBeforeDisconnect = adapter.Attaches, listedBeforeDisconnect = adapter.Lists;
        await transport.Peer.DisposeAsync();
        await mobile.ResumeAsync();
        for (int i = 0; i < 100 && (!mobile.Connected || adapter.Attaches == attachedBeforeDisconnect); i++) await Task.Delay(100);
        check(mobile.Connected && mobile.View?.Id == "one" && adapter.Attaches > attachedBeforeDisconnect
            && mobile.SendUncertain && adapter.Sends == 2,
            "foreground resume recovers a broken relay connection and original session without replaying uncertain send");
        check(adapter.Lists == listedBeforeDisconnect, "mobile reconnect skips a full catalog read for a known session");
        check(mobile.View!.Messages.Any(m => m.Operations is not null), "reconnected mobile renegotiates grouped operation history");
        await mobile.RefreshAsync();
        try { await mobile.SendAsync("no replay", []); } catch { }
        check(adapter.Sends == 2 && mobile.SendUncertain, "refresh does not replay and uncertain send blocks duplicate submit");
        mobile.AcknowledgeUncertain(); adapter.FailAfterAccept = false;
        await mobile.SendAsync("explicit next action", []);
        check(adapter.Sends == 3, "mobile only resumes submission after explicit acknowledgement");
        await mobile.StopAsync(); check(adapter.Stops == 1, "mobile stops controllable run");
        await mobile.RespondAsync("approve", "decline"); check(adapter.Decisions == 1, "mobile forwards exact approval decision");
        bool invalidPrompt = false;
        try { await mobile.RespondAsync("stale", "accept"); } catch { invalidPrompt = true; }
        check(invalidPrompt && adapter.Decisions == 1, "mobile rejects stale approval ID");
        adapter.FailFirstCreatedAttach = true;
        try { await mobile.CreateAsync(); } catch (IOException) { }
        check(adapter.Creates == 1 && mobile.View?.Id == "one", "open failure after creation preserves previous mobile draft context");
        await mobile.CreateAsync(); check(mobile.View?.Id == "created" && adapter.Creates == 1, "mobile retries attach without creating a second session");
        check(mobile.Settings is null, "new session never inherits prior session reasoning label");
        await mobile.ArchiveAsync(); check(mobile.View is null && adapter.Archives == 1, "mobile archives without deleting history");
        mobile.ShowLatest();
        check(mobile.View is null && !mobile.HasConfirmedSelection, "show latest cannot resurrect an archived session");
        await mobile.DisconnectAsync();
        check(!mobile.Connected && mobile.View is null, "mobile explicit disconnect clears active view");
        await mobile.ResumeAsync();
        check(!mobile.HasConnection && !mobile.Connected, "foreground resume respects explicit disconnect");
        string html = Transcript.Render(Transcript.Preview with { Messages = [new("assistant", "<script>alert(1)</script>\n\n[bad](javascript:alert(1)) [copy](fa-copy://0) [good](https://example.com)\n\n![remote](https://example.com/tracker.png)\n\n<javascript:alert(1)>\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n```cs\nConsole.WriteLine(1);\n```")] });
        check(!html.Contains("<script>") && !html.Contains("href=\"javascript:") && !html.Contains("href=\"fa-copy://0\">copy") && !html.Contains("<img"), "mobile Markdown blocks HTML, executable links, injected copy links and remote images");
        check(html.Contains("<table>") && html.Contains("<pre><code") && html.Contains("href=\"https://example.com\""), "mobile Markdown retains tables, code and safe external links");
        string demo = Transcript.Render(Transcript.Preview);
        string attachment = Transcript.Render(Transcript.Preview with { Messages = [new("assistant", "[package](attachment:app.apk)")] });
        check(attachment.Contains("href=\"attachment:app.apk\""), "mobile attachment links reach native download handler");
        var fileCard = Transcript.Render(Transcript.Preview with { OutputFiles = [new("outbox/资料 #1.txt", "资料 #1.txt", 4096)] });
        check(fileCard.Contains("会话文件") && fileCard.Contains("attachment:" + Uri.EscapeDataString("资料 #1.txt")), "mobile renders downloadable file cards with encoded Unicode filenames");
        check(demo.Contains("离线界面预览") && demo.Contains("class='operations'"), "mobile preview retains conversation and groups tool records");
        Directory.Delete(filesRoot, true);
    }
    private sealed class Adapter : IAgentAdapter
    {
        private string selected = "one";
        private string last = "initial";
        public int Sends, Stops, Decisions, Archives, Attaches, Creates, Lists;
        public bool FailAfterAccept, FailFirstCreatedAttach;
        public bool HoldNextAttach;
        public TaskCompletionSource Attaching = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeAttach = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentInfo Info => new("mobile-test", "Mobile test", true, "isolated fixture", true, true, CanArchive: true);
        public event Action<SessionView>? Changed;
        public event Action<string>? Faulted { add { } remove { } }
        public Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken ct)
        {
            Lists++;
            return Task.FromResult<IReadOnlyList<SessionInfo>>([new("one", "One", ""), new("locked", "Locked", "")]);
        }
        private SessionView View(string id, string text) => new(id, id, "", "active", "run", [new("工具", "fixture tool", "fixture detail"), new("assistant", text)], [new("approve", "hermes/approval", "Test", "", null)], CanStop: true);
        public void Emit(string id, string text) => Changed?.Invoke(View(id, text));
        public async Task<SessionView> AttachAsync(string id, CancellationToken ct)
        {
            if (HoldNextAttach)
            {
                HoldNextAttach = false;
                Attaching.TrySetResult();
                await ResumeAttach.Task.WaitAsync(ct);
            }
            if (id == "created" && FailFirstCreatedAttach) { FailFirstCreatedAttach = false; throw new IOException("not yet ready"); }
            if (id == "locked") throw new IOException("running elsewhere");
            Attaches++; selected = id; return View(id, last);
        }
        public Task SendAsync(string text, CancellationToken ct)
        { Sends++; last = text; Emit(selected, text); if (FailAfterAccept) throw new IOException("simulated lost acknowledgement"); return Task.CompletedTask; }
        public Task<SessionInfo> CreateAsync(string id, string title, CancellationToken ct)
        { Creates++; return Task.FromResult(new SessionInfo("created", title, "")); }
        public Task InterruptAsync(CancellationToken ct) { Stops++; return Task.CompletedTask; }
        public Task RespondAsync(string requestId, string decision, JsonNode? response, CancellationToken ct) { Decisions++; return Task.CompletedTask; }
        public Task ArchiveAsync(string id, bool archived, CancellationToken ct) { Archives++; return Task.CompletedTask; }
        public Task<AgentSettings> SettingsAsync(CancellationToken ct) => Task.FromResult(new AgentSettings("fixture", "fixture", "default", [], true, false, "", "high", true));
        public Task ConfigureAsync(string model, string provider, string mode, string? reasoningEffort, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
