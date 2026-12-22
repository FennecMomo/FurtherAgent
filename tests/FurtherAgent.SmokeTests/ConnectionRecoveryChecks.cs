using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FurtherAgent.Core;
using FurtherAgent.Mobile;

internal static class ConnectionRecoveryChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        // A long agent operation must not prevent the transport from answering a ping.
        var transport = new ProbeTransport();
        await using (var peer = new RpcPeer(transport))
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            peer.Handler = async (_, _, ct) => { entered.TrySetResult(); await release.Task.WaitAsync(ct); return null; };
            peer.Start();
            await transport.Input.Writer.WriteAsync(Json.Node(new { id = "send", method = "send" }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await transport.Input.Writer.WriteAsync(Json.Node(new { id = "ping", method = "transport-ping" }));
            var pong = await transport.Output.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            check(pong["id"]?.ToString() == "ping" && pong["result"]?.GetValue<bool>() == true,
                "transport heartbeat answers while an agent operation is pending");
            release.TrySetResult();
        }

        var reservation = new TcpListener(IPAddress.Loopback, 0); reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port; reservation.Stop();
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(root, "src/FurtherAgent.Server/bin/Release/net10.0/FurtherAgent.Server.dll"));
        start.ArgumentList.Add("--urls"); start.ArgumentList.Add($"http://127.0.0.1:{port}");
        using var server = Process.Start(start)!; server.BeginOutputReadLine(); server.BeginErrorReadLine();
        try
        {
            using var registry = new RegistryClient($"http://127.0.0.1:{port}");
            for (int i = 0; ; i++)
            {
                try { await registry.CheckHealthAsync(default); break; }
                catch { if (i >= 40) throw; await Task.Delay(100); }
            }
            await using var host = new DeviceHost(registry, () => new TestAdapter(), enableLan: false);
            await host.StartAsync("Connection recovery smoke");
            await CheckIsolationAsync(registry, check);
            await using var gateway = new BlackholeGateway(port);
            using (var delayed = new RegistryClient(gateway.Url))
            await using (var device = new RemoteDevice(false))
            {
                await device.ConnectAsync(delayed, host.Lease!.Code);
                var original = device.Peer;
                gateway.Pause = true;
                var ping = device.CheckConnectionAsync();
                await Until(() => device.CheckingAgain, 6);
                gateway.Pause = false;
                check(await ping && original == device.Peer && device.IsConnected && device.ReconnectCount == 0,
                    "one delayed heartbeat gets a second probe without tearing down the original connection");
                using var cancelled = new CancellationTokenSource();
                gateway.Pause = true;
                var cancelledPing = device.CheckConnectionAsync(cancelled.Token);
                cancelled.Cancel();
                await cancelledPing;
                gateway.Pause = false;
                check(await device.CheckConnectionAsync() && original == device.Peer,
                    "cancelling the caller's probe never aborts an otherwise healthy socket");
            }
            await using var mobile = new MobileSession(a => a());
            await mobile.ConnectAsync(gateway.Url, host.Lease!.Code);
            await mobile.SelectAsync("test");
            await mobile.ResumeAsync();
            check(mobile.Connected && mobile.View?.Id == "test", "mobile resume retains the live connection and selected session");
            gateway.Drop = true;
            await Until(() => !mobile.Connected, 14);
            check(!mobile.Connected, "heartbeat detects a silent network blackhole without waiting for manual reconnect");
            gateway.Drop = false;
            await Until(() => mobile.Connected && !mobile.Busy, 45);
            await mobile.ResumeAsync();
            check(mobile.Connected && mobile.View?.Id == "test" && TestAdapter.Sends == 0,
                "network recovery automatically restores the session without replaying messages");
            await mobile.DisconnectAsync();
            await mobile.ResumeAsync();
            check(!mobile.HasConnection && !mobile.Connected, "foreground recovery respects explicit disconnect");
        }
        finally { if (!server.HasExited) { server.Kill(true); await server.WaitForExitAsync(); } }
    }

    private static async Task CheckIsolationAsync(RegistryClient registry, Action<bool, string> check)
    {
        var adapters = new ConcurrentDictionary<string, FaultAdapter>();
        await using var host = new DeviceHost(registry, () => new FaultAdapter(adapters), enableLan: false);
        await host.StartAsync("Session isolation");
        await using var first = new RemoteDevice(false);
        await using var second = new RemoteDevice(false);
        await first.ConnectAsync(registry, host.Lease!.Code);
        await second.ConnectAsync(registry, host.Lease.Code);
        var original = first.Peer;
        var views = Channel.CreateUnbounded<SessionView>();
        first.Notification += (method, value) =>
        {
            if (method == "session") views.Writer.TryWrite(Json.Read<SessionView>(value));
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        async Task<SessionView> Next(Func<SessionView, bool> matches)
        {
            while (true)
            {
                var view = await views.Reader.ReadAsync(deadline.Token);
                if (matches(view)) return view;
            }
        }
        await first.Peer.CallAsync("attach", new { id = "a" });
        await second.Peer.CallAsync("attach", new { id = "b" });
        var a = adapters["a"];
        a.Emit("initial");
        await Next(v => v.Messages[0].Text == "initial");
        var invalid = new SessionUpdateReader(original);
        check(invalid.Read(Json.Node(new SessionUpdate(40, 39, 2, a.View("invalid")))) is null &&
            (await Next(v => v.Messages[0].Text == "initial")).Id == "a" && a.Attaches == 1,
            "a broken delta asks for a fresh baseline without reconnecting, reattaching or repeating an operation");
        a.BrokenUpdate();
        var stale = await Next(v => v.Status == "readOnly");
        check(!stale.CanSend && stale.Messages[0].Text == "initial" && stale.Prompts.Count == 0 && stale.StatusDetail?.Contains("更新失败") == true,
            "a rejected snapshot marks only the affected session stale and retains the last valid display");
        a.Emit("after-bad-frame");
        check((await Next(v => v.Messages[0].Text == "after-bad-frame")).Id == "a" && first.Peer == original,
            "a failed snapshot serialization does not stop follow-up updates");
        a.Fault();
        var fault = await Next(v => v.Status == "readOnly");
        check(!fault.CanSend && fault.CanStop == false && fault.Messages[0].Text == "after-bad-frame" &&
            await first.CheckConnectionAsync() && await second.CheckConnectionAsync(),
            "adapter failure preserves the transcript, device heartbeat and independent controller");
        bool blocked = false;
        try { await first.Peer.CallAsync("send", new { session = "a", text = "must not send" }); }
        catch (IOException) { blocked = true; }
        check(blocked && a.Sends == 0, "a faulted selection rejects actions until a successful reattach");
        var other = Json.Read<SessionView>(await original.CallAsync("attach", new { id = "b" }));
        a.Fault();
        a.Emit("stale");
        adapters["b"].Emit("following");
        check(other.Id == "b" && (await Next(v => v.Messages[0].Text == "following")).Id == "b" &&
            first.Peer == original && first.ReconnectCount == 0, "switching away from a faulted session keeps the same RPC connection");
        await first.DisposeAsync();
        check(await second.CheckConnectionAsync() && (await second.Peer.CallAsync("sessions", null)) is JsonArray &&
            second.ReconnectCount == 0, "one subscriber leaving does not tear down the other controller");
    }

    private sealed class FaultAdapter(ConcurrentDictionary<string, FaultAdapter> adapters) : IAgentAdapter
    {
        private string id = "";
        public int Attaches, Sends;
        public AgentInfo Info { get; } = new("fixture", "Isolation", true, "");
        public event Action<SessionView>? Changed;
        public event Action<string>? Faulted;
        public Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionInfo>>([new("a", "A", ""), new("b", "B", "")]);
        public SessionView View(string text) => new(id, id, "", "idle", null, [new("Codex", text)], []);
        public Task<SessionView> AttachAsync(string session, CancellationToken ct)
        {
            id = session; adapters[id] = this; Attaches++;
            return Task.FromResult(View("attached"));
        }
        public void Emit(string text) => Changed?.Invoke(View(text));
        public void Fault() => Faulted?.Invoke("test adapter failure");
        public void BrokenUpdate()
        {
            JsonNode deep = new JsonObject();
            for (int i = 0; i < 80; i++) deep = new JsonArray(deep);
            Changed?.Invoke(View("bad") with { Prompts = [new("bad", "fixture", "", "", deep)] });
        }
        public Task SendAsync(string text, CancellationToken ct) { Sends++; return Task.CompletedTask; }
        public Task InterruptAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task RespondAsync(string id, string decision, JsonNode? response, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task Until(Func<bool> condition, int seconds)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!condition()) await Task.Delay(100, stop.Token);
    }

    private sealed class ProbeTransport : IJsonTransport
    {
        public Channel<JsonNode> Input { get; } = Channel.CreateUnbounded<JsonNode>();
        public Channel<JsonNode> Output { get; } = Channel.CreateUnbounded<JsonNode>();
        public async Task<JsonNode> ReadAsync(CancellationToken ct) => await Input.Reader.ReadAsync(ct);
        public async Task WriteAsync(JsonNode message, CancellationToken ct) => await Output.Writer.WriteAsync(message, ct);
        public ValueTask DisposeAsync() { Input.Writer.TryComplete(); Output.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    // Loopback-only network interruption; never changes the user's NIC, proxy or VPN.
    private sealed class BlackholeGateway : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentBag<Task> tunnels = [];
        private readonly Task accepting;
        public volatile bool Drop, Pause;
        public string Url { get; }
        public BlackholeGateway(int targetPort)
        {
            listener.Start(); Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
            accepting = AcceptAsync(targetPort);
        }
        private async Task AcceptAsync(int targetPort)
        {
            try { while (!stop.IsCancellationRequested) tunnels.Add(TunnelAsync(await listener.AcceptTcpClientAsync(stop.Token), targetPort)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        private async Task TunnelAsync(TcpClient incoming, int targetPort)
        {
            using (incoming)
            using (var outgoing = new TcpClient())
            using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                try
                {
                    await outgoing.ConnectAsync(IPAddress.Loopback, targetPort, lifetime.Token);
                    var upload = CopyAsync(incoming.GetStream(), outgoing.GetStream(), lifetime.Token);
                    var download = CopyAsync(outgoing.GetStream(), incoming.GetStream(), lifetime.Token);
                    await Task.WhenAny(upload, download); lifetime.Cancel();
                    await Task.WhenAll(upload, download);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            }
        }
        private async Task CopyAsync(Stream source, Stream destination, CancellationToken ct)
        {
            byte[] buffer = new byte[16384];
            while (await source.ReadAsync(buffer, ct) is int count && count > 0)
            {
                while (Pause) await Task.Delay(20, ct);
                if (!Drop) await destination.WriteAsync(buffer.AsMemory(0, count), ct);
            }
        }
        public async ValueTask DisposeAsync()
        {
            stop.Cancel(); await accepting; listener.Stop(); await Task.WhenAll(tunnels); stop.Dispose();
        }
    }
}
