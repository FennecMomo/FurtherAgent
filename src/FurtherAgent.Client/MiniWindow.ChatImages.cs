using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FurtherAgent.Core;

namespace FurtherAgent.Client;

internal sealed partial class MiniWindow
{
    private readonly DownloadedAttachments? chatImages;
    private readonly string? legacyImageScope;
    private readonly Dictionary<string, Window> imagePreviews = new(StringComparer.Ordinal);
    private IReadOnlyList<RemoteFile>? imageFiles;

    private bool UpdateChatImageContext(SessionView sessionView)
    {
        if (chatImages is null) return false;
        var files = sessionView.OutputFiles;
        if (ReferenceEquals(files, imageFiles) ||
            (files is not null && imageFiles is not null && files.SequenceEqual(imageFiles))) return false;
        imageFiles = files;
        return true;
    }

    private FrameworkElement? CreateChatImageVisual(MarkdownView.Attachment attachment)
    {
        if (chatImages is null || RemoteFileReferences.Resolve(imageFiles, attachment.Reference) is not { } file ||
            !ChatFilePreview.IsSupported(file.Name)) return null;

        bool requireOriginal = !attachment.InlineImage || ChatFilePreview.RequiresClick(file);
        return DesktopChatFilePreview.CreateButton(attachment, file, () => DesktopChatFilePreview.UseExternalViewer(file)
            ? OpenChatFileAsync(file) : ShowChatImageAsync(file, requireOriginal));
    }

    private async Task ShowChatImageAsync(RemoteFile file, bool requireOriginal)
    {
        if (closed) return;
        string key = DownloadedAttachments.Key(submissionKey.Device, sessionId, file);
        if (imagePreviews.TryGetValue(key, out var opened)) { opened.Activate(); return; }

        var status = new TextBlock { Text = "正在加载图片…", Margin = new Thickness(16), TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var preview = new Window
        {
            Owner = this, Title = file.Name + " · 图片预览", Content = status,
            Width = 520, Height = 400, MinWidth = 240, MinHeight = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Topmost = true
        };
        preview.KeyDown += (_, e) => { if (e.Key == Key.Escape) preview.Close(); };
        imagePreviews.Add(key, preview);
        preview.Closed += (_, _) => imagePreviews.Remove(key);
        using var load = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        void Cancel(object? sender, EventArgs e) => load.Cancel();
        preview.Closed += Cancel;
        try
        {
            preview.Show();
            var bitmap = await LoadChatImageAsync(key, file, requireOriginal, load.Token);
            load.Token.ThrowIfCancellationRequested();
            preview.Content = new Image { Source = bitmap, Stretch = Stretch.Uniform };
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex)
        {
            status.Text = "无法预览图片：" + ex.Message;
            if (!preview.IsVisible) { imagePreviews.Remove(key); SetStatus(status.Text); }
        }
        finally { preview.Closed -= Cancel; }
    }

    private async Task OpenChatFileAsync(RemoteFile file)
    {
        if (closed) return;
        var ct = lifetime.Token;
        string key = DownloadedAttachments.Key(submissionKey.Device, sessionId, file);
        try
        {
            string path = await FindChatPreviewAsync(key, file, ct)
                ?? await DesktopChatFilePreview.DownloadAsync(chatImages!, key, ChatPreviewTransfer(), sessionId, file, ct: ct);
            ct.ThrowIfCancellationRequested();
            DesktopChatFilePreview.OpenWithSystemViewer(path);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed) SetStatus("无法打开文件：" + ex.Message); }
    }

    private async Task<string?> FindChatPreviewAsync(string key, RemoteFile file, CancellationToken ct)
    {
        var cache = chatImages!;
        string? path = DesktopChatFilePreview.CachedPath(file, await cache.FindOrWaitAsync(key, ct));
        if (path is null && legacyImageScope is not null)
            path = DesktopChatFilePreview.CachedPath(file, cache.Find(DownloadedAttachments.Key(legacyImageScope, sessionId, file)));
        return path;
    }

    private FileTransferClient ChatPreviewTransfer()
    {
        var peer = SessionReady && agent?.CanFiles == true ? attachedPeer : null;
        return new FileTransferClient(peer ?? throw new IOException("会话暂未连接，请连接后重试。"));
    }

    private async Task<BitmapSource> LoadChatImageAsync(string key, RemoteFile file, bool requireOriginal, CancellationToken ct)
    {
        string? path = await FindChatPreviewAsync(key, file, ct);
        if (path is null)
        {
            var transfer = ChatPreviewTransfer();
            if (!requireOriginal && file.Size is <= 0 or > DownloadedAttachments.MaxPrefetchedImageBytes)
            {
                if (!ImageThumbnail.CanRequest(agent)) throw new IOException("接入端暂未提供这张图片的预览。");
                return MainWindow.ReadThumbnailBitmap(await transfer.ThumbnailAsync(sessionId, file.Id, ct));
            }
            path = await DesktopChatFilePreview.DownloadAsync(chatImages!, key, transfer, sessionId, file, ct: ct);
        }
        return await Task.Run(() => MainWindow.ReadPreviewBitmap(path, 1200, 900), ct).ConfigureAwait(false);
    }
}
