using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace FurtherAgent.Core;

// JSON-RPC requests shared by metadata readers and live connections.
internal interface ICodexMetadata : IAsyncDisposable
{
    Task<JsonNode> CallAsync(string method, object args, CancellationToken ct);
}
internal sealed class CodexAppServerRequestException(string method, string detail, int? code = null)
    : IOException($"Codex {method}：{detail}。请确认远端 Codex 版本和账号支持此接口。")
{
    public int? Code { get; } = code;
    internal bool WriterBusy => method == "thread/resume" &&
        detail.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase);
    public bool MethodNotFound => Code == -32601 || (Code is null && detail.Equals("Method not found", StringComparison.OrdinalIgnoreCase));
}

internal sealed class CodexAppServer : ICodexMetadata
{
    internal static readonly object ClientInfo = new
    {
        name = "furtheragent", title = "FurtherAgent",
        version = typeof(CodexAppServer).Assembly.GetName().Version!.ToString(3)
    };
    private readonly Process process;
    private readonly Task stderr;
    private int sequence;
    private CodexAppServer(Process process)
    {
        this.process = process;
        stderr = DrainAsync(process.StandardError);
    }
    internal static async Task DrainAsync(StreamReader reader)
    {
        try { await reader.BaseStream.CopyToAsync(Stream.Null); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
    internal static string FindExecutable()
    {
        if (Environment.GetEnvironmentVariable("FURTHERAGENT_CODEX_EXECUTABLE") is { Length: > 0 } configured)
        {
            if (!Path.IsPathFullyQualified(configured) || !File.Exists(configured)) throw new IOException("FURTHERAGENT_CODEX_EXECUTABLE 必须指向 Codex 可执行文件的绝对路径。");
            return configured;
        }
        // Lite, the CLI and the desktop can run three different versions at once.
        foreach (var item in Process.GetProcessesByName("ChatGPT"))
        {
            using (item)
                try
                {
                    var path = Path.Combine(Path.GetDirectoryName(item.MainModule!.FileName)!, "resources", "codex.exe");
                    if (File.Exists(path)) return path;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        // The logon task can run before Desktop, or after it has exited. Resolve
        // this user's current Store installation without starting the UI.
        if (RegisteredDesktopExecutable() is { } installed) return installed;
        foreach (var item in Process.GetProcessesByName("codex"))
        {
            using (item)
                try { if (item.MainModule?.FileName is { } path && File.Exists(path)) return path; }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(directory)) continue;
            var path = Path.Combine(directory, OperatingSystem.IsWindows() ? "codex.exe" : "codex");
            if (File.Exists(path)) return path;
        }
        throw new IOException("未找到 Codex 运行时。请在远端打开 Codex 桌面，或设置 FURTHERAGENT_CODEX_EXECUTABLE。");
    }
    internal static string? RegisteredDesktopExecutable()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var packages = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (packages is null) return null;
            foreach (string package in packages.GetSubKeyNames()
                .Where(p => p.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) &&
                    p.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => Version.TryParse(p.Split('_')[1], out var version) ? version : null))
            {
                using var key = packages.OpenSubKey(package);
                if (key?.GetValue("PackageRootFolder") is not string root || !Path.IsPathFullyQualified(root) ||
                    !Path.GetFileName(root).Equals(package, StringComparison.OrdinalIgnoreCase)) continue;
                string path = Path.Combine(root, "app", "resources", "codex.exe");
                if (File.Exists(path)) return path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return null;
    }
    internal static async Task<CodexAppServer> OpenAsync(string home, CancellationToken ct)
    {
        var client = new CodexAppServer(StartProcess(home, out _));
        return await InitializeAsync(client, ct);
    }
    internal static Process StartProcess(string home, out CodexLiteLogin.Login? login, bool background = false)
    {
        login = CodexLiteLogin.Prepare(home);
        var start = new ProcessStartInfo(FindExecutable())
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = home
        };
        start.ArgumentList.Add("app-server"); start.ArgumentList.Add("--stdio");
        if (background)
        {
            // Only our private child. A normal desktop keeps its own unload policy.
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("thread_unload_delay_secs=0");
        }
        start.Environment["CODEX_HOME"] = home;
        start.Environment.Remove("CODEX_APP_SERVER_WS_URL");
        return Process.Start(start) ?? throw new IOException("无法启动 Codex CLI。");
    }
    private static async Task<CodexAppServer> InitializeAsync(CodexAppServer client, CancellationToken ct)
    {
        try
        {
            await client.CallAsync("initialize", new { clientInfo = ClientInfo, capabilities = new { experimentalApi = true } }, ct);
            await client.process.StandardInput.WriteLineAsync("{\"method\":\"initialized\"}");
            await client.process.StandardInput.FlushAsync(ct);
            return client;
        }
        catch { await client.DisposeAsync(); throw; }
    }
    public async Task<JsonNode> CallAsync(string method, object args, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        int id = ++sequence;
        await process.StandardInput.WriteLineAsync(Json.Node(new { id, method, @params = args }).ToJsonString(Json.Options).AsMemory(), deadline.Token);
        await process.StandardInput.FlushAsync(deadline.Token);
        while (await process.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
        {
            var reply = JsonNode.Parse(line);
            if (reply?["method"] is not null || reply?["id"]?.ToString() != id.ToString()) continue;
            if (reply["error"] is { } error)
                throw new CodexAppServerRequestException(method, CodexRecovery.ErrorText(error),
                    error["code"] is JsonValue code && code.TryGetValue<int>(out int value) ? value : null);
            return reply["result"] ?? throw new IOException("Codex 返回了空结果。");
        }
        throw new IOException("Codex 元数据接口已断开。");
    }
    public ValueTask DisposeAsync() => CloseChildAsync(process, stderr);

    // A helper launched by the CLI can inherit its redirected pipe. The
    // app-server exiting is authoritative, even if EOF has not yet arrived.
    internal static async ValueTask CloseChildAsync(Process child, params Task[] readers)
    {
        try
        {
            try { child.StandardInput.Close(); } catch (IOException) { }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await child.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); }
            var drained = Task.WhenAll(readers);
            if (await Task.WhenAny(drained, Task.Delay(250)) == drained) await drained;
            else ConnectionDiagnostics.Record("codex", "child-exited-before-eof");
        }
        finally
        {
            child.StandardOutput.Dispose();
            child.StandardError.Dispose();
            child.Dispose();
        }
    }
}
