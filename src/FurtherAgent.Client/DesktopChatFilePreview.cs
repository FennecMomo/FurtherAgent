using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FurtherAgent.Core;

namespace FurtherAgent.Client;

internal static class DesktopChatFilePreview
{
    public static Button CreateButton(MarkdownView.Attachment attachment, RemoteFile file, Func<Task> open)
    {
        string action = ChatFilePreview.IsHtml(file.Name) ? "打开网页" :
            ChatFilePreview.IsGif(file.Name) ? "预览 GIF" : "预览图片";
        string label = !attachment.InlineImage && !string.IsNullOrWhiteSpace(attachment.Label) ? attachment.Label : action;
        var button = new Button
        {
            Content = new TextBlock { Text = label, TextDecorations = TextDecorations.Underline },
            ToolTip = file.Name,
            Margin = new Thickness(0),
            Padding = new Thickness(1, 0, 1, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = SystemColors.HotTrackBrush,
            Cursor = Cursors.Hand
        };
        AutomationProperties.SetName(button, action + " · " + file.Name);
        button.Click += async (_, _) =>
        {
            if (!button.IsEnabled) return;
            button.IsEnabled = false;
            try { await open(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    public static bool UseExternalViewer(RemoteFile file) => ChatFilePreview.IsGif(file.Name) || ChatFilePreview.IsHtml(file.Name);

    public static string? CachedPath(RemoteFile file, string? path) =>
        !UseExternalViewer(file) || string.Equals(Path.GetExtension(path), Path.GetExtension(file.Name), StringComparison.OrdinalIgnoreCase)
            ? path : null;

    public static void OpenWithSystemViewer(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public static async Task<string> DownloadAsync(DownloadedAttachments cache, string key, FileTransferClient client, string session,
        RemoteFile file, IProgress<FileProgress>? progress = null, CancellationToken ct = default)
    {
        string path = cache.NewPath(file.Name);
        try
        {
            await client.DownloadPreviewAsync(session, file, path, progress, ct);
            cache.Remember(key, path);
            return path;
        }
        catch
        {
            try { File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)!); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
