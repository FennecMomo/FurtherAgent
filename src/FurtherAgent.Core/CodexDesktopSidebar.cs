using System.Runtime.InteropServices;
using System.Text.Json;

namespace FurtherAgent.Core;

internal static class CodexDesktopSidebar
{
    private const string ProjectlessKey = "projectless-thread-ids";

    internal static HashSet<string> ReadProjectlessIds(string home)
    {
        // Desktop migrated these settings from JSON to SQLite. Prefer the live store.
        try
        {
            const string query = "SELECT value FROM settings WHERE scope='global' AND key='" + ProjectlessKey + "'";
            if (ReadValues(Path.Combine(home, ".codex-global-state.sqlite"), query)?.FirstOrDefault() is { } setting)
            {
                using var state = JsonDocument.Parse(setting);
                if (state.RootElement.ValueKind == JsonValueKind.Array) return ExtractIds(state.RootElement);
            }
        }
        catch (JsonException) { }

        try
        {
            using var file = new FileStream(Path.Combine(home, ".codex-global-state.json"), FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var state = JsonDocument.Parse(file);
            if (state.RootElement.ValueKind == JsonValueKind.Object && state.RootElement.TryGetProperty(ProjectlessKey, out var ids) &&
                ids.ValueKind == JsonValueKind.Array) return ExtractIds(ids);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    internal static HashSet<string> ReadInternalIds(string home)
    {
        // The compatibility index also contains older, compressed rollouts. The state catalog retains their sources.
        const string subagents = "SELECT id FROM threads WHERE source LIKE '{\"subagent\":%'";
        const string typed = subagents + " OR thread_source IN ('guardian_review', 'subagent')";
        string path = Path.Combine(home, "state_5.sqlite");
        var ids = new HashSet<string>(ReadValues(path, typed) ?? ReadValues(path, subagents) ?? [], StringComparer.OrdinalIgnoreCase);
        const string exec = " FROM threads WHERE source='exec'";
        ids.UnionWith(ReadValues(path, "SELECT id" + exec + " AND originator='codex_exec'") ?? []);

        // Backfilled rows may lack originator although their rollout still records it.
        const string rollouts = "SELECT rollout_path" + exec;
        foreach (string rollout in ReadValues(path, rollouts + " AND (originator IS NULL OR originator='')") ??
            ReadValues(path, rollouts) ?? [])
        {
            if (!Path.IsPathFullyQualified(rollout)) continue;
            string relative = Path.GetRelativePath(home, rollout);
            string directory = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (directory is not ("sessions" or "archived_sessions")) continue;
            if (CodexSessionCatalog.ReadRolloutMetadata(rollout) is { } metadata &&
                CodexSessionCatalog.IsHeadlessExec(metadata.Payload)) ids.Add(metadata.Id);
        }
        return ids;
    }

    private static HashSet<string> ExtractIds(JsonElement array)
    {
        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in array.EnumerateArray())
            if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } id) ids.Add(id);
        return ids;
    }

    private static List<string>? ReadValues(string path, string query)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;

        const int readOnly = 1, ok = 0, row = 100, done = 101;
        nint db = nint.Zero;
        try
        {
            if (sqlite3_open_v2(path, out db, readOnly, nint.Zero) != ok ||
                sqlite3_prepare_v2(db, query, -1, out nint statement, nint.Zero) != ok) return null;
            try
            {
                var values = new List<string>();
                int result;
                while ((result = sqlite3_step(statement)) == row)
                    if (Marshal.PtrToStringUTF8(sqlite3_column_text(statement, 0)) is { } value) values.Add(value);
                return result == done ? values : null;
            }
            finally { sqlite3_finalize(statement); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally { if (db != nint.Zero) sqlite3_close(db); }
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint database, int flags, nint vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(nint database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int length, out nint statement, nint tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(nint statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint sqlite3_column_text(nint statement, int column);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(nint statement);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(nint database);
}
