using System.Diagnostics;
using System.Text.Json;

namespace FurtherAgent.Core;

public static class CodexSharedDesktop
{
    private static string DefaultHome => Environment.GetEnvironmentVariable("CODEX_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    private static string Descriptor => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FurtherAgent", "CodexShared", "desktop.json");

    internal static string? Endpoint(string home)
    {
        if (Environment.GetEnvironmentVariable("FURTHERAGENT_CODEX_APP_SERVER_WS_URL") is { Length: > 0 } configured)
            return configured;
        if (Environment.GetEnvironmentVariable("CODEX_APP_SERVER_WS_URL") is { Length: > 0 } inherited)
            return inherited;
        if (!OperatingSystem.IsWindows() || !File.Exists(Descriptor)) return null;
        // Only reuse a server started by our launcher, with its original desktop,
        // profile and process start times. A listening port alone is not ownership.
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Descriptor));
            var root = document.RootElement;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)),
                root.GetProperty("home").GetString(), StringComparison.OrdinalIgnoreCase)) return null;
            using var server = Process.GetProcessById(root.GetProperty("server").GetInt32());
            using var desktop = Process.GetProcessById(root.GetProperty("desktop").GetInt32());
            using var current = Process.GetCurrentProcess();
            int port = root.GetProperty("port").GetInt32();
            if (port is < 1024 or > 65535 || server.SessionId != desktop.SessionId || desktop.SessionId != current.SessionId ||
                !server.ProcessName.Equals("codex", StringComparison.OrdinalIgnoreCase) ||
                server.StartTime.ToUniversalTime().Ticks != root.GetProperty("serverTime").GetInt64() ||
                desktop.StartTime.ToUniversalTime().Ticks != root.GetProperty("desktopTime").GetInt64()) return null;
            return $"ws://127.0.0.1:{port}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    public static bool Available => Endpoint(DefaultHome) is not null ||
        OperatingSystem.IsWindows() && !CodexDesktopAdapter.IsDesktopPipeMissing();
}
