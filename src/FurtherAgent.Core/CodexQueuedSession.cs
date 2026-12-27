using System.Text.Json;
using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// Passive view of persisted activity, including items other clients queued.
// Nothing in this reader resumes a thread or submits a message.
internal sealed class CodexQueuedSession : IAsyncDisposable
{
    private readonly string id;
    private readonly Func<CancellationToken, Task<ICodexMetadata>> open;
    private readonly Action<SessionView> changed;
    private readonly Action<SessionCompletion>? completed;
    private readonly object gate = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly Task watcher;
    private volatile bool observed;
    private volatile SessionView view;
    private volatile CodexQueuedHistory history;
    private readonly Func<Initial, SessionView>? project;
    private volatile bool paused;
    private int generation;
    private int lastPublishedGeneration;
    private readonly HashSet<string> completedTurns = new(StringComparer.Ordinal);
    private readonly HashSet<string> observedActiveTurns = new(StringComparer.Ordinal);
    private int refreshRequested;

    public SessionView View => view;
    internal CodexQueuedHistory History => history;

    internal sealed record Initial(SessionView View, CodexQueuedHistory History);

    public CodexQueuedSession(Initial initial, Func<CancellationToken, Task<ICodexMetadata>> open, Action<SessionView> changed,
        Action<SessionCompletion>? completed = null, Func<Initial, SessionView>? project = null)
    {
        id = initial.View.Id;
        this.project = project;
        view = project?.Invoke(initial) ?? initial.View;
        history = initial.History;
        foreach (var turn in history.Turns.Where(t => TurnState(t) == "completed"))
            if (CodexQueuedHistory.TurnId(turn) is { Length: > 0 } turnId) completedTurns.Add(turnId);
        this.open = open;
        this.changed = changed;
        this.completed = completed;
        refreshRequested = history.HasOlder || history.NeedsDetails ? 1 : 0;
        watcher = WatchAsync(lifetime.Token);
    }

    internal static async Task<SessionView> ReadAsync(ICodexMetadata server, string id, CancellationToken ct)
        => (await ReadInitialAsync(server, id, ct)).View;

    internal static async Task<Initial> ReadInitialAsync(ICodexMetadata server, string id, CancellationToken ct)
        => await ReadSnapshotAsync(server, id, await CodexQueuedHistory.OpenAsync(server, id, ct), ct);

    private static async Task<Initial> ReadSnapshotAsync(ICodexMetadata server, string id, CodexQueuedHistory history,
        CancellationToken ct)
    {
        var thread = history.Thread;
        var saved = CodexSavedSession.ToView(thread, history.Projected) with
        {
            Id = id,
            CanConfigure = false,
            CanSteer = false,
            Model = CodexDesktopAdapter.Text(thread["model"]),
            Mode = CodexDesktopAdapter.Text(thread["collaborationMode"]?["mode"] ?? thread["mode"])
        };
        // A pending item from another client is informational. Its presence or a
        // failed queue query must never override the latest execution outcome.
        int? count = null;
        try
        {
            var queued = await ReadQueueAsync(server, id, 1, ct);
            if (!queued.HasMore) count = queued.Items.Count;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (IOException or OperationCanceledException or JsonException))
        { /* Reading old pending counts is optional. */ }

        var latest = history.Turns.LastOrDefault();
        string runtime = CodexDesktopAdapter.Text(thread["status"]?["type"]);
        string status = runtime switch
        {
            "active" => "active",
            "systemError" => "error",
            _ => TurnState(latest) switch
            {
                "failed" => "error",
                "completed" => "idle",
                "interrupted" when HasTerminalTime(latest) => "interrupted",
                "interrupted" or "inProgress" when runtime != "idle" &&
                    history.Lifecycle.Read(thread, CodexQueuedHistory.TurnId(latest)) is { } state => state,
                "inProgress" or "interrupted" when HasFinalAnswer(latest) => "idle",
                "inProgress" when runtime != "idle" && !HasTerminalTime(latest) => "active",
                "interrupted" when runtime != "idle" => "readOnly",
                _ => "idle"
            }
        };
        return new(saved with
        {
            Status = status,
            StatusDetail = CodexDirectInput.Required,
            PendingMessages = count,
            CanSend = false,
            CanStop = false,
            TurnId = null,
            Prompts = []
        }, history);
    }

    private static bool HasFinalAnswer(JsonNode? turn) => turn?["items"] is JsonArray items &&
        items.LastOrDefault(i => CodexDesktopAdapter.Text(i?["type"]) == "agentMessage")?["phase"]?.ToString() == "final_answer";

    private static string TurnState(JsonNode? turn) => CodexDesktopAdapter.Text(turn?["status"]);
    private static bool HasTerminalTime(JsonNode? turn) => turn?["completedAt"] is not null;

    private static async Task<(JsonArray Items, bool HasMore)> ReadQueueAsync(ICodexMetadata server, string id, int limit, CancellationToken ct)
    {
        var result = await server.CallAsync("thread/queue/list", new { threadId = Guid.Parse(id).ToString("D"), limit }, ct);
        if (result["data"] is not JsonArray items) throw new IOException("Codex 返回了无效的消息队列。");
        return (items, result["nextCursor"] is not null);
    }

