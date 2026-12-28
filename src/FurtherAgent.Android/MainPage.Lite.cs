using FurtherAgent.Core;
using FurtherAgent.Mobile;

namespace FurtherAgent.AndroidApp;

public sealed partial class MainPage
{
    private static string LiteTitle(string path)
    {
        var name = path.TrimEnd('/', '\\').Split('/', '\\').Last();
        return name.Length > 0 ? name : path;
    }

    private async Task LiteSettingsAsync()
    {
        if (interactionBusy || connectingDevice || session.Busy || recognizingSpeech) return;
        var options = new List<string> { "连接管理" };
        if (deviceSession.Connected) options.Add("选择工作区");
        if (session.Connected && session.View is { Status: not "readOnly" })
            options.AddRange(["新建对话", "模型与思考强度"]);
        options.AddRange(["语音设置", "清理会话缓存", "检查更新"]);
        switch (await DisplayActionSheetAsync(session.View?.Cwd ?? "Lite 设置", "取消", null, options.ToArray()))
        {
            case "连接管理": await OpenConnectionAsync(); break;
            case "选择工作区": await ChooseLiteWorkspaceAsync(); break;
            case "新建对话":
                if (session.View is not { } view) break;
                if (PendingFiles.Count > 0)
                {
                    await DisplayAlertAsync("还有待发送附件", "附件只属于当前对话。请先发送，或点附件按钮从草稿移除，再新建对话。", "知道了");
                    break;
                }
                var owner = session;
                string note = string.IsNullOrEmpty(composer.Text) ? "" : "\n草稿文字会带到新对话，仍需手动发送。";
                if (await DisplayAlertAsync("新建对话",
                    $"将替换 {LiteTitle(view.Cwd)} 的当前对话。旧记录仍保留在电脑上，Lite 将不再显示。{note}", "新建", "取消")
                    && owner == session && owner.View?.Id == view.Id)
                    await Act(() => SwitchLiteAsync(view.Cwd, true));
                break;
            case "模型与思考强度": await SettingsAsync(); break;
            case "语音设置": await Navigation.PushAsync(new SpeechSettingsPage()); break;
            case "清理会话缓存": await Act(session.ClearCacheAsync); break;
            case "检查更新": await Navigation.PushAsync(new UpdatePage()); break;
        }
    }

    internal async Task ChooseLiteWorkspaceAsync()
    {
        await Act(async () =>
        {
            var device = deviceSession;
            await device.RefreshWorkspacesAsync();
            var choices = device.Workspaces;
            var labels = choices.Select((w, i) => $"{i + 1}. {w.DisplayName}").ToArray();
            const string manual = "输入电脑上的目录路径…";
            var choice = await DisplayActionSheetAsync("选择工作区", "取消", null, [manual, .. labels]);
            int index = Array.IndexOf(labels, choice);
            string? path = choice == manual
                ? await DisplayPromptAsync("工作区目录", "输入电脑上已有目录的绝对路径", "打开", "取消", @"D:\Projects\Example")
                : index >= 0 ? choices[index].Path : null;
            if (device == deviceSession && !string.IsNullOrWhiteSpace(path)) await SwitchLiteAsync(path.Trim(), false);
        });
    }

    private async Task SwitchLiteAsync(string path, bool reset)
    {
        if (deviceSession.Lite is not { } tabs) return;
        var previous = session.View;
        string? draft = reset ? composer.Text : null;
        string oldKey = draftKey;
        SaveDraft();
        CompletionNotifications.CancelPending();
        await tabs.OpenAsync(path, reset);
        if (deviceSession.Lite != tabs || closed) return;
        if (reset && previous is not null && previous.Id != session.View?.Id && activeConnection is { } id)
            CompletionNotifications.DismissSession(id, previous.Id);
        OnChanged();
        if (!string.IsNullOrEmpty(draft) && previous is not null && session.View is { } next &&
            previous.Cwd == next.Cwd && next.Id != previous.Id && draftKey.Length > 0 &&
            draftKey != oldKey && string.IsNullOrEmpty(composer.Text))
        {
            composer.Text = draft;
            if (Preferences.Get(oldKey, "") == draft) Preferences.Remove(oldKey);
        }
        SaveDraft();
    }

