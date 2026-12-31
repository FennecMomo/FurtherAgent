using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// Browsing must never issue thread/resume. The monitor follows persisted history,
// while explicit mutations temporarily acquire the native single-writer lease.
internal sealed class CodexBackgroundSession : IAsyncDisposable
{
    internal const string Busy = "桌面或其他 Codex 正在使用此会话。可继续查看，释放后自动恢复操作。";
    private readonly string home;
    private readonly string id;
    private readonly bool lite;
    private readonly CodexQueuedSession monitor;
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object gate = new();
    private readonly HashSet<string> notified = new(StringComparer.Ordinal);
    private volatile CodexLiveSession? writer;
    private volatile SessionView view;
    private volatile bool observed;
    private volatile bool disposed;
    private volatile bool acquiring;
    private int releaseScheduled;
    private long uncertainUntil;
    private volatile string? lastMode;

    public SessionView View => view;
    internal bool Writing => writer is not null || acquiring;
    internal bool ReadyForReset => !acquiring && (writer?.ReadyForReset ??
        (view.CanSend && !HasWriter(home, id) && CodexRecovery.CanReplaceLiteChat(view)));
    public event Action<SessionView>? Changed;
    public event Action<SessionCompletion>? Completed;
    public event Action<SessionFailure>? Failed;
    public event Action<string>? Faulted;

    private CodexBackgroundSession(string home, string id, CodexQueuedSession.Initial seed, bool lite)
    {
        this.home = home;
        this.id = id;
        this.lite = lite;
        monitor = new CodexQueuedSession(seed, ct => OpenReaderAsync(home, ct), Stored, Notify, Present);
        view = monitor.View;
    }

    private static async Task<ICodexMetadata> OpenReaderAsync(string home, CancellationToken ct)
    {
        var reader = new CodexLiveConnection(home, background: true);
        try { await reader.OpenAsync("stdio", ct); return reader; }
        catch { await reader.DisposeAsync(); throw; }
    }

    internal static async Task<CodexBackgroundSession> OpenAsync(string home, string id, CancellationToken ct, bool lite = false)
    {
        await using var reader = await OpenReaderAsync(home, ct);
        var seed = await CodexQueuedSession.ReadInitialAsync(reader, id, ct);
        ct.ThrowIfCancellationRequested();
        return new(home, id, seed, lite);
    }

    // Codex uses a byte-range lock on Windows. Probe with a shared read only:
    // a leftover empty file by itself is not evidence of an active writer.
    // thread/resume remains the authority on every platform, including races.
    internal static bool HasWriter(string home, string id)
    {
        if (!OperatingSystem.IsWindows()) return false;
        string path = Path.Combine(home, "thread-writer-locks", Guid.Parse(id).ToString("D") + ".lock");
        try
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _ = file.ReadByte();
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private SessionView Present(CodexQueuedSession.Initial snapshot)
    {
        var stored = snapshot.View;
        bool busy = HasWriter(home, id);
        string status = stored.Status;
        if (busy && status is ("idle" or "interrupted")) status = "readOnly";
        if (!busy && status is ("active" or "readOnly") && OperatingSystem.IsWindows())
            status = "interrupted"; // A crashed owner might never have recorded its terminal event.
        if (busy) lastMode = null;
        var latest = snapshot.History.Turns.LastOrDefault();
        var prompts = busy ? [] : CodexQuestions.Pending(snapshot.History.Turns.OfType<JsonObject>().ToArray());
        if (!busy && CodexRecovery.Pending(latest, status) is { } recovery) prompts.Add(recovery);
        string detail = status == "error" ? CodexRecovery.TurnDetail(latest) : "";
        return stored with
        {
            Status = status, CanSend = !busy, CanConfigure = !busy, CanStop = false, CanSteer = true,
            Mode = string.IsNullOrEmpty(stored.Mode) ? lastMode ?? "default" : stored.Mode,
            StatusDetail = busy ? (detail.Length == 0 ? Busy : detail + " " + Busy) : detail.Length > 0 ? detail : null,
            Prompts = prompts
        };
    }

    public SessionView AttachCached(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Writing)
        {
            monitor.AttachCached(ct);
            if (view.CanSend && HasWriter(home, id))
            {
                monitor.Pause(false);
                return FollowOnly(view);
            }
        }
        return view;
    }