    public void SetObserved(bool value)
    {
        observed = value;
        Signal();
    }

    public void Pause(bool value)
    {
        paused = value;
        Interlocked.Increment(ref generation);
        if (!value) Interlocked.Exchange(ref refreshRequested, 1);
        Signal();
    }

    public SessionView AttachCached(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref refreshRequested, 1, 0) == 0) Signal();
        return view;
    }

    private void Signal()
    {
        try { wake.Release(); }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException) { }
    }

    private bool ShouldWatch()
    {
        lock (gate)
            return observed || observedActiveTurns.Count > 0;
    }

    private async Task WatchAsync(CancellationToken ct)
    {
        ICodexMetadata? server = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (paused || Volatile.Read(ref refreshRequested) == 0 && !ShouldWatch())
                {
                    if (server is not null) { await server.DisposeAsync(); server = null; }
                    await wake.WaitAsync(ct);
                    continue;
                }

                // A switch requests a fresh snapshot, but the attach reply carries
                // the cached one immediately. Coalesce switches during one read.
                if (Volatile.Read(ref refreshRequested) == 0)
                    await wake.WaitAsync(TimeSpan.FromSeconds(!observed ? 15 : project is null ? 5 : view.Status == "active" ? 2 : 4), ct);
                else
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                int revision = Volatile.Read(ref generation);
                // 0 idle, 1 requested, 2 already being served. Concurrent cached
                // attaches coalesce, but a new ownership generation forces a fresh read.
                bool requested = Interlocked.CompareExchange(ref refreshRequested, 2, 1) == 1;
                try
                {
                    if (paused || !requested && !ShouldWatch()) continue;
                    server ??= await open(ct);
                    var nextHistory = await history.RefreshAsync(server, id, ct);
                    var next = await ReadSnapshotAsync(server, id, nextHistory, ct);
                    if (paused || revision != Volatile.Read(ref generation)) continue;
                    lock (gate)
                    {
                        string lastTurn = CodexQueuedHistory.TurnId(history.Turns.LastOrDefault());
                        history = next.History;
                        PublishSnapshotLocked(next, lastTurn, revision != lastPublishedGeneration);
                        lastPublishedGeneration = revision;
                        if (observed && history.MoreDetails) Interlocked.Exchange(ref refreshRequested, 1);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is (IOException or OperationCanceledException or JsonException or
                    TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception))
                {
                    if (server is not null) { await server.DisposeAsync(); server = null; }
                    if (paused || revision != Volatile.Read(ref generation)) continue;
                    ConnectionDiagnostics.Record("codex", "history-refresh-failed", 0, error: ex);
                    lock (gate)
                    {
                        PublishLocked(view with { StatusDetail = ShouldWatch()
                            ? "Codex 历史同步暂未完成，将自动重试。"
                            : "暂时无法同步 Codex 历史，正在显示已缓存的会话。" });
                    }
                }
                finally
                {
                    if (requested) Interlocked.CompareExchange(ref refreshRequested, 0, 2);
                    // A background monitor reuses its stateless reader only while
                    // observed. The legacy metadata factory returns one-shot clients.
                    if (project is null && server is not null) { await server.DisposeAsync(); server = null; }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { if (server is not null) await server.DisposeAsync(); }
    }

    private void PublishSnapshotLocked(Initial next, string previousLastTurnId, bool force)
    {
        var notices = new List<SessionCompletion>();
        var presentation = project?.Invoke(next) ?? next.View;
        var latestTurn = next.History.Turns.LastOrDefault();
        string lastTurnId = CodexQueuedHistory.TurnId(latestTurn);
        if (observed && lastTurnId.Length > 0 &&
            (next.View.Status == "active" || lastTurnId != previousLastTurnId &&
                next.View.Status == "readOnly" && TurnState(latestTurn) == "interrupted"))
            observedActiveTurns.Add(lastTurnId);
        foreach (var turn in next.History.Turns)
        {
            string status = TurnState(turn);
            string turnId = CodexQueuedHistory.TurnId(turn);
            if (status is "completed" or "failed" || HasTerminalTime(turn) ||
                HasFinalAnswer(turn) && (turnId != lastTurnId || next.View.Status != "active"))
            {
                observedActiveTurns.Remove(turnId);
            }
            if (status == "completed" && turnId.Length > 0 && completedTurns.Add(turnId) &&
                next.History.ExpandedOlderTurns?.Contains(turnId) != true)
                notices.Add(new($"codex:{id}:{turnId}", id, next.View.Title, turnId));
        }
        observedActiveTurns.RemoveWhere(turnId => turnId != lastTurnId ||
            next.View.Status is not ("active" or "readOnly") || presentation.Status == "interrupted");
        PublishLocked(presentation, force);
        foreach (var notice in notices) completed?.Invoke(notice);
    }

    private void PublishLocked(SessionView next, bool force = false)
    {
        var previous = view;
        next = next with
        {
            Prompts = previous.Prompts.SequenceEqual(next.Prompts) ? previous.Prompts : next.Prompts,
            Messages = previous.Messages.SequenceEqual(next.Messages) ? previous.Messages : next.Messages
        };
        view = next;
        if (previous != next || force) changed(next);
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        await watcher;
        lifetime.Dispose();
        wake.Dispose();
    }
}
