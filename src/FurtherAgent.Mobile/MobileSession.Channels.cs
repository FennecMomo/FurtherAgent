using FurtherAgent.Core;

namespace FurtherAgent.Mobile;

public sealed partial class MobileSession
{
    public LiteWorkspaces? Lite { get; private set; }
    private RemoteSessionConnection? channel;
    private RpcPeer? boundPeer;

    // The device owns discovery, heartbeat and completion events. Each workspace
    // owns only a logical peer and its own selection, history window and settings.
    private async Task<MobileSession> OpenChannelAsync(RemoteDevice owner, RegistryClient client, string code)
    {
        if (remote != owner || !owner.IsConnected) throw new IOException("设备连接已断开，请等待恢复。");
        var connection = new RemoteSessionConnection(owner, client, code);
        var child = new MobileSession(dispatch, cache)
        {
            RequireDedicatedChat = true, Agent = Agent, cacheScope = cacheScope, remote = owner,
            heartbeat = heartbeat, channel = connection, uncertainSends = uncertainSends
        };
        child.Changed += () => { if (Lite?.Active == child) Notify(); };
        child.Failed += failure => { if (Lite?.Items.Contains(child) == true) Failed?.Invoke(failure); };
        connection.Notification += (method, node) =>
        {
            if (method == "session" && node is not null && connection.Peer is { } peer)
                child.HandleSnapshot(peer, node);
        };
        connection.ConnectionChanged += (online, message) => dispatch(() =>
        {
            if (child.channel != connection || online) return;
            child.Status = message;
            child.Notify();
        });
        connection.Reconnected += () =>
        {
            var peer = connection.Peer;
            dispatch(() => _ = child.RestoreChannelAsync(peer));
        };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await connection.ConnectAsync(timeout.Token);
            child.boundPeer = connection.Peer;
            await child.NegotiateAsync(child.Peer);
            return child;
        }
        catch
        {
            await child.DisposeAsync();
            throw;
        }
    }

    private async Task RestoreChannelAsync(RpcPeer source)
    {
        // The first ready event is also raised on initial connect. Only re-attach
        // a confirmed selection, once per replacement peer, never replay a write.
        for (int attempt = 0; selected is not null && Transport == source && boundPeer != source; attempt++)
        {
            await operation.WaitAsync();
            try
            {
                if (selected is not { } id || Transport != source || boundPeer == source) return;
                Busy = true; Status = "正在恢复会话…"; Notify();
                await NegotiateAsync(source);
                if (Transport != source) return;
                try { await AttachCoreAsync(id, reset: false); }
                catch (IOException) when (Transport == source && View is not null)
                {
                    // Another device can replace the chat while we are offline.
                    // Never send the old draft to a replacement implicitly.
                    var catalog = Sorted(await source.CallAsync("sessions", null));
                    if (Transport != source || catalog.Any(item => item.Id == id)) throw;
                    MarkLiteChatReplaced(View);
                    boundPeer = source;
                    Status = View.StatusDetail!;
                    return;
                }
                Status = "已恢复连接 · 未重发任何操作";
                if (View?.OutputFiles is null) await RefreshFilesCoreAsync();
                return;
            }
            catch (Exception ex)
            {
                if (Transport != source) return;
                Status = "恢复读取失败：" + ex.Message;
            }
            finally { Busy = false; operation.Release(); Notify(); }
            await Task.WhenAny(source.Completion!, Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Min(attempt, 4)))));
        }
    }
}
