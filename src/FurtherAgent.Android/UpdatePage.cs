using FurtherAgent.Mobile;
using FurtherAgent.Core;

namespace FurtherAgent.AndroidApp;

internal sealed class UpdatePage : ContentPage
{
    private readonly Entry address = new() { Placeholder = "版本信息 HTTPS 地址", Keyboard = Keyboard.Url };
    private readonly Label message = Ui.Text("", 13);
    private readonly ProgressBar progress = new();
    private readonly Button update;
    private readonly Button cancelDownload = new() { Text = "取消下载", IsVisible = false };
    private readonly Button recheck = new() { Text = "重新检查", IsVisible = false };
    private CancellationTokenSource? cancellation;
    private const string ReadyKey = "android-ready-update-v1";
    private static string ApkPath => Path.Combine(FileSystem.CacheDirectory, "app-update", "FurtherAgent-update.apk");
    private static int InstalledCode => int.Parse(AppInfo.Current.BuildString);
    private AppUpdate? ready;
    public UpdatePage()
    {
        Title = "应用更新"; Ui.Theme(this);
        address.Text = Preferences.Get("android-update-url", App.Lite ? "https://bridge.fennecmomo.top/files/updates/android-lite/latest.json" : "https://bridge.fennecmomo.top/files/updates/android/latest.json");
        update = new Button { Text = "检查并更新", BackgroundColor = Ui.Green, TextColor = Colors.White };
        foreach (var button in new[] { update, recheck, cancelDownload })
        {
            button.CornerRadius = 12;
            button.MinimumHeightRequest = 48;
            Ui.AddFeedback(button);
            if (button == update) continue;
            button.SetAppThemeColor(Button.BackgroundColorProperty, Color.FromArgb("#E7EEE8"), Color.FromArgb("#203B32"));
            button.SetAppThemeColor(Button.TextColorProperty, Ui.Green, Colors.White);
        }
        address.SetAppThemeColor(Entry.TextColorProperty, Ui.Green, Colors.White);
        address.SetAppThemeColor(Entry.PlaceholderColorProperty, Color.FromArgb("#52685C"), Color.FromArgb("#ACBCB3"));
        SemanticProperties.SetDescription(address, "版本信息 HTTPS 地址");
        update.Clicked += async (_, _) => await UpdateAsync();
        cancelDownload.Clicked += (_, _) => cancellation?.Cancel();
        recheck.Clicked += async (_, _) => { ForgetReady(); await UpdateAsync(); };
        address.TextChanged += (_, _) => { if (ready is not null) ForgetReady(); };
        try
        {
            if (Preferences.Get(ReadyKey, "") is { Length: > 0 } saved)
            {
                var item = AppUpdate.Parse(saved);
                if (item.VersionCode > InstalledCode && File.Exists(ApkPath) && item.Url == address.Text)
                {
                    ready = item;
                    message.Text = $"已下载 {item.Version}，继续安装时会再次校验。";
                }
                else Preferences.Remove(ReadyKey);
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { Preferences.Remove(ReadyKey); }
        ShowActions();
        var stack = new VerticalStackLayout { Padding = 24, Spacing = 14, Children =
        {
            Ui.Text((App.Lite ? "FurtherAgent Lite " : "FurtherAgent ") + AppInfo.Current.VersionString, 20, true),
            Ui.Text("优先下载增量包，核对版本和签名后由系统确认安装。", 13),
            Ui.Text("更新地址", 13, true), address, update, progress, message, recheck, cancelDownload
        } };
        foreach (var label in stack.Children.OfType<Label>()) Ui.TextTheme(label);
        Content = new ScrollView { Content = stack };
    }
    private void ForgetReady()
    {
        ready = null; Preferences.Remove(ReadyKey); message.Text = "";
        ShowActions();
    }
    private void ShowActions()
    {
        bool idle = cancellation is null;
        update.IsEnabled = address.IsEnabled = idle;
        update.Text = ready is null ? "检查并更新" : $"继续安装 {ready.Version}";
        recheck.IsVisible = idle && ready is not null;
        cancelDownload.IsVisible = progress.IsVisible = !idle && ready is null;
    }
    protected override void OnDisappearing() { cancellation?.Cancel(); base.OnDisappearing(); }
    private async Task UpdateAsync()
    {
        if (cancellation is not null) return;
        using var cancel = new CancellationTokenSource(); cancellation = cancel;
        progress.Progress = 0;
        ShowActions();
        bool reporting = false;
        try
        {
            string path = ApkPath;
            if (ready is null || !File.Exists(path))
            {
                ForgetReady();
                var url = AppUpdate.Https(address.Text?.Trim() ?? "").AbsoluteUri;
                using var http = DirectNetwork.CreateHttpClient(Timeout.InfiniteTimeSpan);
                message.Text = "正在检查版本…";
                using var checkTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                checkTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                var info = await AppUpdate.CheckAsync(http, url, checkTimeout.Token);
                address.Text = url;
                Preferences.Set("android-update-url", url);
                if (info.VersionCode <= InstalledCode) { message.Text = "当前已是最新版本"; return; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string installedApk = global::Android.App.Application.Context.ApplicationInfo?.SourceDir ?? "";
                message.Text = "正在检查可用差分包…";
                bool cached = await info.MatchesAsync(path, cancel.Token);
                var delta = cached ? null : await AppDelta.SelectAsync(info, InstalledCode, installedApk, cancel.Token);
                string mode = cached ? "已下载" : delta is null ? "完整更新" : "增量更新";
                if (!await DisplayAlertAsync("更新到 " + info.Version, $"{mode} {(delta?.Size ?? info.Size) / 1048576d:F1} MiB\n{info.Notes}",
                    cached ? "继续安装" : "下载并安装", "稍后")) { message.Text = "已暂缓更新"; return; }
                cancel.Token.ThrowIfCancellationRequested();
                reporting = true;
                long downloadBytes = delta?.Size ?? info.Size;
                var reporter = new Progress<double>(p =>
                {
                    if (!reporting || cancellation != cancel) return;
                    progress.Progress = p;
                    message.Text = p == 1 ? "下载完成，正在校验…" :
                        $"{mode} {p:P0} · {p * downloadBytes / 1048576d:F1} / {downloadBytes / 1048576d:F1} MiB";
                });
                if (delta is not null)
                {
                    try { await delta.DownloadAndApplyAsync(http, installedApk, path, info, reporter, cancel.Token); }
                    catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException)
                    {
                        cancel.Token.ThrowIfCancellationRequested();
                        mode = "差分不可用，完整更新";
                        downloadBytes = info.Size;
                        progress.Progress = 0;
                        message.Text = mode;
                        await info.DownloadAsync(http, path, reporter, cancel.Token);
                    }
                }
                else if (!cached) await info.DownloadAsync(http, path, reporter, cancel.Token);
                reporting = false;
                ready = info with { Url = url, Notes = "", Deltas = null };
            }
            else if (!await ready.MatchesAsync(path, cancel.Token))
                throw new InvalidDataException("已下载文件发生变化，请重新检查更新。");
            message.Text = "正在核对安装包版本和签名…";
            await Task.Run(() => UpdatePackage.Check(path, ready), cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            Preferences.Set(ReadyKey, System.Text.Json.JsonSerializer.Serialize(ready));
            if (OperatingSystem.IsAndroidVersionAtLeast(26) && !global::Android.App.Application.Context.PackageManager!.CanRequestPackageInstalls())
            {
                message.Text = "安装包已校验。请允许本应用安装更新，返回后再点安装。";
                var intent = new global::Android.Content.Intent(global::Android.Provider.Settings.ActionManageUnknownAppSources,
                    global::Android.Net.Uri.Parse("package:" + AppInfo.Current.PackageName));
                intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
                global::Android.App.Application.Context.StartActivity(intent);
                return;
            }
            message.Text = "安装包已校验，请在系统安装窗口确认。";
            if (!await Launcher.Default.OpenAsync(new OpenFileRequest("安装 FurtherAgent 更新", new ReadOnlyFile(path, "application/vnd.android.package-archive"))))
                throw new IOException("无法打开系统安装器，请检查设备的应用安装限制。");
        }
        catch (InvalidDataException ex) { ForgetReady(); message.Text = ex.Message; }
        catch (OperationCanceledException) { message.Text = cancel.IsCancellationRequested
            ? "已取消更新，重试时会尝试续传。" : "检查更新超时，请检查网络后重试。"; }
        catch (Exception ex) { message.Text = "更新未完成：" + ex.Message; }
        finally { cancellation = null; ShowActions(); }
    }
}
