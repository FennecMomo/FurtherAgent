using FurtherAgent.Core;

namespace FurtherAgent.Mobile;

public sealed record LiteWorkspaceState(string[] Paths, string? ActivePath);

// Like MobileSession, mutations and notifications run on the application dispatcher.
// One device can keep several independent, fully attached Lite conversations.
public sealed class LiteWorkspaces : IAsyncDisposable
{
    private readonly MobileSession device;
    private readonly Func<Task<MobileSession>> openChannel;
    private readonly Action notify;
    private readonly List<MobileSession> items = [];
    private bool disposed;

    internal LiteWorkspaces(MobileSession device, Func<Task<MobileSession>> openChannel, Action notify)
        => (this.device, this.openChannel, this.notify) = (device, openChannel, notify);

    public IReadOnlyList<MobileSession> Items => items;
    public bool Contains(string id) => items.Any(item => item.View?.Id == id);
    public MobileSession? Active { get; private set; }
    public event Action<LiteWorkspaceState>? SelectionChanged;
    public LiteWorkspaceState State => new(items.Select(item => item.View!.Cwd).ToArray(), Active?.View?.Cwd);

    private static string Key(string path) => path.Trim().Replace('/', '\\').TrimEnd('\\');
    private static bool SamePath(string a, string b) => StringComparer.OrdinalIgnoreCase.Equals(Key(a), Key(b));
    private MobileSession? Find(string path) => items.FirstOrDefault(item => SamePath(item.View!.Cwd, path));

    private void Publish()
    {
        SelectionChanged?.Invoke(State);
        notify();
    }

    public void Activate(MobileSession item)
    {
        if (Active == item || !items.Contains(item)) return;
        Active = item;
        Publish();
    }

    public async Task RemoveAsync(MobileSession item)
    {
        int index = items.IndexOf(item);
        if (index < 0) return;
        items.RemoveAt(index);
        if (Active == item) Active = items.Count == 0 ? null : items[Math.Min(index, items.Count - 1)];
        Publish();
        await item.DisposeAsync();
    }

    public async Task OpenAsync(string path, bool reset = false)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请选择工作区。");
        var existing = Find(path);
        if (reset && (existing is null || existing != Active)) throw new IOException("当前工作区已变更，请重新选择。");
        if (existing is null)
        {
            await AddAsync(child => child.OpenLiteAsync(path));
            return;
        }
        if (reset || existing.View?.Status == "readOnly")
        {
            await existing.OpenLiteAsync(existing.View!.Cwd, reset);
            if (!items.Contains(existing)) return;
            Active = existing;
            Publish();
        }
        else Activate(existing);
    }

    public Task SelectByIdAsync(string id)
    {
        if (items.FirstOrDefault(item => item.View?.Id == id) is not { } found)
            return AddAsync(child => child.SelectAsync(id));
        Activate(found);
        return Task.CompletedTask;
    }

    private async Task AddAsync(Func<MobileSession, Task> attach)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (items.Count >= RemoteSessionConnection.MaxSharedChannels)
            throw new IOException($"最多同时连接 {RemoteSessionConnection.MaxSharedChannels} 个工作区，请先移除一个连接。");
        var child = await openChannel();
        try
        {
            await attach(child);
            ObjectDisposedException.ThrowIf(disposed, this);
            // A manually typed alias may resolve to a workspace already open.
            if (items.FirstOrDefault(item => item.View!.Id == child.View!.Id) is { } duplicate)
            {
                Activate(duplicate);
                return;
            }
            var replaced = Find(child.View!.Cwd);
            if (replaced is null) items.Add(child);
            else items[items.IndexOf(replaced)] = child;
            Activate(child);
            if (replaced is not null) await replaced.DisposeAsync();
        }
        finally { if (!items.Contains(child)) await child.DisposeAsync(); }
    }

    public async Task RestoreAsync(LiteWorkspaceState? saved, string legacyPath)
    {
        // A deliberately empty list must stay empty. Only a first launch or a
        // legacy installation defaults to the most recent chat on the device.
        if (items.Count != 0 || disposed) return;
        string? preferred = saved is null
            ? string.IsNullOrWhiteSpace(legacyPath) ? device.Sessions.FirstOrDefault()?.Cwd : legacyPath
            : saved.ActivePath;
        string[] paths = saved?.Paths ?? (preferred is null ? [] : [preferred]);
        var targets = paths.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(path => device.Sessions.FirstOrDefault(s => SamePath(s.Cwd, path)))
            .OfType<SessionInfo>().DistinctBy(s => s.Id).Take(RemoteSessionConnection.MaxSharedChannels);
        // Restore resolves the current chat by workspace, never creates or resets
        // a chat, and does not let one stale directory break the other connections.
        var restored = await Task.WhenAll(targets.Select(async info =>
        {
            MobileSession? child = null;
            try
            {
                child = await openChannel();
                await child.SelectAsync(info.Id);
                return child;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
            {
                if (child is not null) await child.DisposeAsync();
                return null;
            }
        }));
        foreach (var child in restored.OfType<MobileSession>())
        {
            if (disposed) await child.DisposeAsync();
            else items.Add(child);
        }
        Active = preferred is null ? items.FirstOrDefault() : Find(preferred) ?? items.FirstOrDefault();
        notify();
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        var closing = items.ToArray();
        Active = null; items.Clear();
        await Task.WhenAll(closing.Select(item => item.DisposeAsync().AsTask()));
    }
}
