using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace FurtherAgent.Core;

// Only the installed Windows Lite profile opts in. Desktop owns token rotation.
// Never write to its file, share a file handle for writing, or log credentials.
internal static class CodexLiteLogin
{
    private static readonly object Gate = new();
    private static readonly string LiteRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FurtherAgent", "Lite");

    // Stamp protects the managed file. Account is only for deciding whether
    // an already running CLI may continue, never for authenticating a token.
    internal sealed record Login(string Stamp, string? Account)
    {
        internal bool SameAccount(Login? next) =>
            this == next || (Account is not null && Account == next?.Account);
    }

    internal static Login? Prepare(string home)
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)), Path.Combine(LiteRoot, "codex"),
                StringComparison.OrdinalIgnoreCase)) return null;
        if (!File.Exists(Path.Combine(LiteRoot, "use-desktop-login")))
        {
            if (File.Exists(Path.Combine(home, ".desktop-login-id")))
                throw new IOException("请先完成 Lite 共享登录解绑，再使用独立登录。");
            return null;
        }
        string desktop = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        return Bind(desktop, home);
    }

    internal static Login Bind(string desktop, string home)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        lock (Gate)
        {
            var source = Path.Combine(desktop, "auth.json");
            var target = Path.Combine(home, "auth.json");
            string state = Path.Combine(home, ".desktop-login-id");
            // Check actual directories as CODEX_HOME may alias Lite through a junction.
            if ((File.GetAttributes(home) & FileAttributes.ReparsePoint) != 0 ||
                (Directory.Exists(desktop) && DirectoryId(desktop) == DirectoryId(home)))
                throw new IOException("Lite 需要独立的会话目录。");
            if (new FileInfo(source).LinkTarget is not null || new FileInfo(target).LinkTarget is not null ||
                new FileInfo(state).LinkTarget is not null)
                throw new IOException("登录文件路径包含重定向，请在电脑上检查 Lite 登录设置。");

            using var sync = new FileStream(state + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            string? current = File.Exists(source) ? Identity(source) : null;
            string? existing = File.Exists(target) ? Identity(target) : null;
            string? previous = null;
            if (existing is not null)
            {
                // v1 stored only the NTFS ID, which can still identify a detached
                // old link after desktop sign-in. v2 also detects in-place edits.
                if (existing == current)
                {
                    File.Delete(target);
                    existing = null;
                }
                else
                {
                    previous = Stamp(existing, ReadShared(target));
                    var records = File.Exists(state) ? File.ReadAllLines(state) : [];
                    if (!records.Contains(previous) && !records.Contains(existing))
                        throw new IOException("Lite 有独立的登录记录。请先在电脑上保留这份记录，再启用共享登录。");
                }
            }
            if (current is null)
            {
                if (existing is not null && Identity(target) == existing) File.Delete(target);
                throw new IOException("未找到电脑上的 Codex 登录，请先登录 Codex 后再发送。");
            }

            byte[] snapshot = Snapshot(ReadShared(source), out var account);
            if (Identity(source) != current) throw Changed();
            if (existing is not null && previous == Stamp(existing, snapshot) && Identity(target) == existing)
                return new(previous, account);

            string staged = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var acl = new FileSecurity();
                acl.SetAccessRuleProtection(true, false);
                using var user = WindowsIdentity.GetCurrent();
                acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow));
                using (var output = new FileInfo(staged).Create(FileMode.CreateNew, FileSystemRights.FullControl,
                    FileShare.None, 4096, FileOptions.None, acl))
                    output.Write(snapshot);
                string next = Stamp(Identity(staged), snapshot);
                // Journal both versions so a crash on either side of the rename is recoverable.
                Remember(state, previous is null ? next : previous + "\n" + next);
                if (Identity(source) != current || (existing is not null &&
                    (Identity(target) != existing || Stamp(existing, ReadShared(target)) != previous))) throw Changed();
                try { File.Move(staged, target, overwrite: existing is not null); }
                catch (UnauthorizedAccessException)
                {
                    throw new IOException("无法更新 Lite 登录文件，请检查文件占用和写入权限后重试。");
                }
                if (previous is not null) Remember(state, next);
                return new(next, account);
            }
            finally { File.Delete(staged); }
        }
    }

    private static IOException Changed() => new("Codex 登录正在更新，请稍后再试。");

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 1024 * 1024) throw new IOException("Codex 登录文件过大。");
        byte[] data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    private static string Stamp(string id, byte[] data) => id + ":" + Convert.ToHexString(SHA256.HashData(data));

    // Transfer only the fields the CLI needs. A second refresh with the same
    // single-use token could invalidate desktop login, even with separate files.
    private static byte[] Snapshot(byte[] data, out string? account)
    {
        account = null;
        try
        {
            if (JsonNode.Parse(data) is JsonObject auth)
            {
                if (auth["tokens"] is JsonObject tokens && tokens["id_token"] is JsonValue id &&
                    id.TryGetValue<string>(out var idToken) && !string.IsNullOrWhiteSpace(idToken) &&
                    tokens["access_token"] is JsonValue access &&
                    access.TryGetValue<string>(out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    account = AccountKey(idToken, tokens["account_id"]);
                    return JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        auth_mode = "chatgpt",
                        tokens = new { id_token = idToken, access_token = value,
                            refresh_token = "", account_id = tokens["account_id"] },
                        last_refresh = auth["last_refresh"]
                    });
                }
                if (auth["OPENAI_API_KEY"] is JsonValue key && key.TryGetValue<string>(out var apiKey) &&
                    !string.IsNullOrWhiteSpace(apiKey))
                    return JsonSerializer.SerializeToUtf8Bytes(new { auth_mode = "apikey", OPENAI_API_KEY = apiKey });
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { }
        throw new IOException("无法读取桌面 Codex 登录，请确认桌面已登录并使用文件缓存。");
    }

    // A workspace can be shared by multiple users. Require both identities.
    // Unknown formats and API keys retain the conservative exact-stamp check.
    private static string? AccountKey(string idToken, JsonNode? accountId)
    {
        try
        {
            var parts = idToken.Split('.');
            if (parts.Length != 3) return null;
            var claims = JsonNode.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]));
            var auth = claims?["https://api.openai.com/auth"];
            string? user = claims?["sub"]?.GetValue<string>() ?? auth?["chatgpt_user_id"]?.GetValue<string>();
            string? workspace = accountId?.GetValue<string>() ?? auth?["chatgpt_account_id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(workspace)) return null;
            var key = JsonSerializer.SerializeToUtf8Bytes(new[] { claims?["iss"]?.GetValue<string>(), user, workspace });
            return Convert.ToHexString(SHA256.HashData(key));
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException or ArgumentException)
        { return null; }
    }

    private static void Remember(string state, string id)
    {
        string temporary = state + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temporary, id); File.Move(temporary, state, true); }
        finally { File.Delete(temporary); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { public ulong Volume; public Guid Id; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    private static string DirectoryId(string directory)
    {
        using var handle = CreateFile(directory, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, IntPtr.Zero);
        return Identity(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileId id, uint size);

    internal static string Identity(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Identity(handle);
    }

    private static string Identity(SafeFileHandle handle)
    {
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 18 /* FileIdInfo */, out var id, (uint)Marshal.SizeOf<FileId>()))
            throw new IOException("无法核对 Codex 登录文件标识。");
        return $"{id.Volume:x16}-{id.Id:N}";
    }
}
