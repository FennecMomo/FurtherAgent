using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

internal sealed class CodexHistoryPageTooLargeException() : IOException("Codex 历史页超过本机读取上限。");

// Desktop uses a shared loopback socket. Lite owns a private stdio child per attached thread.
internal sealed class CodexLiveConnection(string? liteHome = null) : ICodexMetadata
{
    private System.Diagnostics.Process? child;
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode>> pending = new();
    internal int TraceId { get; } = ConnectionDiagnostics.NewId();
    private Task? reader;
    private long sequence;

    public event Action<string, JsonNode?, JsonNode?>? Received;
    public event Action<string>? Faulted;

    public async Task OpenAsync(string endpoint, CancellationToken ct)
    {
        if (endpoint == "stdio")
        {
            child = CodexAppServer.StartProcess(liteHome ?? throw new IOException("缺少 Lite 数据目录。"));
            child.BeginErrorReadLine();
            reader = ReadLinesAsync(child.StandardOutput, lifetime.Token);
        }
        else await OpenSocketAsync(endpoint, ct);
        await CallAsync("initialize", new { clientInfo = CodexAppServer.ClientInfo,
            capabilities = new { experimentalApi = true } }, ct);
        await WriteAsync(Json.Node(new { method = "initialized" }), ct);
    }