    private Button liteTitle = null!;
    private string? liteWebKey;
    // Restore a cached tree without parsing Markdown again unless the view
    // changed in the background. Avoid retaining obsolete history snapshots.
    private readonly Dictionary<string, (WeakReference<SessionView> View, List<RemoteFile> Images)> liteFrames = [];
    private void RenderLiteSelection()
    {
        if (!App.Lite || liteWebKey == draftKey || !webReady || rendering || suspended || closed) return;
        pendingRender = false;
        _ = RenderAsync();
    }
    private Label liteArrow = null!;
    private Grid? liteMenu;
    private Border litePanel = null!;
    private bool CanSwitchLite => deviceSession.Lite?.Items.Count > 0 && !interactionBusy &&
        !connectingDevice && !recognizingSpeech && uploadCancel is null && downloadCancel is null;

    private static LinearGradientBrush LiteBrush(string top, string bottom) => new()
    {
        StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
        GradientStops = [new GradientStop(Color.FromArgb(top), 0), new GradientStop(Color.FromArgb(bottom), 1)]
    };

    private static void StyleLiteAction(Button button, bool selected = false, bool remove = false)
    {
        var light = selected ? LiteBrush("#DFF2E8", "#D3EBDF") : LiteBrush("#FBFCFB", "#F1F5F2");
        var dark = selected ? LiteBrush("#255441", "#204936") : LiteBrush("#20362D", "#1A2E25");
        void Paint(bool hover)
        {
            if (hover && button.IsEnabled)
                button.SetAppTheme(BackgroundProperty, remove ? LiteBrush("#FFEDE9", "#FADDD8") : LiteBrush("#E2F1EE", "#CBE4DA"),
                    remove ? LiteBrush("#633E39", "#502E29") : LiteBrush("#365E4B", "#2B523E"));
            else button.SetAppTheme(BackgroundProperty, light, dark);
        }
        // MAUI gesture recognizers on a native Android Button can intercept its
        // touch stream. Listen only to mouse/stylus hover and leave touch alone.
        void OnHover(object? sender, global::Android.Views.View.HoverEventArgs args)
        {
            if (args.Event?.Action == global::Android.Views.MotionEventActions.HoverEnter) Paint(true);
            if (args.Event?.Action == global::Android.Views.MotionEventActions.HoverExit) Paint(false);
            args.Handled = false;
        }
        button.HandlerChanging += (_, args) =>
        {
            if (args.OldHandler?.PlatformView is global::Android.Views.View previous) previous.Hover -= OnHover;
        };
        button.HandlerChanged += (_, _) =>
        {
            if (button.Handler?.PlatformView is global::Android.Views.View native) native.Hover += OnHover;
        };
        button.Pressed += (_, _) => button.Scale = remove ? .91 : .98;
        button.Released += (_, _) => Paint(false);
        Paint(false);
    }

