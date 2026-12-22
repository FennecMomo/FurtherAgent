using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace FurtherAgent.Core;

// The host can be loaded into an unattended PowerShell process. Keep a bounded,
// local trace independent of stdout. Only fixed event names, process-local counters
// and exception types/codes are allowed here, never exception messages or payloads.
internal static class ConnectionDiagnostics
{
    private static int next;
    private static readonly Channel<string> Lines = Channel.CreateBounded<string>(
        new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private static readonly Task Writer = Task.Run(WriteAsync);
    internal static int NewId() => Interlocked.Increment(ref next);

    internal static void Record(string component, string reason, int connection = 0, long started = 0,
        Exception? error = null, long? bytes = null, int? count = null)
    {
        var cause = error?.GetBaseException();
        Lines.Writer.TryWrite(JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.UtcNow, component, reason, connection,
            elapsedMs = started == 0 ? (long?)null : Environment.TickCount64 - started,
            exception = error?.GetType().Name, cause = cause?.GetType().Name,
            code = cause switch
            {
                SocketException s => s.SocketErrorCode.ToString(),
                WebSocketException w => w.WebSocketErrorCode.ToString(),
                HttpRequestException h => h.StatusCode?.ToString() ?? h.HttpRequestError.ToString(),
                _ => null
            },
            bytes, count
        }));
    }

    private static async Task WriteAsync()
    {
        try
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FurtherAgent", "Diagnostics");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, $"connection-{Environment.ProcessId}.jsonl");
            foreach (var old in new DirectoryInfo(folder).EnumerateFiles("connection-*.jsonl*")
                .Where(f => System.Text.RegularExpressions.Regex.IsMatch(f.Name, @"^connection-[0-9]+\.jsonl(\.old)?$"))
                .OrderByDescending(f => f.LastWriteTimeUtc).Skip(30))
                if (old.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                    try { old.Delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            await foreach (var line in Lines.Reader.ReadAllAsync())
            {
                try
                {
                    if (new FileInfo(path) is { Exists: true, Length: >= 512 * 1024 })
                        File.Move(path, path + ".old", true);
                    await File.AppendAllTextAsync(path, line + Environment.NewLine);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* Diagnosis must never block a connection. */ }
    }
}