    private static SessionView FollowOnly(SessionView snapshot) => snapshot with
    {
        Status = snapshot.Status == "active" ? "active" : "readOnly",
        CanSend = false, CanStop = false, CanConfigure = false, TurnId = null, StatusDetail = Busy, Prompts = []
    };

    public void SetObserved(bool value)
    {
        observed = value;
        monitor.SetObserved(value);
        writer?.SetObserved(value);
    }

    private void Stored(SessionView snapshot)
    {
        lock (gate)
        {
            if (disposed || Writing) return;
            view = snapshot;
            Changed?.Invoke(snapshot);
        }
    }

    private void Notify(SessionCompletion notice)
    {
        lock (gate)
        {
            if (!disposed && notified.Add(notice.TurnId ?? notice.EventId)) Completed?.Invoke(notice);
        }
    }

    private void LiveChanged(CodexLiveSession source, SessionView next)
    {
        lock (gate)
        {
            if (disposed || !ReferenceEquals(writer, source)) return;
            view = next;
            if (!string.IsNullOrEmpty(next.Mode)) lastMode = next.Mode;
            Changed?.Invoke(next);
        }
        if (next.Status != "active") ScheduleRelease();
    }

    private async Task<CodexLiveSession> AcquireAsync(CancellationToken ct)
    {
        if (writer is { } current) return current;
        if (HasWriter(home, id))
        {
            Stored(FollowOnly(view));
            monitor.Pause(false);
            throw new IOException(Busy);
        }

        acquiring = true;
        monitor.Pause(true);
        var candidate = new CodexLiveSession(id, backgroundHome: home, lite: lite);
        candidate.SetObserved(observed);
        candidate.Changed += next => LiveChanged(candidate, next);
        candidate.Completed += Notify;
        if (lite) candidate.Failed += failure => Failed?.Invoke(failure);
        candidate.Faulted += error => { if (ReferenceEquals(candidate, writer)) Faulted?.Invoke(error); };
        try
        {
            await candidate.AttachAsync("stdio", ct, monitor.History);
            writer = candidate;
            ConnectionDiagnostics.Record("codex", "writer-acquired", candidate.TraceId);
            return candidate;
        }
        catch (CodexAppServerRequestException ex) when (ex.WriterBusy)
        {
            ConnectionDiagnostics.Record("codex", "writer-busy", candidate.TraceId);
            throw new IOException(Busy, ex);
        }
        catch (TimeoutException ex) when (lite)
        {
            throw new IOException("恢复 Codex 会话超时，本次操作尚未提交，仍可查看历史。请稍后重试。", ex);
        }
        finally
        {
            acquiring = false;
            if (writer is null)
            {
                monitor.Pause(false);
                await candidate.DisposeAsync();
            }
        }
    }

    // Called under operations. The writer can be newer than the browsing
    // session. Compare against its launch credentials, not the reader's.
    private async Task RefreshWriterAsync()
    {
        if (!lite || writer is not { } current) return;
        var next = CodexLiteLogin.Prepare(home);
        if (current.Login == next) return;
        if (current.ReadyForRelease && uncertainUntil <= Environment.TickCount64)
        {
            await ReleaseWriterAsync(current);
            return;
        }
        if (current.Login?.SameAccount(next) == true) return;
        throw new IOException(current.Login?.Account is not null && next?.Account is not null
            ? "桌面账号或工作区已切换，请等待当前任务结束后再试。"
            : "登录信息已更新，无法确认是否为同一账号，请等待当前任务结束后再试。");
    }