    private async Task OpenSocketAsync(string endpoint, CancellationToken ct)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("ws" or "wss") || !uri.IsLoopback ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0)
            throw new IOException("共享 Codex App Server 必须使用回环 WebSocket 地址。");
        socket.Options.Proxy = null;
        if (Environment.GetEnvironmentVariable("FURTHERAGENT_CODEX_APP_SERVER_TOKEN_FILE") is { Length: > 0 } file)
        {
            string token = (await File.ReadAllTextAsync(file, ct)).Trim();
            if (token.Length == 0 || token.Any(char.IsWhiteSpace)) throw new IOException("共享 Codex App Server 令牌文件格式无效。");
            socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try { await socket.ConnectAsync(uri, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new IOException("连接本机共享 Codex App Server 超时。"); }
        reader = ReadAsync(lifetime.Token);
    }

    public async Task<JsonNode> CallAsync(string method, object args, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        long id = Interlocked.Increment(ref sequence);
        var reply = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;
        try
        {
            await WriteAsync(Json.Node(new { id, method, @params = args }), deadline.Token);
            var received = await reply.Task.WaitAsync(deadline.Token);
            if (received["error"] is { } error)
                throw new CodexAppServerRequestException(method, CodexRecovery.ErrorText(error), error["code"]?.GetValue<int>());
            return received["result"] ?? throw new IOException("共享 Codex App Server 返回了空结果。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !lifetime.IsCancellationRequested)
        { throw new TimeoutException($"等待 Codex {method} 回执超时。"); }
        finally { pending.TryRemove(id, out _); }
    }

    public Task RespondAsync(JsonNode requestId, JsonNode result, CancellationToken ct) => WriteAsync(new JsonObject
    {
        ["id"] = requestId.DeepClone(), ["result"] = result.DeepClone()
    }, ct);

    private async Task WriteAsync(JsonNode message, CancellationToken ct)
    {
        byte[] data = Encoding.UTF8.GetBytes(message.ToJsonString(Json.Options));
        await writer.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            // Once a shared frame starts, a controller disappearing can only
            // cancel its own wait, not truncate the other controllers' stream.
            using var write = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            write.CancelAfter(TimeSpan.FromSeconds(10));
            if (child is null) await socket.SendAsync(data.AsMemory(), WebSocketMessageType.Text, true, write.Token);
            else
            {
                await child.StandardInput.WriteLineAsync(Encoding.UTF8.GetString(data).AsMemory(), write.Token);
                await child.StandardInput.FlushAsync(write.Token);
            }
        }
        catch (WebSocketException ex) { throw new IOException("共享 Codex App Server 已断开。", ex); }
        finally { writer.Release(); }
    }

    private async Task ReadAsync(CancellationToken ct)
    {
        try
        {
            byte[] buffer = new byte[32 * 1024];
            using var message = new MemoryStream();
            long? overflow = null;
            long bytes = 0;
            while (!ct.IsCancellationRequested)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (part.MessageType == WebSocketMessageType.Close) throw new IOException("共享 Codex App Server 已断开。");
                if (part.MessageType != WebSocketMessageType.Text)
                    throw new IOException("共享 Codex App Server 返回了无效消息。");
                bytes += part.Count;
                // An oversized local JSON-RPC result is not a broken socket. Drain just
                // that message without buffering the excess, then fail its own request.
                if (overflow is null && bytes > Frames.MaxBytes)
                {
                    if (!TryReadResultId(message.GetBuffer().AsSpan(0, (int)message.Length), out var id))
                        throw new IOException("无法识别超大的 Codex 本机事件。");
                    overflow = id;
                }
                if (overflow is null) message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;

                if (overflow is long request)
                {
                    ConnectionDiagnostics.Record("codex", "oversize-result", TraceId, bytes: bytes);
                    if (pending.TryGetValue(request, out var waiting))
                        waiting.TrySetException(new CodexHistoryPageTooLargeException());
                    message.SetLength(0);
                    message.Capacity = 0;
                    overflow = null;
                    bytes = 0;
                    continue;
                }
                bytes = 0;
                message.Position = 0;
                var value = JsonNode.Parse(message) ?? throw new IOException("共享 Codex App Server 返回了空消息。");
                message.SetLength(0);
                if (message.Capacity > 4 * 1024 * 1024) message.Capacity = 0;
                Dispatch(value);
            }
        }
        catch (Exception ex)
        {
            foreach (var reply in pending.Values)
                reply.TrySetException(new IOException("共享 Codex App Server 已断开。", ex));
            if (!ct.IsCancellationRequested)
            {
                ConnectionDiagnostics.Record("codex", "reader-failed", TraceId, error: ex);
                Faulted?.Invoke(ex.Message);
            }
        }
    }

    // Read only the envelope prefix. Never infer the recipient from a nested id,
    // another pending request, or a server-initiated method with a numeric id.
    private static bool TryReadResultId(ReadOnlySpan<byte> prefix, out long id)
    {
        id = 0;
        var reader = new Utf8JsonReader(prefix, isFinalBlock: false, state: default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
        bool found = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1)
        {
            if (reader.ValueTextEquals("result"u8)) return found;
            if (reader.ValueTextEquals("method"u8)) return false;
            bool isId = reader.ValueTextEquals("id"u8);
            if (!reader.Read()) return false;
            if (isId)
            {
                if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out id)) return false;
                found = true;
            }
            else if (!reader.TrySkip()) return false;
        }
        return false;
    }

    private void Dispatch(JsonNode value)
    {
        if (value["method"] is JsonValue method)
            Received?.Invoke(method.GetValue<string>(), value["params"], value["id"]);
        else if (value["id"] is JsonValue response && response.TryGetValue<long>(out long id) &&
            pending.TryGetValue(id, out var reply))
            reply.TrySetResult(value);
    }

    private async Task ReadLinesAsync(StreamReader output, CancellationToken ct)
    {
        try
        {
            while (await output.ReadLineAsync(ct) is { } line)
                Dispatch(JsonNode.Parse(line) ?? throw new IOException("Codex CLI 返回了空消息。"));
            throw new IOException("Codex CLI 已退出。");
        }
        catch (Exception ex)
        {
            foreach (var reply in pending.Values) reply.TrySetException(new IOException("Codex CLI 已断开。", ex));
            if (!ct.IsCancellationRequested)
            {
                ConnectionDiagnostics.Record("codex-lite", "reader-failed", TraceId, error: ex);
                Faulted?.Invoke(ex.Message);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        socket.Abort();
        if (reader is not null) await reader;
        if (child is not null)
        {
            child.StandardInput.Close();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await child.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); }
            child.Dispose();
        }
        socket.Dispose();
        lifetime.Dispose();
        writer.Dispose();
    }
}
