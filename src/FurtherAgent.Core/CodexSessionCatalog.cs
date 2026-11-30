using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

internal static class CodexSessionCatalog
{
    private const int MaxEntries = 300;
    // The native default only lists CLI and desktop sources. Keep other top-level sessions, including app-server creations.
    private static readonly string[] UserSources = ["cli", "vscode", "exec", "appServer", "unknown"];

    public static async Task<IReadOnlyList<SessionInfo>> ReadNativeAsync(ICodexMetadata server, CancellationToken ct)
    {
        var active = await ReadPagesAsync(server, archived: false, ct);
        // The previous index included archived conversations as well.
        var archived = await ReadPagesAsync(server, archived: true, ct);
        return active.Concat(archived).DistinctBy(session => session.Id)
            .OrderByDescending(session => session.SortTime).ThenBy(session => session.Id, StringComparer.Ordinal)
            .Take(MaxEntries).ToArray();
    }

    private static async Task<IReadOnlyList<SessionInfo>> ReadPagesAsync(ICodexMetadata server, bool archived, CancellationToken ct)
    {
        var sessions = new Dictionary<string, SessionInfo>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var result = await server.CallAsync("thread/list", new
            {
                archived, cursor, limit = 100, sortKey = "recency_at", modelProviders = Array.Empty<string>(),
                sourceKinds = UserSources, useStateDbOnly = true
            }, ct);
            if (result["data"] is not JsonArray rows) throw new IOException("Codex 返回了无效的会话列表。");
            foreach (var thread in rows.OfType<JsonObject>())
            {
                string? id = Text(thread["id"]);
                if (string.IsNullOrWhiteSpace(id) || IsInternal(thread)) continue;
                string? title = Text(thread["name"]);
                if (string.IsNullOrWhiteSpace(title)) title = SessionInfo.FormatListLabel(Text(thread["preview"]));
                sessions.TryAdd(id, new(id, title ?? "", (thread["recencyAt"] ?? thread["updatedAt"])?.ToString() ?? "", Text(thread["cwd"]) ?? ""));
            }
            cursor = Text(result["nextCursor"]);
        } while (sessions.Count < MaxEntries && !string.IsNullOrWhiteSpace(cursor) && cursors.Add(cursor));
        return sessions.Values.Take(MaxEntries).ToArray();
    }

    private static string? Text(JsonNode? value) => value is JsonValue text && text.TryGetValue<string>(out var result) ? result : null;

    private static bool IsInternal(JsonObject thread) =>
        (thread["source"] is JsonObject source && (source["subAgent"] is not null || source["subagent"] is not null)) ||
        (Text(thread["threadSource"] ?? thread["thread_source"]) is "guardian_review" or "subagent") ||
        !string.IsNullOrWhiteSpace(Text(thread["parentThreadId"]));

    public static IEnumerable<SessionInfo> Enrich(string home, IEnumerable<SessionInfo> sessions)
    {
        var result = sessions.ToDictionary(s => s.Id);
        string root = Path.Combine(home, "sessions");
        if (!Directory.Exists(root)) return result.Values;
        // Only metadata from this thread's own rollout, never a child review rollout.
        foreach (string path in Directory.EnumerateFiles(root, "rollout-*.jsonl", SearchOption.AllDirectories))
        {
            string name = Path.GetFileNameWithoutExtension(path);
            // Newer Codex rollouts can end with <thread-id>_<segment-id>.
            int idEnd = name.Length;
            if (idEnd >= 73 && name[^37] == '_' && Guid.TryParseExact(name.AsSpan(idEnd - 36), "D", out _))
                idEnd -= 37;
            if (idEnd < 36 || !result.TryGetValue(name[(idEnd - 36)..idEnd], out var session)) continue;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                // Metadata is the first JSONL record; never read the full long history.
                var chars = new char[65536]; int length = 0, value;
                while (length < chars.Length && (value = reader.Read()) >= 0 && value != '\n') chars[length++] = (char)value;
                var metadata = JsonNode.Parse(new string(chars, 0, length));
                if (metadata?["type"]?.ToString() != "session_meta" || metadata["payload"] is not JsonObject payload || Text(payload["id"]) != session.Id) continue;
                if (IsInternal(payload))
                { result.Remove(session.Id); continue; }
                string cwd = Text(payload["cwd"]) ?? session.Cwd;
                var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
                result[session.Id] = session with { Cwd = cwd, UpdatedAt = (modified > session.SortTime ? modified : session.SortTime).ToString("O") };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
        return result.Values;
    }
}