    internal async Task MutateAsync(Func<CodexLiveSession, Task> action, CancellationToken ct, bool requireLive = false)
    {
        await operations.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (requireLive && writer is null) throw new IOException("没有由接入端控制的活动任务。");
            // Interrupts and answers to pending approvals belong to the old writer.
            if (!requireLive) await RefreshWriterAsync();
            var live = await AcquireAsync(ct);
            try { await action(live); }
            catch (Exception ex) when (ex is SubmissionUncertainException or OperationCanceledException or TimeoutException)
            {
                // A lost controller/sent request may still produce turn/started.
                // Do not dispose the child immediately or ever replay the operation.
                uncertainUntil = Environment.TickCount64 + 30_000;
                throw;
            }
        }
        finally
        {
            operations.Release();
            ScheduleRelease();
        }
    }

    private void ScheduleRelease()
    {
        if (disposed || writer is null || Interlocked.Exchange(ref releaseScheduled, 1) != 0) return;
        _ = ReleaseWhenIdleAsync();
    }

    private async Task ReleaseWhenIdleAsync()
    {
        try
        {
            // Leave callbacks on the native reader first. Never dispose from inside
            // the receive loop, or while another controller is committing an action.
            long delay = Math.Clamp(Interlocked.Read(ref uncertainUntil) - Environment.TickCount64, 150, 30_000);
            await Task.Delay((int)delay, lifetime.Token);
            await operations.WaitAsync(lifetime.Token);
            try
            {
                if (writer is not { ReadyForRelease: true } retiring) return;
                if (uncertainUntil > Environment.TickCount64) return;
                await ReleaseWriterAsync(retiring);
            }
            finally { operations.Release(); }
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ConnectionDiagnostics.Record("codex", "writer-release-failed", 0, error: ex);
            if (!disposed) monitor.Pause(false);
        }
        finally
        {
            Interlocked.Exchange(ref releaseScheduled, 0);
            if (!disposed && writer?.ReadyForRelease == true) ScheduleRelease();
        }
    }

    private async Task ReleaseWriterAsync(CodexLiveSession retiring)
    {
        writer = null;
        try
        {
            await retiring.UnsubscribeAsync();
            await retiring.DisposeAsync();
            ConnectionDiagnostics.Record("codex", "writer-released", retiring.TraceId);
        }
        finally { monitor.Pause(false); }
    }

    internal async Task<AgentSettings> SettingsAsync(CancellationToken ct)
    {
        await operations.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await RefreshWriterAsync();
            if (writer is { } current) return await current.SettingsAsync(ct);
        }
        finally { operations.Release(); }

        await using var server = await OpenReaderAsync(home, ct);
        var info = await CodexSavedSession.ReadMetadataAsync(server, id, ct);
        string provider = CodexDesktopAdapter.Text(info["modelProvider"]);
        var models = await CodexSettingsCatalog.ModelsAsync(server, provider, ct);
        string? usage;
        try { usage = CodexSettingsCatalog.Usage(await server.CallAsync("account/rateLimits/read", new { }, ct)); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or TimeoutException) { usage = "套餐限额暂不可读。"; }
        bool editable = !HasWriter(home, id);
        return new(CodexDesktopAdapter.Text(info["model"]), provider, lastMode ?? view.Mode ?? "default", models,
            editable && models.Count > 0, editable, editable ? "仅修改此会话，后续轮次生效。" : Busy,
            CodexDesktopAdapter.Text(info["reasoningEffort"]), editable && models.Any(m => m.ReasoningEfforts?.Count > 0),
            usage, true, CodexPermissions.Current(Json.Node(new { latestThreadSettings = info })), editable);
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        lifetime.Cancel();
        await operations.WaitAsync();
        try
        {
            await monitor.DisposeAsync();
            if (writer is { } retiring)
            {
                writer = null;
                await retiring.DisposeAsync();
            }
        }
        finally { operations.Release(); lifetime.Dispose(); }
    }
}
