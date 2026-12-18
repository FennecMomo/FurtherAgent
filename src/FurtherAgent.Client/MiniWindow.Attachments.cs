using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FurtherAgent.Core;

namespace FurtherAgent.Client;

internal sealed partial class MiniWindow
{
    private const int MaxPastedImages = FileTransferStore.MaxAttachments;
    private readonly RowDefinition composerRow = new() { Height = new GridLength(64), MinHeight = 56 };
    private readonly StackPanel imageStrip = new() { Orientation = Orientation.Horizontal };
    private readonly List<PastedImage> pastedImages = [];
    private ScrollViewer? imageStripScroll;
    private bool preparingImages;
    private Task pastePreparation = Task.CompletedTask;
    private Task sendingTask = Task.CompletedTask;

    private sealed class PastedImage(string path, string label, string? directory = null)
    {
        public string Path { get; } = path;
        public string Label { get; } = label;
        public string? Directory { get; } = directory;
        public string? RemoteId { get; set; }
    }

    private void InitializePastedImages(Grid input)
    {
        input.RowDefinitions.Add(new() { Height = GridLength.Auto });
        input.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(composer, 1);
        Grid.SetRow(send, 1);
        var strip = new ScrollViewer
        {
            Content = imageStrip, Height = 28, Margin = new Thickness(0, 0, 0, 4), Visibility = Visibility.Collapsed,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        strip.PreviewMouseWheel += (_, e) =>
        {
            strip.ScrollToHorizontalOffset(strip.HorizontalOffset - e.Delta);
            e.Handled = true;
        };
        imageStripScroll = strip;
        Grid.SetColumnSpan(strip, 2);
        input.Children.Add(strip);
        DesktopAttachmentPaste.Bind(composer, TryPasteImageData, ex => SetStatus("无法粘贴图片：" + ex.Message));
    }

    private bool TryPasteImageData(IDataObject data)
    {
        var paths = data.GetDataPresent(DataFormats.FileDrop, false) ? data.GetData(DataFormats.FileDrop, false) as string[] : null;
        if (paths is not { Length: > 0 } || !paths.All(DesktopAttachmentPaste.IsImageFile)) paths = [];
        else paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0 && !DesktopAttachmentPaste.HasBitmap(data)) return false;
        if (closed || preparingImages || sending || !SessionReady || view?.CanSend != true || agent?.CanFiles != true)
        {
            SetStatus("请先打开支持图片的会话，并等待当前操作结束。");
            return true;
        }
        if (pastedImages.Count + Math.Max(paths.Length, 1) > MaxPastedImages)
        {
            SetStatus($"每条消息最多 {MaxPastedImages} 张图片。");
            return true;
        }
        // Read the clipboard before the paste event returns. Encode or copy only local data here.
        BitmapSource? bitmap = paths.Length == 0 ? DesktopAttachmentPaste.ReadBitmap(data) : null;
        pastePreparation = PreparePastedImagesAsync(bitmap, paths, lifetime.Token);
        return true;
    }

    private async Task PreparePastedImagesAsync(BitmapSource? bitmap, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var staged = new List<PastedImage>();
        preparingImages = true;
        RefreshSendAction();
        try
        {
            if (bitmap is not null)
            {
                var image = new PastedImage(DesktopAttachmentPaste.NewPngPath(), "剪贴板图片");
                staged.Add(image);
                await DesktopAttachmentPaste.WritePngAsync(bitmap, image.Path, ct);
                if (new FileInfo(image.Path).Length > FileTransferStore.MaxFileBytes) throw new IOException("单张图片最多 100 MiB。");
            }
            foreach (string path in paths)
            {
                if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new IOException("剪贴板中的图片文件已不可用。");
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
                if (input.Length > FileTransferStore.MaxFileBytes) throw new IOException("单张图片最多 100 MiB。");
                string directory = Directory.CreateTempSubdirectory("FurtherAgent-image-").FullName;
                string name = Path.GetFileName(path);
                var image = new PastedImage(Path.Combine(directory, name), name, directory);
                staged.Add(image);
                await using var output = new FileStream(image.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                await input.CopyToAsync(output, ct);
            }
            ct.ThrowIfCancellationRequested();
            pastedImages.AddRange(staged);
            staged.Clear();
            RenderPastedImages();
            SetStatus($"已添加 {pastedImages.Count} 张待发送图片。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed) SetStatus("无法粘贴图片：" + ex.Message); }
        finally
        {
            foreach (var image in staged) DeletePastedImage(image);
            preparingImages = false;
            if (!closed) RefreshSendAction();
        }
    }

    private void RenderPastedImages()
    {
        imageStrip.Children.Clear();
        bool hasImages = pastedImages.Count > 0;
        if (imageStripScroll is not null) imageStripScroll.Visibility = hasImages ? Visibility.Visible : Visibility.Collapsed;
        composerRow.MinHeight = hasImages ? 88 : 56;
        UpdateContextHeight();
        foreach (var image in pastedImages)
        {
            var chip = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 6, 0), Background = Brushes.WhiteSmoke };
            chip.Children.Add(new TextBlock
            {
                Text = SessionInfo.FormatListLabel(image.Label), TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 110, Margin = new Thickness(5, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center
            });
            var remove = new Button { Content = "×", Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(0), Height = 23 };
            AutomationProperties.SetName(remove, "移除 " + image.Label);
            remove.Click += (_, _) =>
            {
                if (sending || !pastedImages.Remove(image)) return;
                DeletePastedImage(image);
                RenderPastedImages();
                RefreshSendAction();
                composer.Focus();
            };
            chip.Children.Add(remove);
            imageStrip.Children.Add(chip);
        }
        imageStripScroll?.ScrollToRightEnd();
    }

    private void UpdateContextHeight()
    {
        if (!collapsed) contextRow.MaxHeight = Math.Max(40, surface.ActualHeight - (pastedImages.Count == 0 ? 96 : 120));
    }

    private void StartSending() { if (!sending) sendingTask = SendAsync(); }

    private async Task<string[]> UploadPastedImagesAsync(FileTransferClient files, CancellationToken ct)
    {
        var ids = new string[pastedImages.Count];
        for (int index = 0; index < pastedImages.Count; index++)
        {
            var image = pastedImages[index];
            if (image.RemoteId is null)
            {
                SetStatus($"正在上传图片 {index + 1}/{ids.Length}…");
                image.RemoteId = (await files.UploadAsync(sessionId, image.Path, ct: ct)).Id;
            }
            ids[index] = image.RemoteId;
        }
        return ids;
    }

    private void ClearPastedImages()
    {
        if (pastedImages.Count == 0) return;
        foreach (var image in pastedImages) DeletePastedImage(image);
        pastedImages.Clear();
        if (!closed) RenderPastedImages();
    }

    private static void DeletePastedImage(PastedImage image)
    {
        try
        {
            File.Delete(image.Path);
            if (image.Directory is { } directory) Directory.Delete(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
