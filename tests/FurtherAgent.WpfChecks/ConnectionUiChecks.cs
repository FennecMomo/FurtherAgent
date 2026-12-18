using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FurtherAgent.Client;
using FurtherAgent.Core;

internal static class ConnectionUiChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    internal static void Run(string output)
    {
        var app = new App(); app.InitializeComponent();
        var window = new MainWindow();
        object? pool = null;
        void Invoke(string name, params object[] values) => typeof(MainWindow).GetMethod(name, Private)!.Invoke(window, values);
        T Find<T>(string name) => (T)window.FindName(name);
        void Set(object target, string name, object? value) => target.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
        void Require(bool passed, string message) { if (!passed) throw new Exception(message); Console.WriteLine("PASS: " + message); }
        try
        {
            Require(window.FindName("ServerUrl") is null && Find<TextBlock>("ConnectServer").Text.EndsWith(RelayEndpoint.Address),
                "the desktop uses its built-in relay without an editable address field");
            var contextType = typeof(MainWindow).GetNestedType("DeviceContext", BindingFlags.NonPublic)!;
            pool = typeof(MainWindow).GetField("deviceConnections", Private)!.GetValue(window)!;
            object Device(string code, string name)
            {
                var context = Activator.CreateInstance(contextType, "http://127.0.0.1:1", code)!;
                Set(context, "Name", name); Set(context, "Agent", new AgentInfo("fixture", name, true, "isolated UI fixture"));
                Set(context, "SelectedId", "same-id"); Set(context, "View", new SessionView("same-id", name, name, "active", "run", [new("assistant", name + " reply")], []));
                Set(context, "Sessions", new List<SessionInfo> { new("same-id", name, "") });
                typeof(ConnectionUiChecks).GetMethod(nameof(Add), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(contextType).Invoke(null, [pool, context, code]);
                return context;
            }
            var a = Device("AAAA1111", "Codex · 办公电脑"); var b = Device("BBBB2222", "Hermes · 服务器");
            Invoke("ActivateDevice", a);
            Find<TextBox>("Composer").Text = "A 的未发送草稿";
            var attachments = (List<RemoteFile>)typeof(MainWindow).GetField("attachedFiles", Private)!.GetValue(window)!;
            attachments.Add(new("a-file", "A-only.txt", 10));
            Invoke("ActivateDevice", b);
            Require(Find<TextBox>("Composer").Text == "" && Find<WrapPanel>("AttachmentPreviews").Children.Count == 0, "actual desktop switch isolates drafts and attachments with identical session IDs");
            Find<TextBox>("Composer").Text = "B 的未发送草稿";
            Set(a, "View", new SessionView("same-id", "A 更新", "A", "completed", "run", [new("assistant", "A background result")], []));
            Invoke("ActivateDevice", a);
            var card = Find<WrapPanel>("AttachmentPreviews").Children.OfType<StackPanel>().Single();
            Require(Find<TextBox>("Composer").Text == "A 的未发送草稿" && card.Children.OfType<DockPanel>().Single().Children.OfType<TextBlock>().Single().Text == "A-only.txt"
                && Find<ItemsControl>("Messages").ItemsSource.Cast<ChatEntry>().Single().Text == "A background result", "actual desktop switch restores retained draft, attachment and background result");
            Require(Find<ComboBox>("ConnectedDevices").Items.Count == 2 && Find<ComboBox>("ConnectedDevices").Visibility == Visibility.Visible,
                "desktop keeps a visible selector for both retained devices");
            Set(window, "actionBusy", true);
            Find<ComboBox>("ConnectedDevices").SelectedItem = b;
            Require(ReferenceEquals(Find<ComboBox>("ConnectedDevices").SelectedItem, a), "desktop refuses to redirect device selection while an operation awaits acknowledgement");
            Set(window, "actionBusy", false);
            VisualTheme.Apply(window, VisualTheme.Original); VisualTheme.Apply(window, VisualTheme.Codex);
            Require(Find<TextBox>("Composer").Text == "A 的未发送草稿", "theme changes preserve the selected device draft");
            void Snapshot(string path)
            {
                var content = (FrameworkElement)window.Content;
                content.Width = 1100; content.Height = 760;
                content.Measure(new Size(1100, 760)); content.Arrange(new Rect(0, 0, 1100, 760)); content.UpdateLayout();
                var bitmap = new RenderTargetBitmap(1100, 760, 96, 96, PixelFormats.Pbgra32); bitmap.Render(content);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using var file = File.Create(path); encoder.Save(file);
            }
            Snapshot(output);

            void Click(string name)
            {
                var button = Find<Button>(name);
                if (!button.IsEnabled) throw new InvalidOperationException("Button disabled: " + name);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            string profile = (string)AppContext.GetData("FurtherAgent.DesktopStateDirectory")!;
            var store = new SavedConnectionStore(Path.Combine(profile, "connection.json"));
            store.Save(new(RelayEndpoint.LegacyAddress, "AAAA1111", "测试设备甲", true));
            store.Save(new(RelayEndpoint.Address, "BBBB2222", "测试设备乙", false));
            Invoke("Settings_Click", window, new RoutedEventArgs());
            Click("ManageConnectionsButton");
            var list = Find<ComboBox>("SavedConnectionsList");
            Require(list.Items.Count == 2 && !Find<Button>("DeleteConnectionButton").IsEnabled,
                "managing devices leaves saved connections intact and requires a selection");
            list.SelectedIndex = 0;
            Find<TextBox>("ConnectionName").Text = "已改名的设备";
            Click("SaveConnectionButton");
            Require(list.SelectedItem is SavedConnection { Name: "已改名的设备", AutoConnect: true } && store.List().Count == 2,
                "renaming a pre-upgrade connection retains its auto-connect flag and selection");
            list.SelectedItem = list.Items.Cast<SavedConnection>().Single(s => s.Name == "测试设备乙");
            Click("DeleteConnectionButton");
            Require(Find<TextBlock>("ConfirmationDevice").Text == "测试设备乙" && !Find<Grid>("MainSurface").IsEnabled,
                "the confirmation identifies just the selected device and blocks other edits");
            Snapshot(Path.ChangeExtension(output, "delete.png"));
            Click("CancelConnectionChange");
            Require(store.List().Count == 2 && list.SelectedItem is SavedConnection { Name: "测试设备乙" } &&
                Find<Border>("ConnectOverlay").Visibility == Visibility.Visible, "cancel keeps both profiles and the current selection");
            Click("DeleteConnectionButton");
            Click("ConfirmConnectionChange");
            Require(store.List() is [{ Name: "已改名的设备", AutoConnect: true }] && list.Items.Count == 1 &&
                ReferenceEquals(Find<ComboBox>("ConnectedDevices").SelectedItem, a),
                "confirmed deletion preserves the other pairing, its reconnect preference and the active session");
            Invoke("CloseOverlays");
            VisualTheme.Apply(window, VisualTheme.Original);
            using var registry = new RegistryClient(RelayEndpoint.Address);
            string codex = DeviceIdentity.DefaultPath(registry.ServerIdentity, Environment.MachineName);
            string dsh = DeviceIdentity.DefaultPath(registry.ServerIdentity, Environment.MachineName + " · DSH 桌面");
            if (new[] { codex, dsh }.Any(path => Path.GetDirectoryName(path) != Path.Combine(profile, "identities")))
                throw new InvalidOperationException("Pairing checks require an isolated test profile.");
            string codexKey = DeviceIdentity.LoadOrCreate(codex), dshKey = DeviceIdentity.LoadOrCreate(dsh);
            Find<ComboBox>("LocalBackend").SelectedIndex = 1;
            Find<ScrollViewer>("SettingsPage").ScrollToBottom();
            Click("ResetPairingButton");
            Snapshot(Path.ChangeExtension(output, "reset.png"));
            Require(Find<TextBlock>("ConfirmationDevice").Text.EndsWith(" · DSH 桌面") && DeviceIdentity.LoadOrCreate(dsh) == dshKey,
                "pairing confirmation names the selected backend before changing its identity");
            Click("CancelConnectionChange");
            Require(DeviceIdentity.LoadOrCreate(dsh) == dshKey, "cancel leaves the device pairing unchanged");
            Click("ResetPairingButton");
            Click("ConfirmConnectionChange");
            Require(DeviceIdentity.LoadOrCreate(dsh) != dshKey && DeviceIdentity.LoadOrCreate(codex) == codexKey,
                "reset before starting sharing rotates only the selected backend's established identity");
        }
        finally
        {
            if (pool is IAsyncDisposable resources) resources.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Invoke("DisposeTray"); app.Shutdown();
        }
    }
    private static void Add<T>(DeviceConnectionPool<T> pool, T connection, string code) where T : class, IAsyncDisposable =>
        pool.OpenAsync("http://127.0.0.1:1", code, () => Task.FromResult(connection)).GetAwaiter().GetResult();
}
