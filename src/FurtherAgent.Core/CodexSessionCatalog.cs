using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

internal static class CodexSessionCatalog
{
    private const int MaxEntries = 300;
    // Exec is also used by desktop sessions, so distinguish headless runs by originator.
    private static readonly string[] UserSources = ["cli", "vscode", "exec", "appServer", "unknown"];

    public static async Task<IReadOnlyList<SessionInfo>> ReadNativeAsync(ICodexMetadata server, IReadOnlySet<string> internalIds, CancellationToken ct)
    {
        var active = await ReadPagesAsync(server, internalIds, archived: false, ct);
        // The previous index included archived conversations as well.
        var archived = await ReadPagesAsync(server, internalIds, archived: true, ct);
        return active.Concat(archived).DistinctBy(session => session.Id)
            .OrderByDescending(session => session.SortTime).ThenBy(session => session.Id, StringComparer.Ordinal)
            .Take(MaxEntries).ToArray();
    }

    // thread/list omits even named empty threads until the first user message.
    // Verify our own creation receipts against the current profile. Never use a
    // receipt alone to resurrect deleted sessions or bypass source filtering.
    internal static async Task<IReadOnlyList<SessionInfo>> IncludeEmptyAsync(ICodexMetadata server, string home,
        IReadOnlyList<SessionInfo> sessions, IReadOnlySet<string> internalIds, CancellationToken ct)
    {
        var directory = new DirectoryInfo(Path.Combine(home, "furtheragent", "create-requests"));
        if (!directory.Exists) return sessions;
        var known = sessions.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extra = new List<SessionInfo>();
        foreach (var file in directory.EnumerateFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Take(32))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _)) continue;
            try
            {
                if (file.Length > 64 * 1024 || file.LinkTarget is not null) continue;
                var receipt = JsonNode.Parse(await File.ReadAllTextAsync(file.FullName, ct));
                if (Text(receipt?["threadId"]) is not { } id || !Guid.TryParseExact(id, "D", out _) ||
                    !known.Add(id) || internalIds.Contains(id) || Text(receipt?["cwd"]) is not { } cwd) continue;
                var thread = await CodexSavedSession.ReadMetadataAsync(server, id, ct);
                if (IsInternal(thread) || !string.IsNullOrEmpty(Text(thread["preview"])) ||
                    Text(thread["cwd"]) is not { } path || !CodexWorkspaces.SamePath(path, cwd) ||
                    Text(thread["name"]) is not { Length: > 0 } title) continue;
                extra.Add(new(id, title, (thread["recencyAt"] ?? thread["updatedAt"])?.ToString() ?? "", path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
            { /* An incomplete receipt or missing thread does not invalidate the native list. */ }
        }
        return extra.Count == 0 ? sessions : sessions.Concat(extra).OrderByDescending(s => s.SortTime)
            .ThenBy(s => s.Id).Take(MaxEntries).ToArray();
    }

    private static async Task<IReadOnlyList<SessionInfo>> ReadPagesAsync(ICodexMetadata server, IReadOnlySet<string> internalIds, bool archived, CancellationToken ct)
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
                if (string.IsNullOrWhiteSpace(id) || internalIds.Contains(id) || IsInternal(thread)) continue;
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
        !string.IsNullOrWhiteSpace(Text(thread["parentThreadId"])) || IsHeadlessExec(thread);

    internal static bool IsHeadlessExec(JsonObject metadata) =>
        Text(metadata["source"]) == "exec" && Text(metadata["originator"]) == "codex_exec";

    internal static (string Id, JsonObject Payload)? ReadRolloutMetadata(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var chars = new char[65536]; int length = 0, value;
            while (length < chars.Length && (value = reader.Read()) >= 0 && value != '\n') chars[length++] = (char)value;
            if (JsonNode.Parse(new string(chars, 0, length)) is JsonObject metadata &&
                Text(metadata["type"]) == "session_meta" && metadata["payload"] is JsonObject payload &&
                Text(payload["id"]) is { Length: > 0 } id)
                return (id, payload);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return null;
    }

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
            if (ReadRolloutMetadata(path) is not { } metadata || metadata.Id != session.Id) continue;
            if (IsInternal(metadata.Payload))
            { result.Remove(session.Id); continue; }
            try
            {
                string cwd = Text(metadata.Payload["cwd"]) ?? session.Cwd;
                var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
                result[session.Id] = session with { Cwd = cwd, UpdatedAt = (modified > session.SortTime ? modified : session.SortTime).ToString("O") };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return result.Values;
    }
}
