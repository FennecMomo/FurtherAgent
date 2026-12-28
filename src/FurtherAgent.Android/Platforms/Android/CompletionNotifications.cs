using Android.App;
using Android.Content;
using FurtherAgent.Core;
using FurtherAgent.Mobile;
using System.Security.Cryptography;
using System.Text;

namespace FurtherAgent.AndroidApp;

internal static class CompletionNotifications
{
    private const string Channel = "session-completed";
    private const string MailboxChannel = "mailbox-messages", OpenMailboxAction = "top.fennecmomo.furtheragent.OPEN_MAILBOX";
    public static string? PendingMailbox { get; private set; }
    private const string OpenAction = "top.fennecmomo.furtheragent.OPEN_COMPLETION";
    private const string ConnectionExtra = "completion-connection", SessionExtra = "completion-session";
    private const string FailureExtra = "completion-failed";
    private const string AskedKey = "completion-notifications-permission-asked";
    public sealed record Target(string ConnectionId, string SessionId, bool Failed);
    public static MainPage? CurrentPage { get; set; }
    public static bool Foreground { get; set; }
    public static Target? Pending { get; private set; }
    private static bool asking;
    private static Context Context => global::Android.App.Application.Context;
    private static NotificationManager Manager => (NotificationManager)Context.GetSystemService(global::Android.Content.Context.NotificationService)!;

    private static void EnsureChannel()
    {
        Manager.CreateNotificationChannel(new NotificationChannel(Channel, "会话结果提醒", NotificationImportance.High)
        { Description = "后台或查看其他会话时，提醒任务完成或 Lite 执行异常。" });
        Manager.CreateNotificationChannel(new NotificationChannel(MailboxChannel, "新留言提醒", NotificationImportance.High)
        { Description = "留言箱收到新回复时提醒；不会触发远端 Agent 任务。" });
    }

    public static async Task RequestPermissionOnceAsync()
    {
        EnsureChannel();
        if (!Foreground || asking || !OperatingSystem.IsAndroidVersionAtLeast(33)
            || Preferences.Get(AskedKey, false)) return;
        asking = true;
        try
        {
            if (await Permissions.CheckStatusAsync<Permissions.PostNotifications>() == PermissionStatus.Granted)
            { Preferences.Set(AskedKey, true); return; }
            Preferences.Set(AskedKey, true);
            await Permissions.RequestAsync<Permissions.PostNotifications>();
        }
        catch { /* Permission refusal/unavailability must not prevent connecting. */ }
        finally { asking = false; }
    }

    public static string PermissionSummary
    {
        get
        {
            EnsureChannel();
            return Manager.AreNotificationsEnabled() && Manager.GetNotificationChannel(Channel)?.Importance != NotificationImportance.None
                ? "会话结果提醒已开启。正在查看的对话会直接显示异常原因。"
                : "会话结果提醒未开启，请在系统通知设置中允许通知及会话结果提醒。";
        }
    }

    public static void OpenSettings()
    {
        EnsureChannel();
        Context.StartActivity(new Intent(global::Android.Provider.Settings.ActionAppNotificationSettings)
            .PutExtra(global::Android.Provider.Settings.ExtraAppPackage, Context.PackageName)
            .AddFlags(ActivityFlags.NewTask));
    }

    public static void Show(string connectionId, string device, SessionCompletion completion) =>
        ShowResult(connectionId, completion.SessionId, string.IsNullOrWhiteSpace(completion.Title) ? "会话执行完成" : completion.Title,
            device + " · 执行完成", null);

    public static void ShowFailure(string connectionId, string device, SessionFailure failure, SessionNotice notice) =>
        ShowResult(connectionId, failure.SessionId, "执行异常 · " + device, notice.Summary, notice.Detail);

