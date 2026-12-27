using System.Text.Json;
using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

internal static class CodexSavedSession
{
    // An unloaded reader can report "interrupted" without completedAt even while
    // another process is executing the turn. Only consult that exact turn's events.
    internal sealed class Lifecycle
    {
        private string? lastPath, lastTurn, status;
        private long scanned;

        internal string? Read(JsonObject thread, string turnId)
        {
            string path = CodexDesktopAdapter.Text(thread["path"]);
            if (turnId.Length == 0 || !Path.IsPathFullyQualified(path) ||
                !path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(path).StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) ||
                CodexSessionCatalog.ReadRolloutMetadata(path)?.Id != CodexDesktopAdapter.Text(thread["id"])) return null;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long end = file.Length;
                if (path != lastPath || turnId != lastTurn || end < scanned)
                {
                    lastPath = path; lastTurn = turnId; status = null; scanned = 0;
                }
                if (end == scanned) return status;
                // A single tool can append MiBs after task_started. Scan bounded
                // blocks backwards once, then only the newly appended complete lines.
                const int block = 128 * 1024;
                long stop = Math.Max(scanned, end - 64 * 1024 * 1024);
                var bytes = new byte[Math.Min(end, block * 2)];
                long next = scanned;
                for (long position = end; position > stop; position -= block)
                {
                    long offset = Math.Max(stop, position - block);
                    int length = (int)Math.Min(bytes.Length, end - offset);
                    file.Position = offset;
                    file.ReadExactly(bytes.AsSpan(0, length));
                    var tail = bytes.AsSpan(0, length);
                    int newline = tail.LastIndexOf((byte)'\n');
                    if (newline < 0) continue;
                    next = Math.Max(next, offset + newline + 1);
                    tail = tail[..newline];
                    while (!tail.IsEmpty)
                    {
                        int start = tail.LastIndexOf((byte)'\n') + 1;
                        var line = tail[start..];
                        tail = tail[..Math.Max(0, start - 1)];
                        if (line.IndexOf("event_msg"u8) < 0 || line.IndexOf("turn_id"u8) < 0) continue;
                        try
                        {
                            var entry = JsonNode.Parse(line);
                            if (entry?["type"]?.ToString() != "event_msg" || entry["payload"] is not JsonObject payload ||
                                payload["turn_id"]?.ToString() != turnId) continue;
                            string? state = payload["type"]?.ToString() switch
                            {
                                "task_started" or "turn_started" => "active",
                                "task_complete" or "turn_completed" => "idle",
                                "turn_aborted" => "interrupted",
                                _ => null
                            };
                            if (state is null) continue;
                            scanned = next;
                            return status = state;
                        }
                        catch (JsonException) { /* Partial first line in the block. */ }
                    }
                }
                scanned = next;
                return status;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            return null;
        }
    }

    internal static async Task<SessionView> ReadAsync(ICodexMetadata server, string id, CancellationToken ct)
        => ToView(await ReadThreadAsync(server, id, ct)) with { Id = id };

    internal static async Task<JsonObject> ReadThreadAsync(ICodexMetadata server, string id, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var expected)) throw new ArgumentException("会话 ID 无效。", nameof(id));
        string threadId = expected.ToString("D");
        JsonNode result;
        try
        {
            result = await server.CallAsync("thread/read", new { threadId, includeTurns = true }, ct);
        }
        catch (IOException ex) when (ex.Message.Contains("is not materialized yet", StringComparison.Ordinal) &&
            ex.Message.Contains("includeTurns is unavailable before first user message", StringComparison.Ordinal))
        {
            // The runtime may know a newly created thread before its first saved turn.
            result = await server.CallAsync("thread/read", new { threadId, includeTurns = false }, ct);
        }

        return ValidateThread(result, expected);
    }

    internal static async Task<JsonObject> ReadMetadataAsync(ICodexMetadata server, string id, CancellationToken ct)
    {
        var expected = Guid.Parse(id);
        var result = await server.CallAsync("thread/read", new { threadId = expected.ToString("D"), includeTurns = false }, ct);
        return ValidateThread(result, expected);
    }

    private static JsonObject ValidateThread(JsonNode result, Guid expected)
    {
        if (result["thread"] is not JsonObject thread ||
            !Guid.TryParse(CodexDesktopAdapter.Text(thread["id"]), out var actual) || actual != expected)
            throw new IOException("Codex 返回的会话与所选会话不一致。");

        return thread;
    }

    internal static SessionView ToView(JsonNode thread, IReadOnlyDictionary<string, List<ChatEntry>>? projected = null)
    {
        string title = CodexDesktopAdapter.Text(thread["name"]);
        if (string.IsNullOrWhiteSpace(title)) title = CodexDesktopAdapter.Text(thread["preview"]);
        if (string.IsNullOrWhiteSpace(title)) title = "Codex 会话";

        // The same Codex item types are used by history reads and desktop snapshots.
        var view = CodexDesktopAdapter.ToView(thread, projected);
        return view with
        {
            Title = title,
            Status = "readOnly",
            TurnId = null,
            Prompts = [],
            StatusDetail = "已读取 Codex 保存的会话历史。此会话可在 FurtherAgent 查看，操作请在 Codex 桌面完成。",
            CanSend = false,
            CanSteer = false,
            CanConfigure = false,
            CanStop = false
        };
    }
}
