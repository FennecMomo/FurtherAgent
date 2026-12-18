using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FurtherAgent.Core;

namespace FurtherAgent.Mobile;

public sealed class HistoryCache(string directory)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private const int MaxEntryBytes = 2 * 1024 * 1024;
    private const long MaxCacheBytes = 64L * 1024 * 1024;
    private static bool Owned(string name, bool includeStaging = false) =>
        name.Length > 64 && (name[64..] == ".json" || includeStaging && name[64..] == ".json.tmp") &&
        name[..64].All(Uri.IsHexDigit);
    private string PathFor(string key) => Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    private static string PageKey(string scope, string id, string revision, int end) => $"page\n{scope}\n{id}\n{revision}\n{end}";
    public async Task<HistoryPage?> ReadPageAsync(string scope, string id, string revision, int end)
    {
        var page = await ReadAsync<HistoryPage>(PageKey(scope, id, revision, end));
        return page is { Messages: not null } && page.Session == id && page.Revision == revision &&
            page.Start >= 0 && page.Start < end && page.End == end && page.Total >= end &&
            page.Messages.Count == end - page.Start ? page : null;
    }
    public Task SavePageAsync(string scope, HistoryPage page) => WriteAsync(PageKey(scope, page.Session, page.Revision, page.End), page);
    public async Task<SessionView?> ReadLatestAsync(string scope, string id)
    {
        var view = await ReadAsync<SessionView>($"latest\n{scope}\n{id}");
        return view is { Messages: not null, Cwd: not null, Title: not null } && view.Id == id
            ? ReadOnlySnapshot(view) : null;
    }
    // A cached preview cannot authorize actions. Pages are fetched strictly
    // before History.Start, so never duplicate the live tail under a page key.
    private static SessionView ReadOnlySnapshot(SessionView view) =>
        view with { CanSend = false, CanStop = false, CanConfigure = false, Prompts = [] };
    public Task SaveLatestAsync(string scope, SessionView view) =>
        WriteAsync($"latest\n{scope}\n{view.Id}", ReadOnlySnapshot(view));
    private async Task<T?> ReadAsync<T>(string key)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            string path = PathFor(key);
            if (!File.Exists(path) || new FileInfo(path).Length > MaxEntryBytes) return default;
            return JsonSerializer.Deserialize<T>(await File.ReadAllBytesAsync(path).ConfigureAwait(false), Json.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return default; }
        finally { gate.Release(); }
    }
    private async Task WriteAsync<T>(string key, T value)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(directory);
            byte[] bytes = await Task.Run(() => JsonSerializer.SerializeToUtf8Bytes(value, Json.Options)).ConfigureAwait(false);
            string path = PathFor(key), temp = path + ".tmp";
            if (bytes.Length > MaxEntryBytes) { File.Delete(path); return; }
            await File.WriteAllBytesAsync(temp, bytes).ConfigureAwait(false); File.Move(temp, path, true);
            var files = new DirectoryInfo(directory).EnumerateFiles("*.json").Where(f => Owned(f.Name))
                .OrderBy(f => f.LastWriteTimeUtc).ToArray();
            long total = files.Sum(f => f.Length);
            foreach (var file in files) { if (total <= MaxCacheBytes) break; total -= file.Length; file.Delete(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* Cache failure cannot break chat. */ }
        finally { gate.Release(); }
    }
    public async Task ClearAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(directory)) return;
            await Task.Run(() =>
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.json*"))
                    if (Owned(Path.GetFileName(file), includeStaging: true)) File.Delete(file);
            }).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
}
