using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FurtherAgent.Client;
using FurtherAgent.Core;

internal static class InteractionUiChecks
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    public static void Run(string output)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var source = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src/FurtherAgent.Client/App.xaml"));
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var dictionary = new System.Xml.Linq.XElement(ns + "ResourceDictionary",
            new System.Xml.Linq.XAttribute(System.Xml.Linq.XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml"), source.Root!.Elements().Single().Nodes());
        app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var task = RunAsync(output);
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => app.Dispatcher.BeginInvoke(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        try { task.GetAwaiter().GetResult(); } finally { app.Shutdown(); }
    }
    private static async Task RunAsync(string output)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(root, "src/FurtherAgent.Server/bin/Release/net10.0/FurtherAgent.Server.dll"));
        start.ArgumentList.Add("--urls"); start.ArgumentList.Add(url);
        using var server = Process.Start(start)!; server.BeginOutputReadLine(); server.BeginErrorReadLine();
        MainWindow? window = null;
        object? pool = null;
        void Require(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS: " + message); }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
            bool ready = false;
            for (int i = 0; i < 40; i++)
            { try { ready = (await http.GetAsync(url + "/health")).IsSuccessStatusCode; if (ready) break; } catch { } await Task.Delay(100); }
            Require(ready, "isolated interaction relay starts");
            using var registry = new RegistryClient(url);
            var adapter = new InteractionAdapter();
            await using var host = new DeviceHost(registry, () => adapter);
            await host.StartAsync("history test");
            window = new MainWindow();
            object? Invoke(string method, params object[] args) => typeof(MainWindow).GetMethod(method, Private | BindingFlags.DeclaredOnly)!.Invoke(window, args);
            void Set(string field, object? value) => typeof(MainWindow).GetField(field, Private)!.SetValue(window, value);
            T Find<T>(string name) => (T)window.FindName(name);
            pool = typeof(MainWindow).GetField("deviceConnections", Private)!.GetValue(window);
            var open = (Task)Invoke("OpenDeviceAsync", url, host.Lease!.Code)!; await open;
            object device = open.GetType().GetProperty("Result")!.GetValue(open)!;
            Invoke("ActivateDevice", device);
            var remote = (RemoteDevice)device.GetType().GetProperty("Remote")!.GetValue(device)!;
            Set("selectedId", "history");
            var latest = Json.Read<SessionView>(await remote.Peer.CallAsync("attach", new { id = "history" }));
            Invoke("Render", latest);
            async Task Until(Func<bool> condition)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!condition()) await Task.Delay(20, deadline.Token);
            }
            var composer = Find<TextBox>("Composer");
            var drafts = (Dictionary<string,string>)typeof(MainWindow).GetField("drafts", Private)!.GetValue(window)!;
            bool Busy() => (bool)typeof(MainWindow).GetField("actionBusy", Private)!.GetValue(window)!;
            composer.Text = "桌面接手期间保留的草稿"; drafts["history"] = composer.Text;
            Invoke("Render", latest with { Status = "active", CanSend = false, CanSteer = true, CanStop = false,
                CanConfigure = false, StatusDetail = "桌面正在执行" });
            Invoke("Send_Click", window, new RoutedEventArgs());
            Require(!Find<Button>("SendButton").IsEnabled && !Find<Button>("StopButton").IsEnabled &&
                !Find<Button>("ModelButton").IsEnabled && adapter.Sends == 0,
                "a busy native desktop only permits following even when the host supports direct input");
            Invoke("Render", latest with { CanSend = true, CanSteer = true, CanConfigure = true });
            Require(Find<Button>("SendButton").IsEnabled && composer.Text == "桌面接手期间保留的草稿" && adapter.Sends == 0,
                "desktop release restores controls without sending or discarding the saved draft");
            composer.Text = "已发送内容"; drafts["history"] = composer.Text;
            Invoke("Send_Click", window, new RoutedEventArgs());
            await Until(() => adapter.Sends == 1);
            adapter.Acknowledgement.SetResult();
            await Until(() => !Busy());
            Require(composer.Text == "" && drafts["history"] == "", "successful send clears both visible text and saved session draft");

            adapter.Acknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            composer.Text = "第二条";
            Invoke("Send_Click", window, new RoutedEventArgs());
            await Until(() => adapter.Sends == 2);
            composer.Text = "后来编辑的新草稿"; drafts["history"] = composer.Text;
            adapter.Acknowledgement.SetResult();
            await Until(() => !Busy());
            Require(composer.Text == "后来编辑的新草稿" && drafts["history"] == composer.Text, "late acknowledgement preserves newly edited text and saved draft");

            adapter.Acknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            composer.Text = "第三条"; drafts["history"] = composer.Text;
            Invoke("Send_Click", window, new RoutedEventArgs());
            await Until(() => adapter.Sends == 3);
            Set("selectedId", "another"); composer.Text = "第三条";
            adapter.Acknowledgement.SetResult();
            await Until(() => !Busy());
            Require(composer.Text == "第三条" && drafts["history"] == "", "late acknowledgement cannot erase an identical draft in a different session");

            Set("selectedId", "history"); Invoke("Render", latest);
            adapter.Acknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            composer.Text = "失败时保留的草稿"; drafts["history"] = composer.Text;
            Invoke("Send_Click", window, new RoutedEventArgs());
            await Until(() => adapter.Sends == 4);
            adapter.Acknowledgement.SetException(new IOException("fixture rejection"));
            await Until(() => !Busy());
            Require(composer.Text == "失败时保留的草稿" && drafts["history"] == composer.Text, "failed submission retains visible and saved draft without retrying");
            adapter.Acknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            composer.Text = "先超时后执行"; drafts["history"] = composer.Text;
            Invoke("Send_Click", window, new RoutedEventArgs());
            await Until(() => adapter.Sends == 5);
            adapter.Acknowledgement.SetException(CodexSubmissionReceipt.RequestError("thread-follower-start-turn-timeout"));
            await Task.Delay(200);
            Require(Busy() && composer.Text == "先超时后执行", "native timeout waits for original receipt without presenting rejection");
            adapter.Accepted = true;
            await Until(() => !Busy());
            Require(composer.Text == "" && drafts["history"] == "" && adapter.Sends == 5
                && Find<TextBlock>("StatusBar").Text.Contains("接收"), "late native receipt clears draft and reports success without duplicate submission");
            adapter.Accepted = false;
            adapter.Acknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            composer.Text = "超时前的消息";
            Invoke("Send_Click", window, new RoutedEventArgs());
            await Until(() => adapter.Sends == 6);
            adapter.Acknowledgement.SetException(new TimeoutException());
            await Task.Delay(150);
            composer.Text = "超时后新写的草稿"; drafts["history"] = composer.Text;
            adapter.Accepted = true;
            await Until(() => !Busy());
            Require(composer.Text == "超时后新写的草稿" && drafts["history"] == composer.Text,
                "late receipt after native timeout preserves newly edited draft");
            adapter.Accepted = false;
            adapter.Acknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            double mainWidth = window.Width, mainHeight = window.Height;
            Invoke("Compact_Click", window, new RoutedEventArgs());
            var mini = Application.Current.Windows.OfType<Window>().Single(w => w.Title.StartsWith("迷你 · "));
            var miniType = mini.GetType();
            var miniComposer = (TextBox)miniType.GetField("composer", Private)!.GetValue(mini)!;
            var miniSend = (Button)miniType.GetField("send", Private)!.GetValue(mini)!;
            var miniStop = (Button)miniType.GetField("stop", Private)!.GetValue(mini)!;
            var miniStatus = (TextBlock)miniType.GetField("statusLabel", Private)!.GetValue(mini)!;
            await Until(() => miniSend.IsEnabled);
            var miniContext = (StackPanel)miniType.GetField("context", Private)!.GetValue(mini)!;
            var miniScroll = (ScrollViewer)miniType.GetField("scroll", Private)!.GetValue(mini)!;
            var stream = latest with { Messages = [new("user", new string('甲', 280)), new("assistant", new string('乙', 280) + " 首次尾部")] };
            adapter.Publish(stream);
            await Until(() => CompactUiChecks.TranscriptText(miniContext).Contains("首次尾部"));
            await Task.Delay(150);
            Require(miniScroll.ScrollableHeight > 0 && Math.Abs(miniScroll.VerticalOffset - miniScroll.ScrollableHeight) < 2,
                "live mini keeps the first streamed tail above the composer");
            adapter.Publish(stream with { Messages = [.. stream.Messages, new("user", new string('丙', 280) + " 第二次尾部")] });
            await Until(() => CompactUiChecks.TranscriptText(miniContext).Contains("第二次尾部"));
            await Task.Delay(150);
            Require(Math.Abs(miniScroll.VerticalOffset - miniScroll.ScrollableHeight) < 2,
                "live mini keeps the next streamed tail above the composer");
            adapter.Publish(latest);
            Require(miniStatus.Text == "空闲", "connected mini shows its own session idle state");
            adapter.Publish(latest with { Status = "active" });
            await Until(() => miniStatus.Text == "执行中");
            Require(miniStatus.Text == "执行中", "mini receives live running state from its own session");
            var miniBall = (Border)miniType.GetField("ball", Private)!.GetValue(mini)!;
            Require(((SolidColorBrush)((TextBlock)miniBall.Child).Foreground).Color == Color.FromRgb(37, 99, 235),
                "mini ball dot reflects the running session color");
            adapter.Publish(latest with { Status = "active", Prompts = [new PendingPrompt("approve-1", "approval", "需要确认", "", null)] });
            await Until(() => miniStatus.Text == "等待确认");
            Require(miniStatus.Text == "等待确认", "mini prioritizes pending approval over running state");
            adapter.Publish(latest);
            await Until(() => miniStatus.Text == "空闲");
            Require(window.Width == mainWidth && window.Height == mainHeight && window.Content is Grid,
                "creating a mini does not shrink or replace the main window");
            Invoke("Compact_Click", window, new RoutedEventArgs());
            Require(Application.Current.Windows.OfType<Window>().Count(w => w.Title.StartsWith("迷你 · ")) == 1,
                "same-session button reuses the existing mini");
            miniComposer.Text = "迷你窗口发送";
            Require(composer.Text == miniComposer.Text, "mini draft is reflected in the selected main session");
            miniSend.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => adapter.Sends == 7);
            adapter.Acknowledgement.SetResult();
            await Until(() => !(bool)miniType.GetProperty("IsSending")!.GetValue(mini)!);
            Require(miniComposer.Text == "" && composer.Text == "", "compact send traverses real relay and clears both composers after acknowledgement");
            Set("selectedId", "another");
            Invoke("Render", Json.Read<SessionView>(await remote.Peer.CallAsync("attach", new { id = "another" })));
            Invoke("Compact_Click", window, new RoutedEventArgs());
            var minis = Application.Current.Windows.OfType<Window>().Where(w => w.Title.StartsWith("迷你 · ")).ToArray();
            var secondMini = minis.Single(w => w != mini);
            await Until(() => ((Button)miniType.GetField("send", Private)!.GetValue(secondMini)!).IsEnabled);
            var secondStatus = (TextBlock)miniType.GetField("statusLabel", Private)!.GetValue(secondMini)!;
            adapter.Publish(latest with { Status = "active" });
            await Until(() => miniStatus.Text == "执行中");
            Require(secondStatus.Text == "空闲", "running updates for one session leave another mini status unchanged");
            adapter.Publish(latest);
            await Until(() => miniStatus.Text == "空闲");
            Require(minis.Length == 2 && minis.All(w => w != window) && window.Width == mainWidth,
                "different sessions connect concurrent independent minis while main remains full size");
            Require((string)miniType.GetField("sessionId", Private)!.GetValue(mini)! == "history" &&
                    (string)miniType.GetField("sessionId", Private)!.GetValue(secondMini)! == "another",
                "each mini retains its own session subscription after main switches");
            Set("selectedId", "history");
            Invoke("Render", Json.Read<SessionView>(await remote.Peer.CallAsync("attach", new { id = "history" })));
            adapter.Publish(latest with { Status = "queued", CanSteer = false });
            var mainSend = Find<Button>("SendButton");
            await Until(() => !mainSend.IsEnabled && !miniSend.IsEnabled && miniStatus.Text == "只读历史");
            Require(!mainSend.IsEnabled && !miniSend.IsEnabled && !Find<Button>("ModelButton").IsEnabled,
                "legacy Codex queue-only snapshots block writes and model changes in both windows");
            adapter.Publish(latest with { Status = "active", CanSteer = true, CanStop = true, TurnId = "active-turn" });
            await Until(() => mainSend.IsEnabled && miniSend.IsEnabled && miniStatus.Text == "执行中");
            Require(Find<Button>("StopButton").IsEnabled && (string)mainSend.Content == "追加指令",
                "a live turn restores steering and stop in the main window");
            Require(miniStop.Visibility == Visibility.Visible && miniStop.IsEnabled,
                "mini offers a separate stop action alongside steering");
            miniStop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => adapter.Stops == 1 && miniStop.IsEnabled);
            Require(adapter.Stops == 1 && secondStatus.Text == "空闲",
                "mini stop reaches the attached adapter exactly once and leaves the other mini idle");
            adapter.Publish(latest with { Status = "idle", CanSteer = true, CanStop = false });
            await Until(() => miniStatus.Text == "空闲");
            Require(miniStop.Visibility == Visibility.Collapsed && !Find<Button>("StopButton").IsEnabled,
                "idle removes both stop targets");
            adapter.Acknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            composer.Text = "需要核对的发送";
            Invoke("Send_Click", window, new RoutedEventArgs());
            await Until(() => adapter.Sends == 8);
            adapter.Acknowledgement.SetException(new SubmissionUncertainException("fixture acknowledgement missing"));
            await Until(() => !Busy() && (string)mainSend.Content == "核对发送");
            Require(composer.Text == "需要核对的发送" && miniComposer.Text == composer.Text &&
                (string)miniSend.Content == "核对" && adapter.Sends == 8 && secondStatus.Text == "空闲",
                "one ambiguous send keeps the draft and requires review in both windows for only that session");
            foreach (var floating in minis) floating.Close();
            Set("selectedId", "history");
            Invoke("Render", Json.Read<SessionView>(await remote.Peer.CallAsync("attach", new { id = "history" })));
            var settings = Json.Read<AgentSettings>(await remote.Peer.CallAsync("settings", null));
            Invoke("ApplyModelSettings", settings with { Models = [new("model-a", "openai", "A"), new("model-b", "openai", "B")],
                CanChangePermissions = false }, "history");
            Find<ComboBox>("ModelPicker").SelectedIndex = 1;
            Require(!Find<Button>("ApplyModelButton").IsEnabled && !Find<Button>("ApplyPermissionsButton").IsEnabled,
                "browsing a read-only model catalogue leaves both settings mutations disabled");
            Invoke("ApplyModelSettings", settings, "history");
            Find<ComboBox>("PermissionPicker").SelectedIndex = 0;
            Invoke("ApplyPermissions_Click", window, new RoutedEventArgs());
            await Until(() => adapter.Permission == ":read-only" && !Busy());
            Require(adapter.Permission == ":read-only", "actual WPF permission action traverses relay and adapter capability");
            Require(adapter.Model == "model-a", "permission action does not invoke or overwrite model configuration");
            Invoke("ApplyModelSettings", settings with { Models = [new("model-a", "openai", "A"), new("model-b", "openai", "B")],
                CanChangeModel = true, RequireModelSelection = true }, "history");
            Find<ComboBox>("ModelPicker").SelectedIndex = 1;
            Find<Button>("ApplyModelButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => adapter.Model == "model-b" && !Busy());
            Require(Find<Button>("ModelButton").Content.ToString()!.EndsWith("model-b", StringComparison.Ordinal) &&
                adapter.Permission == ":read-only", "model selection sends and displays the exact model ID without changing permissions");
        }
        finally
        {
            if (pool is IAsyncDisposable resources) await resources.DisposeAsync();
            if (window is not null) typeof(MainWindow).GetMethod("DisposeTray", Private)!.Invoke(window, null);
            if (!server.HasExited) { server.Kill(true); await server.WaitForExitAsync(); }
        }
    }
    private sealed class InteractionAdapter : IAgentAdapter
    {
        public string Permission = ":workspace", Model = "model-a";
        public int Sends, Stops;
        public volatile bool Accepted;
        public TaskCompletionSource Acknowledgement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentInfo Info => new("codex", "interaction fixture", true, "isolated fixture", CanConfigure:true);
        public event Action<SessionView>? Changed;
        public event Action<string>? Faulted { add { } remove { } }
        public void Publish(SessionView view) => Changed?.Invoke(view);
        public Task<IReadOnlyList<SessionInfo>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionInfo>>([new("history", "发送验证", "")]);
        public Task<SessionView> AttachAsync(string id, CancellationToken ct) => Task.FromResult(new SessionView(id,"发送验证","fixture","idle",null,[],[]));
        public Task<AgentSettings> SettingsAsync(CancellationToken ct) => Task.FromResult(new AgentSettings(Model,"openai","default",[],false,false,"fixture", Permission:Permission, CanChangePermissions:true));
        public Task ConfigurePermissionsAsync(string permission, CancellationToken ct) { Permission = permission; return Task.CompletedTask; }
        public Task ConfigureAsync(string model, string provider, string mode, CancellationToken ct) { Model = model; return Task.CompletedTask; }
        public async Task SendAsync(string text,CancellationToken ct) { Interlocked.Increment(ref Sends); await CodexSubmissionReceipt.WaitAsync(Acknowledgement.Task, () => Accepted, ct); }
        public Task InterruptAsync(CancellationToken ct) { Interlocked.Increment(ref Stops); return Task.CompletedTask; }
        public Task RespondAsync(string id,string decision,System.Text.Json.Nodes.JsonNode? response,CancellationToken ct)=>Task.CompletedTask;
        public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
    }
}