    private Grid CreateLiteTitle()
    {
        liteTitle = TextAction("FurtherAgent Lite", () => { OpenLiteMenu(); return Task.CompletedTask; });
        liteTitle.FontAttributes = FontAttributes.Bold;
        liteTitle.FontSize = 17;
        liteTitle.Padding = new Thickness(12, 0, 36, 0);
        liteTitle.IsEnabled = false;
        AlignStart(liteTitle);
        StyleLiteAction(liteTitle);
        liteArrow = Ui.Text("▾", 18, true);
        Ui.TextTheme(liteArrow);
        liteArrow.InputTransparent = true;
        liteArrow.Opacity = .38;
        liteArrow.HorizontalOptions = LayoutOptions.End;
        liteArrow.VerticalOptions = LayoutOptions.Center;
        liteArrow.Margin = new Thickness(0, 0, 12, 0);
        liteTitle.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IsEnabled)) liteArrow.Opacity = liteTitle.IsEnabled ? 1 : .38;
        };
        return new Grid { Children = { liteTitle, liteArrow } };
    }

    private void RefreshLiteTitle()
    {
        liteTitle.Text = session.View is { } view ? LiteTitle(view.Cwd) : "FurtherAgent Lite";
        SemanticProperties.SetDescription(liteTitle, session.View is { } current ? $"切换工作区，当前为 {current.Cwd}" : liteTitle.Text);
    }

    private Grid CreateLiteMenuHost(View layout)
    {
        var shade = new BoxView { Color = Color.FromArgb("#360B211B") };
        var dismiss = new TapGestureRecognizer();
        dismiss.Tapped += (_, _) => CloseLiteMenu();
        shade.GestureRecognizers.Add(dismiss);
        litePanel = new Border
        {
            Padding = 6, StrokeThickness = 0, VerticalOptions = LayoutOptions.Start, MaximumWidthRequest = 460,
            StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 18 },
            Shadow = new Shadow { Opacity = .18f, Radius = 14, Offset = new Point(0, 6) }
        };
        litePanel.SetAppTheme(BackgroundProperty, LiteBrush("#FFFFFF", "#F6F9F7"), LiteBrush("#192B24", "#12221C"));
        liteMenu = new Grid { IsVisible = false, ZIndex = 10, Children = { shade, litePanel } };
        var host = new Grid { Children = { layout, liteMenu } };
        host.SizeChanged += (_, _) => LayoutLiteMenu();
        liteTitle.SizeChanged += (_, _) => LayoutLiteMenu();
        return host;
    }

    private const int LiteRowHeight = 48;
    private void LayoutLiteMenu()
    {
        if (liteMenu?.Parent is not Grid host || host.Height <= 0) return;
        double top = Math.Max(44, liteTitle.Height) + 8;
        double content = (deviceSession.Lite?.Items.Count ?? 0) * (LiteRowHeight + 4) + 8;
        litePanel.HeightRequest = Math.Min(content, Math.Max(60, host.Height - top - 24));
        litePanel.Margin = new Thickness(16, top, Math.Max(16, host.Width - 476), 12);
    }

    private void OpenLiteMenu()
    {
        if (!CanSwitchLite || deviceSession.Lite is not { } tabs || liteMenu is null) return;
        composer.Unfocus();
        var rows = new VerticalStackLayout { Spacing = 4 };
        foreach (var item in tabs.Items)
        {
            string path = item.View!.Cwd, name = LiteTitle(path);
            bool selected = item == tabs.Active;
            if (tabs.Items.Any(other => other != item && LiteTitle(other.View!.Cwd).Equals(name, StringComparison.OrdinalIgnoreCase)))
                name = path;
            var choose = TextAction((selected ? "✓  " : "") + name, () =>
            {
                CloseLiteMenu();
                if (CanSwitchLite && deviceSession.Lite == tabs && item != tabs.Active)
                {
                    CompletionNotifications.CancelPending();
                    SaveDraft();
                    tabs.Activate(item);
                }
                return Task.CompletedTask;
            });
            choose.FontSize = 15;
            choose.Padding = new Thickness(12, 0);
            if (selected) choose.FontAttributes = FontAttributes.Bold;
            AlignStart(choose);
            StyleLiteAction(choose, selected);
            SemanticProperties.SetDescription(choose, (selected ? "当前工作区 " : "切换到 ") + path);
            var remove = TextAction("", () => ConfirmRemoveLiteAsync(tabs, item));
            remove.SetAppTheme(Button.ImageSourceProperty, ImageSource.FromFile("ic_close.png"), ImageSource.FromFile("ic_close_white.png"));
            remove.Padding = 10;
            StyleLiteAction(remove, remove: true);
            SemanticProperties.SetDescription(remove, "移除工作区连接 " + path);
            var row = new Grid { HeightRequest = LiteRowHeight, ColumnSpacing = 4,
                ColumnDefinitions = [new(GridLength.Star), new(LiteRowHeight)] };
            row.Add(choose); row.Add(remove, 1);
            rows.Add(row);
        }
        LayoutLiteMenu();
        litePanel.Content = new ScrollView { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Never };
        liteArrow.Text = "▴";
        liteMenu.IsVisible = true;
    }

    private void CloseLiteMenu()
    {
        if (liteMenu?.IsVisible != true) return;
        liteMenu.IsVisible = false;
        litePanel.Content = null;
        liteArrow.Text = "▾";
    }

    private Task ConfirmRemoveLiteAsync(LiteWorkspaces tabs, MobileSession item) => Act(async () =>
    {
        if (deviceSession.Lite != tabs || item.View is not { } view || !tabs.Items.Contains(item)) return;
        if (!await DisplayAlertAsync("移除工作区连接？",
            $"{view.Cwd}\n\n仅从本机列表移除。电脑上的对话会保留，正在运行的任务也会继续。", "移除", "取消")) return;
        if (closed || deviceSession.Lite != tabs || item.View?.Id != view.Id) return;
        CloseLiteMenu();
        SaveDraft();
        if (activeConnection is { } id) CompletionNotifications.DismissSession(id, view.Id);
        liteWebKey = null; // Also prune the cached tree when closing an inactive row.
        await tabs.RemoveAsync(item);
    });
}
