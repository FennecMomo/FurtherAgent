using System.Text.Json;
using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// Only the current thread of each workspace is addressable. Never enumerate Desktop threads.
internal sealed class CodexLiteCatalog(string home)
{
    private readonly string index = Path.Combine(home, "lite-sessions.json");
    private sealed record Slot(string Request, SessionInfo Session);
    private Slot[] Read() => File.Exists(index)
        ? JsonSerializer.Deserialize<Slot[]>(File.ReadAllText(index), Json.Options) ?? throw new IOException("Lite 会话索引无效。")
        : [];

    public SessionInfo[] Sessions() => Read().Select(x => x.Session).ToArray();
    public SessionInfo? FindRequest(string id, string cwd) => Read().FirstOrDefault(s =>
        s.Request == id && CodexWorkspaces.SamePath(s.Session.Cwd, cwd))?.Session;

    public WorkspaceInfo[] Workspaces()
    {
        var paths = Sessions().Select(s => new WorkspaceInfo(s.Id, s.Title, s.Cwd)).ToList();
        // Only import folder suggestions, even when the normal Codex UI is closed.
        var state = Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"), ".codex-global-state.json");
        try
        {
            if (File.Exists(state) && JsonNode.Parse(File.ReadAllText(state))?["local-projects"] is JsonObject projects)
                foreach (var (id, item) in projects)
                    if (item is JsonObject project && project["rootPaths"] is JsonArray roots)
                        foreach (var root in roots)
                            if (root?.ToString() is { Length: > 0 } path && Directory.Exists(path))
                                paths.Add(new(id, project["name"]?.ToString() ?? Path.GetFileName(path), path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return paths.DistinctBy(x => x.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
    }

    public async Task<SessionInfo> OpenAsync(string request, string cwd, bool reset, CancellationToken ct)
    {
        cwd = CodexWorkspaces.DirectoryPath(cwd);
        await using var held = new FileStream(index + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var slots = Read();
        var current = slots.FirstOrDefault(s => CodexWorkspaces.SamePath(s.Session.Cwd, cwd));
        if (current is not null && (!reset || current.Request == request)) return current.Session;
        if (reset)
        {
            if (!Guid.TryParseExact(request, "N", out _)) throw new ArgumentException("新会话请求 ID 无效。");
            // Retrying a delayed reset after a newer one must never reactivate a retired conversation.
            var marker = Path.Combine(home, "furtheragent", "create-requests", request + ".previous");
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            string previous = current?.Session.Id ?? "";
            if (File.Exists(marker))
            {
                if (await File.ReadAllTextAsync(marker, ct) != previous)
                    throw new IOException("此工作区已切换对话，请重新选择工作区。");
            }
            else
            {
                // Requests made before predecessor markers were introduced
                // may already refer to a different, retired thread.
                if (File.Exists(Path.ChangeExtension(marker, ".json")))
                    throw new IOException("此新建请求已使用，请重新选择工作区。");
                await File.WriteAllTextAsync(marker + ".tmp", previous, ct);
                File.Move(marker + ".tmp", marker);
            }
        }
        string title = Path.GetFileName(cwd);
        var created = await new CodexWorkspaces(home).CreateAsync(request, title.Length == 0 ? cwd : title, cwd, ct);
        var next = slots.Where(x => x != current).Prepend(new Slot(request, created));
        await File.WriteAllTextAsync(index + ".tmp", JsonSerializer.Serialize(next, Json.Options), CancellationToken.None);
        File.Move(index + ".tmp", index, true);
        return created;
    }
}
