using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

internal sealed class CodexHistoryPageTooLargeException() : IOException("Codex 历史页超过本机读取上限。");

// A shared desktop socket, or an isolated stdio process in the requested profile.
internal sealed class CodexLiveConnection(string? home = null, bool background = false, bool liteWriter = false) : ICodexMetadata
{
    private System.Diagnostics.Process? child;
    private Task stderr = Task.CompletedTask;
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode>> pending = new();
    internal int TraceId { get; } = ConnectionDiagnostics.NewId();
    internal CodexLiteLogin.Login? Login { get; private set; }
    private Task? reader;
    private long sequence;

    public event Action<string, JsonNode?, JsonNode?>? Received;
    public event Action<string>? Faulted;

    public async Task OpenAsync(string endpoint, CancellationToken ct)
    {
        if (endpoint == "stdio")
        {
            child = CodexAppServer.StartProcess(home ?? throw new IOException("缺少 Codex 数据目录。"), out var login, background);
            Login = login;
            stderr = CodexAppServer.DrainAsync(child.StandardError);
            reader = ReadLinesAsync(child.StandardOutput.BaseStream, lifetime.Token);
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
        // Leave room inside the mobile send deadline (180s) for the first
        // deferred page and turn/start. Never extend or replay a submitted turn.
        deadline.CancelAfter(TimeSpan.FromSeconds(liteWriter && method == "thread/resume" ? 110 : 25));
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

    // A stdio line, like a WebSocket frame, may contain hundreds of MiB of history.
    // Drain an oversized reply through its newline without losing the next event.
    internal static async Task ReadFramesAsync(Stream output, Action<JsonNode> receive, Action<long> overflow,
        CancellationToken ct, int maxBytes = Frames.MaxBytes)
    {
        byte[] buffer = new byte[32 * 1024];
        using var frame = new MemoryStream();
        long? skip = null;
        int read;
        while ((read = await output.ReadAsync(buffer, ct)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (int offset = 0; offset < read;)
            {
                int newline = Array.IndexOf(buffer, (byte)'\n', offset, read - offset);
                int count = (newline < 0 ? read : newline) - offset;
                if (skip is null)
                {
                    if (frame.Length + count > maxBytes)
                    {
                        frame.Write(buffer, offset, maxBytes - (int)frame.Length);
                        if (!TryReadResultId(frame.GetBuffer().AsSpan(0, (int)frame.Length), out var id))
                            throw new IOException("无法识别超大的 Codex 本机事件。");
                        skip = id;
                    }
                    else frame.Write(buffer, offset, count);
                }
                if (newline < 0) break;
                if (skip is long request) overflow(request);
                else if (frame.Length != 0)
                    receive(JsonNode.Parse(frame.GetBuffer().AsSpan(0, (int)frame.Length)) ?? throw new IOException("Codex CLI 返回了空消息。"));
                skip = null;
                frame.SetLength(0);
                if (frame.Capacity > 4 * 1024 * 1024) frame.Capacity = 0;
                offset = newline + 1;
            }
        }
    }

    private async Task ReadLinesAsync(Stream output, CancellationToken ct)
    {
        try
        {
            await ReadFramesAsync(output, Dispatch, id =>
            {
                ConnectionDiagnostics.Record("codex", "oversize-result", TraceId);
                if (pending.TryGetValue(id, out var waiting)) waiting.TrySetException(new CodexHistoryPageTooLargeException());
            }, ct);
            throw new IOException("Codex CLI 已退出。");
        }
        catch (Exception ex)
        {
            foreach (var reply in pending.Values) reply.TrySetException(new IOException("Codex CLI 已断开。", ex));
            if (!ct.IsCancellationRequested)
            {
                ConnectionDiagnostics.Record(background ? "codex" : "codex-lite", "reader-failed", TraceId, error: ex);
                Faulted?.Invoke(ex.Message);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        socket.Abort();
        if (child is not null) await CodexAppServer.CloseChildAsync(child, stderr, reader ?? Task.CompletedTask);
        else if (reader is not null) await reader;
        socket.Dispose();
        lifetime.Dispose();
        writer.Dispose();
    }
}
