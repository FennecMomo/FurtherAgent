using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// Host-owned adapters survive controller disconnects. Each session has one run owner,
// while each controller has an independent selection and RPC response channel.
internal sealed class SharedAgentHub(Func<IAgentAdapter> factory) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> sessions = [];
    private readonly Lazy<IAgentAdapter> catalog = new(factory);
    private readonly SemaphoreSlim catalogGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private bool disposed;
    private event Action<SessionCompletion>? Completed;
    private event Action<SessionFailure>? Failed;
    internal string? CodexGeneratedImagesRoot => (catalog.Value as CodexDesktopAdapter)?.GeneratedImagesRoot;
    public async Task<IAgentAdapter> ConnectAsync(CancellationToken ct)
    {
        await Catalog(async a => { await Probe(a, ct); return true; }, ct);
        return new Controller(this);
    }
    private static async Task Probe(IAgentAdapter adapter, CancellationToken ct)
    {
        if (adapter is DshAdapter dsh) await dsh.ProbeAsync(ct);
        else if (adapter is HermesAdapter hermes) await hermes.ProbeAsync(ct);
    }
    private Entry Get(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("会话 ID 不能为空。");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (sessions.TryGetValue(id, out var entry)) return entry;
            // Never evict a running/uncertain adapter merely because a viewer leaves.
            if (sessions.Count >= 128) throw new IOException("接入端已保留 128 个会话，请在任务结束后重启接入端释放资源。");
            entry = new Entry(factory, id);
            entry.Completed += completion => Completed?.Invoke(completion);
            entry.Failed += failure => Failed?.Invoke(failure);
            sessions.Add(id, entry); return entry;
        }
    }
    private Task<Entry> GetForAttachAsync(string id, CancellationToken ct)
    {
        if (!catalog.Value.Info.DedicatedChat) return Task.FromResult(Get(id));
        // Serialize membership with reset. An outdated link must not allocate
        // a new adapter or consume one of the limited session slots.
        return Catalog(async a =>
        {
            if (!(await a.ListAsync(ct)).Any(s => s.Id == id))
                throw new IOException("此对话已重置，请重新选择工作区。");
            return Get(id);
        }, ct);
    }

    private async Task<SessionInfo> ResetLiteAsync(CodexDesktopAdapter adapter, CodexLiteCatalog lite,
        Entry? selected, string request, string cwd, CancellationToken ct)
    {
        cwd = CodexWorkspaces.DirectoryPath(cwd);
        if (lite.FindRequest(request, cwd) is { } replay) return replay;
        var current = lite.Sessions().FirstOrDefault(s => CodexWorkspaces.SamePath(s.Cwd, cwd));
        if (current is null || selected is null || selected.View?.Id != current.Id)
            throw new IOException("工作区已切换，请重新打开当前对话后再新建。");
        await selected.Operations.WaitAsync(ct);
        try
        {
            if (selected.Retired || selected.Adapter is not CodexDesktopAdapter { ReadyForLiteReset: true })
                throw new IOException("请等待当前任务结束，并处理待确认操作后再新建对话。");
            var next = await adapter.CreateAsync(request, "lite:reset", cwd, ct);
            if (current.Id != next.Id)
            {
                lock (gate) sessions.Remove(current.Id);
                await selected.RetireAsync();
            }
            return next;
        }
        finally { selected.Operations.Release(); }
    }
    private async Task<T> Catalog<T>(Func<IAgentAdapter, Task<T>> action, CancellationToken ct)
    {
        await catalogGate.WaitAsync(ct);
        try { return await action(catalog.Value); } finally { catalogGate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        lock (gate) { if (disposed) return; disposed = true; entries = sessions.Values.ToArray(); }
        lifetime.Cancel();
        foreach (var entry in entries) await entry.SharedWatch;
        foreach (var entry in entries) await entry.Adapter.DisposeAsync();
        if (catalog.IsValueCreated) await catalog.Value.DisposeAsync();
        lifetime.Dispose();
    }
    private sealed class Entry
    {
        public IAgentAdapter Adapter { get; private set; } = null!;
        public SemaphoreSlim Operations { get; } = new(1, 1);
        public SessionView? View { get; private set; }
        public bool Initialized;
        public bool Retired { get; private set; }
        public event Action<SessionView>? Changed;
        public event Action<string>? Faulted;
        public event Action<SessionCompletion>? Completed;
        public event Action<SessionFailure>? Failed;
        public SessionCompletionTracker CompletionTracker { get; } = new();
        private readonly object stateGate = new();
        private readonly HashSet<string> answered = [];
        private long viewRevision;
        public long ViewRevision => Interlocked.Read(ref viewRevision);
        private readonly Func<IAgentAdapter> factory;
        private readonly string id;
        private volatile bool failed;
        private int observers;
        public Task SharedWatch { get; private set; } = Task.CompletedTask;
        public void WatchSharedOwner(CancellationToken ct)
        {
            if (Adapter is CodexDesktopAdapter { HasSharedSubscription: true } codex && SharedWatch.IsCompleted)
                SharedWatch = WatchAsync(codex, ct);
        }
        private async Task WatchAsync(CodexDesktopAdapter codex, CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    await Operations.WaitAsync(ct);
                    try
                    {
                        if (Retired || !ReferenceEquals(Adapter, codex) || !codex.HasSharedSubscription) return;
                        await codex.CheckSharedOwnerAsync(ct);
                        if (!codex.HasSharedSubscription) return;
                    }
                    finally { Operations.Release(); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ConnectionDiagnostics.Record("codex", "shared-owner-changed", error: ex);
                if (!ct.IsCancellationRequested && ReferenceEquals(Adapter, codex))
                {
                    failed = true;
                    Faulted?.Invoke("Codex 桌面入口已变化，请重新打开会话。");
                }
            }
        }
        public void Observe(bool add)
        {
            lock (stateGate) { observers += add ? 1 : -1; if (!Retired) Adapter.SetObserved(observers > 0); }
        }
        public void CheckCurrent()
        {
            if (Retired) throw new IOException("此对话已被替换，请重新选择工作区。");
        }
        public void CheckReady(bool afterAttach = false)
        {
            CheckCurrent();
            if (afterAttach && Adapter is not CodexDesktopAdapter) failed = false;
            if (failed) throw new IOException("当前会话的接入已中断，请重新打开该会话。设备仍可用。");
        }
        public async Task RetireAsync()
        {
            lock (stateGate)
            {
                Retired = true;
                if (View is { } old)
                {
                    View = old with { Status = "readOnly", StatusDetail = "此对话已被替换，请重新选择工作区。",
                        CanSend = false, CanConfigure = false, CanStop = false, Prompts = [] };
                    Changed?.Invoke(View);
                }
            }
            await Adapter.DisposeAsync();
        }
        public Entry(Func<IAgentAdapter> factory, string id)
        {
            this.factory = factory; this.id = id; Open();
        }
        private void Open()
        {
            var adapter = Adapter = factory(); failed = false;
            adapter.SetObserved(observers > 0);
            adapter.Changed += view =>
            {
                lock (stateGate)
                {
                    if (!ReferenceEquals(Adapter, adapter) || view.Id != id || Retired) return;
                    // A late history callback cannot revive a closed Codex reader.
                    // Other adapters (notably DSH) can restore their own subscription.
                    if (failed && adapter is CodexDesktopAdapter) return;
                    failed = false;
                    Publish(view);
                }
            };
            adapter.Faulted += reason =>
            {
                lock (stateGate)
                {
                    if (!ReferenceEquals(Adapter, adapter) || Retired || failed) return;
                    failed = true;
                    if (View is { } current)
                        Publish(current with { Status = "readOnly", TurnId = null, Prompts = [],
                            CanSend = false, CanStop = false, CanConfigure = false,
                            StatusDetail = "会话接入已中断，已保留记录。请重新打开此会话，未重发任何操作。" });
                    Faulted?.Invoke(reason);
                }
            };
            adapter.Failed += failure =>
            {
                if (!Retired && ReferenceEquals(Adapter, adapter) && failure.SessionId == id)
                    Failed?.Invoke(failure);
            };
            if (adapter is CodexDesktopAdapter)
                adapter.Completed += completion =>
                {
                    if (ReferenceEquals(Adapter, adapter) && completion.SessionId == id) Completed?.Invoke(completion);
                };
        }
        public async Task RecoverAsync()
        {
            // A broken desktop pipe cannot be reopened. Hermes run ownership and
            // DSH uncertain request IDs must remain on their existing adapters.
            if (!failed || Adapter is not CodexDesktopAdapter) return;
            await Adapter.DisposeAsync(); Open(); Initialized = false;
        }
        public SessionView Publish(SessionView view, long? expectedRevision = null)
        {
            lock (stateGate)
            {
                if (Retired) return View!;
                if (expectedRevision is long expected && viewRevision != expected && View is { } latest) return latest;
                View = view with { Prompts = view.Prompts.Where(p => !answered.Contains(p.Id)).ToList() };
                Interlocked.Increment(ref viewRevision);
                var completion = Adapter is CodexDesktopAdapter { ReportsCompletion: true } ? null : CompletionTracker.Observe(view);
                if (completion is not null) Completed?.Invoke(completion);
                Changed?.Invoke(View); return View;
            }
        }
        public void ReservePrompt(string id)
        {
            lock (stateGate)
            {
                if (View?.Prompts.Any(p => p.Id == id) != true || !answered.Add(id))
                    throw new IOException("此确认已处理、已失效或正在由另一端提交，请刷新会话。");
                Publish(View);
            }
        }
    }
    private sealed class Controller : IAgentAdapter
    {
        private readonly SharedAgentHub hub;
        public Controller(SharedAgentHub hub) { this.hub = hub; hub.Completed += OnCompleted; hub.Failed += OnFailed; }
        public event Action<SessionCompletion>? Completed;
        public event Action<SessionFailure>? Failed;
        private void OnCompleted(SessionCompletion completion) => Completed?.Invoke(completion);
        private void OnFailed(SessionFailure failure) => Failed?.Invoke(failure);
        private Entry? selected;
        public AgentInfo Info => selected?.Adapter.Info ?? hub.catalog.Value.Info;
        public event Action<SessionView>? Changed;
        public event Action<string>? Faulted;
        private void OnChanged(SessionView view)
        {
            if (ReferenceEquals(selected?.View, view)) Changed?.Invoke(view);
        }
        private void OnFaulted(string reason) => Faulted?.Invoke(reason);
        public Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken ct) => hub.Catalog(a => a.ListAsync(ct), ct);
        public Task<SessionInfo> CreateAsync(string id, string title, CancellationToken ct) => hub.Catalog(a => a.CreateAsync(id, title, ct), ct);
        public Task<SessionInfo> CreateAsync(string id, string title, string cwd, CancellationToken ct) =>
            hub.Catalog(a => title == "lite:reset" && a is CodexDesktopAdapter { LiteCatalog: { } lite } codex
                ? hub.ResetLiteAsync(codex, lite, selected, id, cwd, ct) : a.CreateAsync(id, title, cwd, ct), ct);
        public Task<IReadOnlyList<WorkspaceInfo>> WorkspacesAsync(CancellationToken ct) => hub.Catalog(a => a.WorkspacesAsync(ct), ct);
        public Task<WorkspaceDirectories> BrowseDirectoriesAsync(string path, CancellationToken ct) => hub.Catalog(a => a.BrowseDirectoriesAsync(path, ct), ct);
        public Task<WorkspaceInfo> AddWorkspaceAsync(string id, string path, string folder, CancellationToken ct) => hub.Catalog(a => a.AddWorkspaceAsync(id, path, folder, ct), ct);
        public async Task<SessionView> AttachAsync(string id, CancellationToken ct)
        {
            var next = await hub.GetForAttachAsync(id, ct);
            await next.Operations.WaitAsync(ct);
            try
            {
                next.CheckCurrent();
                await next.RecoverAsync();
                if (!next.Initialized) { await Probe(next.Adapter, ct); next.Initialized = true; }
                long revision = next.ViewRevision;
                var attached = await next.Adapter.AttachAsync(id, ct);
                next.CheckReady(afterAttach: true);
                if (attached.Id != id) throw new IOException("接入端返回了不同的会话，请重新选择。");
                next.WatchSharedOwner(hub.lifetime.Token);
                if (!ReferenceEquals(selected, next))
                {
                    Unsubscribe(); selected = next;
                    next.Changed += OnChanged; next.Faulted += OnFaulted;
                    next.Observe(true);
                }
                return next.Publish(attached, next.Adapter is CodexDesktopAdapter { ReportsCompletion: true } ? revision : null);
            }
            finally { next.Operations.Release(); }
        }
        private async Task<T> Run<T>(Func<Entry, Task<T>> action, CancellationToken ct)
        {
            var entry = selected ?? throw new IOException("请先选择会话。");
            await entry.Operations.WaitAsync(ct);
            try { entry.CheckReady(); return await action(entry); } finally { entry.Operations.Release(); }
        }
        private Task Run(Func<Entry, Task> action, CancellationToken ct) => Run(async e => { await action(e); return true; }, ct);
        public Task<AgentSettings> SettingsAsync(CancellationToken ct) => Run(e => e.Adapter.SettingsAsync(ct), ct);
        public Task SetFileWorkspaceAsync(string outbox, CancellationToken ct) => Run(e => e.Adapter.SetFileWorkspaceAsync(outbox, ct), ct);
        public Task ConfigurePermissionsAsync(string permission, CancellationToken ct) => Run(e => e.Adapter.ConfigurePermissionsAsync(permission, ct), ct);
        public Task ConfigureAsync(string model, string provider, string mode, CancellationToken ct) => Run(e => e.Adapter.ConfigureAsync(model, provider, mode, ct), ct);
        public Task ConfigureAsync(string model, string provider, string mode, string? reasoningEffort, CancellationToken ct) => Run(e => e.Adapter.ConfigureAsync(model, provider, mode, reasoningEffort, ct), ct);
        public Task ArchiveAsync(string id, bool archived, CancellationToken ct) => Run(e => e.Adapter.ArchiveAsync(id, archived, ct), ct);
        public Task SendAsync(string text, CancellationToken ct) => SendAsync(text, "auto", ct);
        public Task SendAsync(string text, string delivery, CancellationToken ct) => Run(e => e.Adapter.SendAsync(text, delivery, ct), ct);
        public Task InterruptAndSendAsync(string turnId, string text, CancellationToken ct) => Run(e =>
        { e.CompletionTracker.SuppressStoppedRun(); return e.Adapter.InterruptAndSendAsync(turnId, text, ct); }, ct);
        public Task InterruptAsync(CancellationToken ct) => Run(e =>
        { e.CompletionTracker.SuppressStoppedRun(); return e.Adapter.InterruptAsync(ct); }, ct);
        public Task RespondAsync(string id, string decision, JsonNode? response, CancellationToken ct) => Run(async e =>
        {
            // Reserve before I/O: an uncertain acknowledgement must not cause double approval.
            e.ReservePrompt(id);
            await e.Adapter.RespondAsync(id, decision, response, ct);
        }, ct);
        private void Unsubscribe()
        {
            if (selected is not null) { selected.Changed -= OnChanged; selected.Faulted -= OnFaulted; selected.Observe(false); selected = null; }
        }
        public ValueTask DisposeAsync() { hub.Completed -= OnCompleted; hub.Failed -= OnFailed; Unsubscribe(); selected = null; return ValueTask.CompletedTask; }
    }
}
