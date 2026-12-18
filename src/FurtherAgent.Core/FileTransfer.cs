using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

public record RemoteFile(string Id, string Name, long Size, string Sha256 = "", string Version = "")
{ public string DisplayName => $"{(Id.StartsWith("inbox/", StringComparison.Ordinal) ? "上传文件" : "Agent 输出")} · {Name} · {Size:N0} bytes"; }
public record FileWorkspace(string Outbox, long MaxFileBytes, int ChunkBytes, List<RemoteFile> Files);
public record FileProgress(long Completed, long Total);

// Host-owned filesystem boundary. Clients address only files inside a hashed session workspace.
public sealed class FileTransferStore : IDisposable
{
    internal const string OutputInstruction = "本客户端支持接收图片和文件。用户上传的图片可使用 vision_analyze 等可用图像工具查看，不要仅因 HTTP 入口而声称无法收发附件。生成的图片和文件必须实际写入下列输出目录顶层；只给出其他路径、MEDIA 标记或 Markdown 链接不会交付文件。请使用普通文件，不使用符号链接，每文件最多 100 MiB，并在回复中告知文件名。图片在回复相应位置使用 ![图片说明](attachment:文件名)，其他文件使用 [文件名](attachment:文件名)。输出目录：\n";
    public const long MaxFileBytes = 100L * 1024 * 1024;
    public const int ChunkBytes = 128 * 1024;
    public const int MaxAttachments = 20;
    private const int MaxWorkspaceFiles = 200;
    private const long MaxWorkspaceBytes = 1024L * 1024 * 1024;
    private readonly string root;
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string, Upload> uploads = [];
    private readonly Dictionary<string, FileThumbnail> thumbnails = [];
    private sealed record Upload(string Session, string Name, long Size, string Hash, string Part, string Target)
    { public DateTime UpdatedAt { get; set; } = DateTime.UtcNow; }
    public FileTransferStore(string? root = null)
    {
        this.root = Path.GetFullPath(root ?? Environment.GetEnvironmentVariable("FURTHERAGENT_FILES_ROOT") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FurtherAgent", "files"));
        if (this.root.TrimEnd(Path.DirectorySeparatorChar) == Path.GetPathRoot(this.root)?.TrimEnd(Path.DirectorySeparatorChar))
            throw new ArgumentException("请为文件传输指定专用目录，不能使用磁盘根目录。");
        bool existing = Directory.Exists(this.root);
        Directory.CreateDirectory(this.root); NoLink(this.root);
        if (!existing && !OperatingSystem.IsWindows()) File.SetUnixFileMode(this.root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    private static void NoLink(string path)
    { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("文件传输不允许符号链接或重解析点。"); }
    private string Workspace(string session)
    {
        if (string.IsNullOrWhiteSpace(session) || session.Length > 512) throw new ArgumentException("无效会话。");
        NoLink(root);
        string dir = Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session))).ToLowerInvariant());
        Directory.CreateDirectory(dir); NoLink(dir);
        foreach (var name in new[] { "inbox", "outbox" }) { string child = Path.Combine(dir, name); Directory.CreateDirectory(child); NoLink(child); }
        // Only our abandoned staging files; completed files are retained until the operator removes them.
        foreach (var path in Directory.EnumerateFiles(dir, "*.part").Take(100))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) &&
                File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1) && !uploads.Values.Any(u => u.Part == path))
            {
                try { NoLink(path); File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Retry on a later visit. */ }
            }
        return dir;
    }
    private static bool HasUploadPrefix(string name) => name.Length > 34 && name[32..34] == "__" &&
        Guid.TryParseExact(name[..32], "N", out _);
    private static string FileName(string name, bool uploaded = false)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > (uploaded && HasUploadPrefix(name) ? 214 : 180) || name is "." or ".." || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny("/\\:*?\"<>|".ToCharArray()) >= 0 || name.Any(char.IsControl)) throw new ArgumentException("文件名无效。");
        return name;
    }
    private string Resolve(string session, string id)
    {
        var parts = id.Split('/');
        if (parts.Length != 2 || parts[0] is not ("inbox" or "outbox")) throw new ArgumentException("无效文件 ID。");
        return ValidateReadableFile(Path.Combine(Workspace(session), parts[0], FileName(parts[1], parts[0] == "inbox")));
    }
    private static string ValidateReadableFile(string path)
    {
        NoLink(path);
        if (new FileInfo(path).Length > MaxFileBytes) throw new IOException("文件超过 100 MiB 上限。");
        return path;
    }
    public FileWorkspace List(string session)
    {
        gate.Wait();
        try { return ListCore(session); } finally { gate.Release(); }
    }
    private FileWorkspace ListCore(string session)
    {
        string dir = Workspace(session);
        var files = new List<RemoteFile>();
        int scanned = 0;
        foreach (string area in new[] { "inbox", "outbox" })
            foreach (var path in Directory.EnumerateFiles(Path.Combine(dir, area)))
            {
                if (++scanned > MaxWorkspaceFiles * 2) throw new IOException("会话目录条目过多，请在接入端清理后重试。");
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxFileBytes) continue;
                files.Add(new(area + "/" + info.Name, area == "inbox" && HasUploadPrefix(info.Name) ? info.Name[34..] : info.Name, info.Length, Version: VersionOf(info)));
                if (files.Count > MaxWorkspaceFiles) throw new IOException("会话文件过多，请在接入端清理后重试。");
            }
        return new(Path.Combine(dir, "outbox"), MaxFileBytes, ChunkBytes, files);
    }
    internal static string VersionOf(FileInfo info) => info.Length + "-" + info.LastWriteTimeUtc.Ticks;

    private static async Task<string> Hash(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkBytes, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }
    public Task<JsonNode> HandleAsync(string method, JsonNode args, CancellationToken ct) => HandleAsync(method, args, null, ct);

    internal async Task<JsonNode> HandleAsync(string method, JsonNode args, ChatImageFiles? chatImages, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await HandleCoreAsync(method, args, chatImages, ct); }
        finally { gate.Release(); }
    }
    private async Task<JsonNode> HandleCoreAsync(string method, JsonNode args, ChatImageFiles? chatImages, CancellationToken ct)
    {
        foreach (var stale in uploads.Where(p => p.Value.UpdatedAt < DateTime.UtcNow.AddHours(-1)).ToArray())
        {
            uploads.Remove(stale.Key);
            try { _ = Workspace(stale.Value.Session); NoLink(stale.Value.Part); File.Delete(stale.Value.Part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Already removed or busy. */ }
        }
        string session = args["session"]?.ToString() ?? throw new ArgumentException("缺少会话。");
        if (method == "files/list") return Json.Node(ListCore(session));
        if (method == "files/begin")
        {
            string name = FileName(args["name"]!.ToString()); long size = args["size"]!.GetValue<long>(); string hash = args["sha256"]!.ToString();
            if (size < 0 || size > MaxFileBytes || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new ArgumentException("文件大小或 SHA256 无效。");
            if (uploads.Count >= 8) throw new IOException("同时上传的文件过多，请等待其他上传完成后再试。");
            var workspace = ListCore(session);
            var reserved = uploads.Values.Where(u => u.Session == session).ToArray();
            if (workspace.Files.Count + reserved.Length >= MaxWorkspaceFiles ||
                workspace.Files.Sum(f => f.Size) + reserved.Sum(u => u.Size) + size > MaxWorkspaceBytes)
                throw new IOException("会话文件额度已满（最多 200 个 / 1 GiB），请在接入端清理。");
            string id = Guid.NewGuid().ToString("N"), dir = Workspace(session), target = Path.Combine(dir, "inbox", id + "__" + name), part = Path.Combine(dir, id + ".part");
            using (new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            uploads.Add(id, new(session, name, size, hash, part, target));
            return Json.Node(new { id, chunkBytes = ChunkBytes });
        }
        if (method is "files/chunk" or "files/commit" or "files/abort")
        {
            string id = args["id"]!.ToString();
            if (!uploads.TryGetValue(id, out var upload) || upload.Session != session) throw new IOException("上传不存在或不属于此会话。");
            upload.UpdatedAt = DateTime.UtcNow;
            if (method == "files/abort")
            {
                uploads.Remove(id);
                _ = Workspace(session);
                if (File.Exists(upload.Part)) { NoLink(upload.Part); File.Delete(upload.Part); }
                return Json.Node(new { ok = true });
            }
            _ = Workspace(session); NoLink(upload.Part);
            if (method == "files/chunk")
            {
                string encoded = args["data"]!.ToString();
                if (encoded.Length > (ChunkBytes + 2) / 3 * 4) throw new IOException("文件分块过大。");
                byte[] bytes = Convert.FromBase64String(encoded); long offset = args["offset"]!.GetValue<long>();
                await using var stream = new FileStream(upload.Part, FileMode.Open, FileAccess.Write, FileShare.None, ChunkBytes, true);
                if (bytes.Length == 0 || bytes.Length > ChunkBytes || offset != stream.Length || offset > upload.Size - bytes.Length) throw new IOException("文件分块偏移或大小不匹配。");
                stream.Position = offset; await stream.WriteAsync(bytes, ct); return Json.Node(new { offset = stream.Position });
            }
            if (new FileInfo(upload.Part).Length != upload.Size || !string.Equals(await Hash(upload.Part, ct), upload.Hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("文件长度或 SHA256 校验失败，未交付给 Agent。");
            // Agent output may have grown while the upload was in flight.
            var current = ListCore(session);
            if (current.Files.Count >= MaxWorkspaceFiles || current.Files.Sum(f => f.Size) + upload.Size > MaxWorkspaceBytes)
                throw new IOException("上传期间会话文件额度已满，请清理文件后重试。");
            ct.ThrowIfCancellationRequested();
            File.Move(upload.Part, upload.Target, false); uploads.Remove(id);
            return Json.Node(new RemoteFile("inbox/" + Path.GetFileName(upload.Target), upload.Name, upload.Size, upload.Hash));
        }
        string fileId = args["id"]!.ToString();
        bool projectedFile = ((method is "files/thumbnail" or "files/stat" or "files/read") && fileId.StartsWith(ChatImageFiles.Prefix, StringComparison.Ordinal)) ||
            ((method is "files/stat" or "files/read") && fileId.StartsWith(ChatFilePreview.AttachmentPrefix, StringComparison.Ordinal));
        string file = projectedFile
            ? ValidateReadableFile(chatImages?.Resolve(session, fileId) ?? throw new IOException("该文件不属于当前会话或已不可用。"))
            : Resolve(session, fileId);
        if (method == "files/thumbnail")
        {
            string version = VersionOf(new FileInfo(file));
            string cacheKey = file + "|" + version;
            if (!thumbnails.TryGetValue(cacheKey, out var thumbnail))
            {
                thumbnail = ImageThumbnail.Create(file, version);
                if (thumbnails.Count >= 32) thumbnails.Clear();
                thumbnails[cacheKey] = thumbnail;
            }
            return Json.Node(thumbnail);
        }
        if (method == "files/stat")
        {
            var info = new FileInfo(file);
            long size = info.Length;
            string version = VersionOf(info), hash = await Hash(file, ct);
            info.Refresh();
            if (VersionOf(info) != version) throw new IOException("文件已变化，请重新下载。");
            return Json.Node(new RemoteFile(fileId, info.Name, size, hash, version));
        }
        if (method == "files/read")
        {
            long offset = args["offset"]!.GetValue<long>(); int count = args["count"]!.GetValue<int>();
            if (offset < 0 || count < 1 || count > ChunkBytes) throw new ArgumentException("读取范围无效。");
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkBytes, true);
            if (offset > stream.Length) throw new IOException("文件已变化，请重新下载。");
            stream.Position = offset; byte[] bytes = new byte[Math.Min(count, stream.Length - offset)];
            await stream.ReadExactlyAsync(bytes, ct); return Json.Node(new { data = Convert.ToBase64String(bytes) });
        }
        throw new IOException("未知文件操作。");
    }
    public async Task<string> ComposeMessageAsync(string session, string text, IEnumerable<string> ids, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return ComposeMessage(session, text, ids); }
        finally { gate.Release(); }
    }
    private string ComposeMessage(string session, string text, IEnumerable<string> ids)
    {
        var requested = ids.Take(MaxAttachments + 1).ToArray();
        if (requested.Length > MaxAttachments) throw new ArgumentException($"每条消息最多附加 {MaxAttachments} 个文件。");
        var paths = requested.Select(id => Resolve(session, id)).ToArray();
        return paths.Length == 0 ? text : text + ChatPresentation.UploadFooter +
            string.Join("\n", paths.Select(p => Json.Node(p).ToJsonString()));
    }
    public void Dispose()
    { foreach (var item in uploads.Values) { try { NoLink(item.Part); File.Delete(item.Part); } catch { } } uploads.Clear(); }
}

// Shared by WPF and CLI: transfer, integrity checks, cancellation and attachment submission.
public sealed class FileTransferClient(RpcPeer peer)
{
    public async Task<FileThumbnail> ThumbnailAsync(string session, string id, CancellationToken ct = default) =>
        Json.Read<FileThumbnail>(await peer.CallAsync("files/thumbnail", new { session, id }, ct));
    public async Task<FileThumbnail> SaveThumbnailAsync(string session, string id, string path, CancellationToken ct = default)
    {
        var result = await ThumbnailAsync(session, id, ct);
        if (result.Data.Length > (ImageThumbnail.MaxEncodedBytes + 2) / 3 * 4) throw new IOException("缩略图数据超过限制。");
        var bytes = Convert.FromBase64String(result.Data);
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await target.WriteAsync(bytes, ct); return result;
    }
    public async Task<FileWorkspace> ListAsync(string session, CancellationToken ct = default) =>
        Json.Read<FileWorkspace>(await peer.CallAsync("files/list", new { session }, ct));
    public async Task<RemoteFile> UploadAsync(string session, string path, IProgress<FileProgress>? progress = null, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileTransferStore.ChunkBytes, true);
        if (stream.Length > FileTransferStore.MaxFileBytes) throw new IOException("文件超过 100 MiB 上限。");
        long size = stream.Length; string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)); stream.Position = 0;
        var start = await peer.CallAsync("files/begin", new { session, name = Path.GetFileName(path), size, sha256 = hash }, ct);
        string id = start!["id"]!.ToString();
        try
        {
            byte[] buffer = new byte[FileTransferStore.ChunkBytes]; long offset = 0; int count;
            while ((count = await stream.ReadAsync(buffer, ct)) > 0)
            {
                await peer.CallAsync("files/chunk", new { session, id, offset, data = Convert.ToBase64String(buffer, 0, count) }, ct);
                offset += count; progress?.Report(new(offset, size));
            }
            var file = Json.Read<RemoteFile>(await peer.CallAsync("files/commit", new { session, id }, ct));
            if (file.Size != size || file.Name != Path.GetFileName(path) || file.Id != "inbox/" + id + "__" + file.Name ||
                !string.Equals(file.Sha256, hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("上传回执与所选文件不一致，未加入待发送附件。");
            return file;
        }
        catch
        {
            try { using var abort = new CancellationTokenSource(TimeSpan.FromSeconds(2)); await peer.CallAsync("files/abort", new { session, id }, abort.Token); } catch { }
            throw;
        }
    }
    public Task<RemoteFile> DownloadAsync(string session, string id, string destination, IProgress<FileProgress>? progress = null, CancellationToken ct = default)
        => DownloadCoreAsync(session, id, destination, progress, null, ct);

    public Task<RemoteFile> DownloadAsync(string session, RemoteFile expected, string destination,
        IProgress<FileProgress>? progress = null, CancellationToken ct = default)
        => DownloadCoreAsync(session, expected.Id, destination, progress, expected, ct);
    public Task<RemoteFile> DownloadPreviewAsync(string session, RemoteFile expected, string destination,
        IProgress<FileProgress>? progress = null, CancellationToken ct = default)
        => DownloadAsync(session, expected, destination, progress, ct);

    internal Task<RemoteFile> DownloadDirectImageAsync(string session, RemoteFile expected, string destination, CancellationToken ct)
        => DownloadCoreAsync(session, expected.Id, destination, null, expected, ct, directOnly: true);

    private async Task<RemoteFile> DownloadCoreAsync(string session, string id, string destination, IProgress<FileProgress>? progress,
        RemoteFile? expected, CancellationToken ct, bool directOnly = false)
    {
        Task<JsonNode?> CallAsync(string method, object args) => directOnly
            ? peer.CallDirectAsync(method, args, ct) : peer.CallAsync(method, args, ct);
        string target = Path.GetFullPath(destination);
        if (File.Exists(target)) throw new IOException("目标文件已存在，请选择新名称。");
        var info = Json.Read<RemoteFile>(await CallAsync("files/stat", new { session, id }));
        if (info.Id != id || info.Size < 0 || info.Size > FileTransferStore.MaxFileBytes ||
            info.Sha256 is not { Length: 64 } || !info.Sha256.All(Uri.IsHexDigit)) throw new IOException("远端文件信息无效。");
        if (expected is not null)
        {
            string version = info.Version;
            if (expected.Version.Length > 0 && version.Length == 0)
            {
                // Older hosts provide the current version in files/list only.
                var workspace = Json.Read<FileWorkspace>(await CallAsync("files/list", new { session }));
                version = workspace.Files.FirstOrDefault(file => file.Id == id && file.Size == info.Size)?.Version ?? "";
            }
            if (info.Size != expected.Size ||
                expected.Version.Length > 0 && version != expected.Version ||
                expected.Sha256.Length > 0 && !string.Equals(info.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("文件已变化，请刷新文件列表后重新选择。");
        }
        // Keep the staging name short even if the selected filename is near
        // the filesystem component limit (including UTF-8 names on Android).
        string part = Path.Combine(Path.GetDirectoryName(target)!, ".fa-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await using (var stream = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileTransferStore.ChunkBytes, true))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); long offset = 0;
                while (offset < info.Size)
                {
                    var chunk = await CallAsync("files/read", new { session, id, offset, count = (int)Math.Min(FileTransferStore.ChunkBytes, info.Size - offset) });
                    string data = chunk!["data"]!.ToString();
                    if (data.Length > (FileTransferStore.ChunkBytes + 2) / 3 * 4) throw new IOException("远端分块过大。");
                    byte[] bytes = Convert.FromBase64String(data);
                    if (bytes.Length == 0 || bytes.Length > Math.Min(FileTransferStore.ChunkBytes, info.Size - offset)) throw new IOException("远端文件已变化或分块无效。");
                    await stream.WriteAsync(bytes, ct); hash.AppendData(bytes); offset += bytes.Length; progress?.Report(new(offset, info.Size));
                }
                if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), info.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("下载 SHA256 校验失败，文件未交付。");
            }
            ct.ThrowIfCancellationRequested();
            File.Move(part, target, false); return info;
        }
        finally { if (File.Exists(part)) File.Delete(part); }
    }
    public async Task SendAsync(string session, string text, IEnumerable<string> fileIds, CancellationToken ct = default,
        TimeSpan? responseTimeout = null, string delivery = "auto") =>
        await peer.CallAsync("send-files", new { session, text, files = fileIds.ToArray(), delivery }, ct, responseTimeout);
}
