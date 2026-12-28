using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using FurtherAgent.Core;
using FurtherAgent.Mobile;

internal static class LiteWorkspaceChecks
{
    private const string A = @"E:\Projects\星河", B = @"E:\Projects\图纸校对";

    internal sealed class Catalog
    {
        internal readonly ConcurrentDictionary<string, SessionInfo> Current = new(StringComparer.OrdinalIgnoreCase);
        internal readonly ConcurrentDictionary<string, Adapter> Observers = new();
        internal readonly ConcurrentQueue<(string Session, string Text)> Sent = new();
        internal int Attaches, Creates, Interrupts;
        internal Catalog() => Current[A] = new("alpha", "星河", "2026-12-28", A);
        internal IAgentAdapter NewAdapter() => new Adapter(this);
    }

    internal sealed class Adapter(Catalog catalog) : IAgentAdapter
    {
        private SessionView view = null!;
        public AgentInfo Info => new("codex", "Codex Lite", true, "隔离验证", CanCreate: true, CanWorkspaces: true, DedicatedChat: true);
        public event Action<SessionView>? Changed;
        public event Action<string>? Faulted { add { } remove { } }
        public Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionInfo>>(catalog.Current.Values.ToList());
        public Task<IReadOnlyList<WorkspaceInfo>> WorkspacesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorkspaceInfo>>([new("a", "星河", A), new("b", "图纸校对", B),
                new("c", "长目录", @"D:\研发\智能机器人联合装调训练平台与生产线集成验证工作区"), new("d", "星河", @"D:\Archive\星河")]);
        public Task<SessionInfo> CreateAsync(string id, string title, string cwd, CancellationToken ct)
        {
            Interlocked.Increment(ref catalog.Creates);
            if (cwd == "missing") throw new IOException("工作区不存在");
            var info = new SessionInfo(id, Path.GetFileName(cwd), DateTimeOffset.UtcNow.ToString("O"), cwd);
            if (title == "lite:reset") catalog.Current[cwd] = info;
            return Task.FromResult(catalog.Current.GetOrAdd(cwd, info));
        }
        public Task<SessionView> AttachAsync(string id, CancellationToken ct)
        {
            Interlocked.Increment(ref catalog.Attaches);
            var info = catalog.Current.Values.Single(s => s.Id == id);
            view ??= new(id, info.Title, info.Cwd, "idle", null, [new("assistant", $"## {info.Title}\n\n{info.Cwd}")], [],
                Model: "test-model", CanSteer: true);
            return Task.FromResult(view);
        }
        public void SetObserved(bool observed)
        {
            if (view is null) return;
            if (observed) catalog.Observers[view.Id] = this;
            else catalog.Observers.TryRemove(view.Id, out _);
        }
        public void Update(string text)
        {
            view = view with { Messages = [.. view.Messages, new("assistant", text)] };
            Changed?.Invoke(view);
        }
        public Task SendAsync(string text, CancellationToken ct)
        {
            catalog.Sent.Enqueue((view.Id, text));
            view = view with { Messages = [.. view.Messages, new("user", text)] };
            Update($"已收到 {text}");
            return Task.CompletedTask;
        }
        public Task InterruptAsync(CancellationToken ct) { Interlocked.Increment(ref catalog.Interrupts); return Task.CompletedTask; }
        public Task RespondAsync(string id, string decision, JsonNode? response, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task Until(Func<bool> condition, string name, int seconds = 8)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!condition())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException(name);
            await Task.Delay(30);
        }
    }

    public static async Task RunAsync(RegistryClient registry, int port, Action<bool, string> check)
    {
        var catalog = new Catalog();
        await using var host = new DeviceHost(registry, catalog.NewAdapter, enableLan: false);
        int controls = 0;
        host.Status += message => { if (message == "远程端已通过服务端中继连接。") Interlocked.Increment(ref controls); };
        await host.StartAsync("Lite workspace fixture");
        await using var gateway = new SharedConnectionChecks.DisconnectGateway(port);
        await using var device = new MobileSession(a => a()) { RequireDedicatedChat = true };
        await device.ConnectAsync(gateway.Url, host.Lease!.Code);
        var tabs = device.Lite!;
        await tabs.RestoreAsync(null, A);
        var a = tabs.Active!;
        check(a.View?.Cwd == A && catalog.Creates == 0, "migrate the single workspace without a create request");
        await tabs.OpenAsync(B);
        var b = tabs.Active!;
        string bId = b.View!.Id;
        check(tabs.Items.SequenceEqual([a, b]) && b.View.Cwd == B && catalog.Observers.Count == 2 && controls == 1,
            "two live Lite subscriptions share one physical connection");
        var peerA = a.ImagePeer("alpha");
        var peerB = b.ImagePeer(bId);
        catalog.Observers["alpha"].Update("in background");
        await Until(() => a.View!.Messages.Last().Text == "in background", "inactive channel snapshot");
        var viewA = a.View;
        var viewB = b.View;
        for (int i = 0; i < 10; i++) { tabs.Activate(a); tabs.Activate(b); }
        await tabs.OpenAsync("e:/projects/星河/");
        await tabs.SelectByIdAsync(bId);
        await device.ResumeAsync();
        check(tabs.Active == b && ReferenceEquals(a.View, viewA) && ReferenceEquals(b.View, viewB) &&
            peerA is not null && peerB is not null && peerA != peerB && catalog.Attaches == 2 && catalog.Creates == 1,
            "switch, duplicate path, notification and resume reuse both live views without attach or history reload");
        await b.SendAsync("only beta", []);
        await Until(() => b.View!.Messages.Last().Text.Contains("only beta"), "send acknowledgement");
        check(catalog.Sent.Single() == (bId, "only beta") && a.View!.Messages.Last().Text == "in background",
            "messages and in-flight updates stay on their own channel");
        try { await tabs.OpenAsync("missing"); throw new Exception("invalid workspace accepted"); }
        catch (IOException) { }
        check(tabs.Active == b && tabs.Items.Count == 2 && catalog.Observers.Count == 2, "failed add preserves the selection and subscriptions");

        gateway.CloseConnections();
        await Until(() => !a.Connected && !b.Connected, "both channels offline");
        tabs.Activate(a);
        check(a.View!.Messages.Last().Text == "in background", "offline switching still exposes the live in-memory transcript");
        await Until(() => a.Connected && b.Connected && a.ImagePeer("alpha") != peerA && b.ImagePeer(bId) != peerB &&
            !a.Busy && !b.Busy && !device.Busy, "reconnect both channels", 35);
        catalog.Observers[bId].Update("after recovery");
        await Until(() => b.View!.Messages.Last().Text == "after recovery", "inactive channel after reconnect");
        check(catalog.Sent.Count == 1 && catalog.Attaches == 4 && controls == 2 && tabs.Active == a,
            "physical loss restores both channels once without replaying a send or changing the selection");

        await tabs.OpenAsync(A, reset: true);
        string newId = a.View!.Id;
        check(newId != "alpha" && tabs.Active == a && tabs.Items.Count == 2 && b.View!.Id == bId,
            "reset replaces just the current workspace conversation");
        var saved = tabs.State;
        await device.DisconnectAsync();
        await Until(() => catalog.Observers.IsEmpty, "device close releases all observers");
        check(!a.HasConnection && !b.HasConnection && tabs.Items.Count == 0, "closing the device disposes every workspace");
        await device.ConnectAsync(gateway.Url, host.Lease.Code);
        tabs = device.Lite!;
        await tabs.RestoreAsync(saved with { Paths = [.. saved.Paths, A, "missing"] }, "");
        a = tabs.Items[0]; b = tabs.Items[1];
        check(tabs.Active == a && a.View!.Id == newId && b.View!.Id == bId && catalog.Creates == 3,
            "relaunch restores saved order and selection, ignores stale and duplicate paths, and creates nothing");
        await tabs.RemoveAsync(b);
        await Until(() => !catalog.Observers.ContainsKey(bId), "inactive row unsubscribed");
        check(a.Connected && !b.HasConnection && tabs.Active == a && catalog.Observers.ContainsKey(newId)
            && !tabs.Contains(bId) && tabs.Contains(newId),
            "closing an inactive workspace affects only its observer");
        await tabs.OpenAsync(B);
        await tabs.RemoveAsync(tabs.Active!);
        check(tabs.Active == a && a.Connected && catalog.Interrupts == 0 && catalog.Current.Count == 2,
            "closing the active row selects a neighbor without deleting or interrupting remote chats");
        await tabs.RemoveAsync(a);
        await tabs.RestoreAsync(tabs.State, A);
        check(tabs.Items.Count == 0 && tabs.Active is null && device.Connected, "intentional empty list survives restore and stays paired");
        await tabs.OpenAsync(B);
        check(tabs.Active?.View?.Id == bId, "a removed workspace can be added again with its original conversation");
        b = tabs.Active!;
        catalog.Current[B] = catalog.Current[B] with { Id = "replacement" };
        gateway.CloseConnections();
        await Until(() => b.Connected && !b.Busy && b.View!.Status == "readOnly", "stale chat after reconnect", 35);
        check(b.View!.Id == bId && !b.View.CanSend && catalog.Sent.Count == 1,
            "a chat replaced elsewhere stays non-writable until the user explicitly opens its workspace");
        await tabs.OpenAsync(B);
        check(b.View.Id == "replacement" && tabs.Active == b && tabs.Items.Count == 1, "reopening a replaced chat reuses its single row");
        for (int i = 1; i < RemoteSessionConnection.MaxSharedChannels; i++) await tabs.OpenAsync($@"E:\Test\{i}");
        int before = catalog.Creates;
        try { await tabs.OpenAsync(@"E:\Test\overflow"); throw new Exception("channel limit not enforced"); }
        catch (IOException) { }
        tabs.Activate(b);
        check(tabs.Items.Count == RemoteSessionConnection.MaxSharedChannels && tabs.Items.All(item => item.Connected)
            && tabs.Active == b && catalog.Creates == before, "at capacity no connected chat is evicted and no extra chat is created");
    }
}
