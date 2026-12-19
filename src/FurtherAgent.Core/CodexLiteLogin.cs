using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FurtherAgent.Core;

// Opt-in for the installed Windows Lite profile only. The CLI must keep its own
// CODEX_HOME (threads, tools, SQLite, settings). Never deserialize, copy or log auth.
internal static class CodexLiteLogin
{
    private static readonly object Gate = new();
    private static readonly string LiteRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FurtherAgent", "Lite");

    internal static string? Prepare(string home)
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Path.GetFullPath(home), Path.Combine(LiteRoot, "codex"), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(LiteRoot, "use-desktop-login"))) return null;
        string desktop = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        return Bind(desktop, home);
    }

    // Codex atomically replaces auth.json during sign-in/renewal. Compare NTFS
    // identities, not timestamps. Rebind only the Lite path, never the desktop one.
    internal static string Bind(string desktop, string home)
    {
        lock (Gate)
        {
            var source = Path.Combine(desktop, "auth.json");
            var target = Path.Combine(home, "auth.json");
            string state = Path.Combine(home, ".desktop-login-id");
            if (Path.GetFullPath(source).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(home) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Lite 需要独立的会话目录。");
            if (!File.Exists(source))
                throw new IOException("未找到电脑上的 Codex 登录，请先登录 Codex 后再发送。");
            if (new FileInfo(source).LinkTarget is not null || new FileInfo(target).LinkTarget is not null ||
                new FileInfo(state).LinkTarget is not null)
                throw new IOException("登录文件路径包含重定向，请在电脑上检查 Lite 登录设置。");
            string current = Identity(source);
            string? linked = File.Exists(target) ? Identity(target) : null;
            if (linked == current)
            {
                if (!File.Exists(state) || File.ReadAllText(state) != current) Remember(state, current);
                return current;
            }
            if (linked is not null && (!File.Exists(state) || File.ReadAllText(state) != linked))
                throw new IOException("Lite 有独立的登录记录。请先在电脑上保留这份记录，再启用共享登录。");

            string staged = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (!CreateHardLink(staged, source, IntPtr.Zero))
                    throw new IOException("无法共享 Codex 登录，请检查两个数据目录位于同一 NTFS 卷且有读写权限。");
                if (Identity(staged) != current || Identity(source) != current ||
                    (linked is not null && Identity(target) != linked))
                    throw new IOException("Codex 登录正在更新，请稍后再试。");
                File.Move(staged, target, overwrite: linked is not null);
                Remember(state, current);
                return current;
            }
            finally { File.Delete(staged); }
        }
    }

    private static void Remember(string state, string id)
    {
        string temporary = state + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temporary, id); File.Move(temporary, state, true); }
        finally { File.Delete(temporary); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { public ulong Volume; public Guid Id; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string path, string existing, IntPtr security);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileId id, uint size);

    private static string Identity(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandleEx(handle, 18 /* FileIdInfo */, out var id, (uint)Marshal.SizeOf<FileId>()))
            throw new IOException("无法核对 Codex 登录文件，请检查所在磁盘是否支持 NTFS 硬链接。");
        return $"{id.Volume:x16}-{id.Id:N}";
    }
}