    private static string SessionTag(string connectionId, string sessionId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connectionId + "\n" + sessionId)));

    internal static void DismissSession(string connectionId, string sessionId)
    {
        if (Pending is { } target && target.ConnectionId == connectionId && target.SessionId == sessionId) Pending = null;
        try { Manager.Cancel(SessionTag(connectionId, sessionId), 4201); }
        catch { /* Android notification availability must not block local removal. */ }
    }

    private static void ShowResult(string connectionId, string sessionId, string title, string summary, string? failure)
    {
        if (Foreground && CurrentPage?.IsViewingCompletion(connectionId, sessionId) == true) return;
        try
        {
            EnsureChannel();
            if (!Manager.AreNotificationsEnabled()) return;
            string tag = SessionTag(connectionId, sessionId);
            var intent = new Intent(Context, typeof(MainActivity)).SetAction(OpenAction)
                .SetData(global::Android.Net.Uri.Parse("furtheragent://completion/" + tag))
                .SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop)
                .PutExtra(ConnectionExtra, connectionId).PutExtra(SessionExtra, sessionId).PutExtra(FailureExtra, failure is not null);
            var open = PendingIntent.GetActivity(Context, 0, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            var builder = new Notification.Builder(Context, Channel)
                .SetSmallIcon(global::Android.Resource.Drawable.StatNotifyChat)
                .SetContentTitle(title).SetContentText(summary)
                .SetContentIntent(open).SetAutoCancel(true).SetCategory(Notification.CategoryStatus)
                .SetVisibility(NotificationVisibility.Private);
            if (failure is not null) builder.SetStyle(new Notification.BigTextStyle().BigText(failure));
            // Replace a previous completion for the same device/session; never replace the keepalive notification.
            Manager.Notify(tag, 4201, builder.Build());
        }
        catch { /* Notification delivery must not terminate the connection's event dispatcher. */ }
    }

    public static void ShowMailbox(string profileId, string name, string text)
    {
        if (Foreground && MailboxRuntime.ViewingProfile == profileId) return;
        try
        {
            EnsureChannel();
            if (!Manager.AreNotificationsEnabled()) return;
            var intent = new Intent(Context, typeof(MainActivity)).SetAction(OpenMailboxAction)
                .SetData(global::Android.Net.Uri.Parse("furtheragent://mailbox/" + profileId))
                .SetFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop).PutExtra(ConnectionExtra, profileId);
            var open = PendingIntent.GetActivity(Context, 1, intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
            string preview = text.Replace('\r', ' ').Replace('\n', ' ');
            if (preview.Length > 120) preview = preview[..120] + "…";
            var notification = new Notification.Builder(Context, MailboxChannel)
                .SetSmallIcon(global::Android.Resource.Drawable.StatNotifyChat)
                .SetContentTitle(name + " · 新留言").SetContentText(preview)
                .SetContentIntent(open).SetAutoCancel(true).SetCategory(Notification.CategoryMessage)
                .SetVisibility(NotificationVisibility.Private).Build();
            Manager.Notify("mailbox-" + profileId, 4202, notification);
        }
        catch { /* A refused notification never interrupts mailbox delivery. */ }
    }
    public static void ClearMailboxPending(string id) { if (PendingMailbox == id) PendingMailbox = null; }

    public static void ReceiveIntent(Intent? intent)
    {
        if (intent?.Action == OpenMailboxAction)
        {
            string? id = intent.GetStringExtra(ConnectionExtra);
            intent.RemoveExtra(ConnectionExtra); intent.SetAction(null);
            if (id is { Length: 64 } && id.All(char.IsAsciiHexDigit)) PendingMailbox = id;
            return;
        }
        if (intent?.Action != OpenAction) return;
        string? connection = intent.GetStringExtra(ConnectionExtra), session = intent.GetStringExtra(SessionExtra);
        bool failed = intent.GetBooleanExtra(FailureExtra, false);
        intent.RemoveExtra(ConnectionExtra); intent.RemoveExtra(SessionExtra); intent.RemoveExtra(FailureExtra); intent.SetAction(null);
        if (connection is not { Length: 64 } || !connection.All(char.IsAsciiHexDigit)
            || string.IsNullOrWhiteSpace(session) || session.Length > 2048) return;
        Pending = new(connection, session, failed);
        // Activation and the page timer consume this for both existing and cold-start Activities.
    }

    public static void Clear(Target target) { if (ReferenceEquals(Pending, target)) Pending = null; }
    public static void CancelPending() => Pending = null;
}
