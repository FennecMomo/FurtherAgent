using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using FurtherAgent.Core;

namespace FurtherAgent.Client;

internal static class DesktopAttachmentPaste
{
    private static readonly string[] PngFormats = ["PNG", "image/png"];

    public static void Bind(TextBox composer, Func<IDataObject, bool> handle, Action<Exception> report)
    {
        composer.PreviewKeyDown += (_, e) =>
        {
            if ((e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control ||
                 e.Key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift) && TryClipboard(handle, report)) e.Handled = true;
        };
        DataObject.AddPastingHandler(composer, (_, e) =>
        {
            if (TryHandle(() => handle(e.DataObject), report)) e.CancelCommand();
        });
    }

    public static bool TryClipboard(Func<IDataObject, bool> handle, Action<Exception> report) =>
        TryHandle(() => Clipboard.GetDataObject() is { } data && handle(data), report);

    private static bool TryHandle(Func<bool> handle, Action<Exception> report)
    {
        try { return handle(); }
        catch (Exception ex) { report(ex); return true; }
    }

    public static bool HasBitmap(IDataObject data) => data.GetDataPresent(DataFormats.Bitmap, true) ||
        PngFormats.Any(format => data.GetDataPresent(format, false));

    public static bool IsImageFile(string path) => ImageThumbnail.Supported(path) ||
        Path.GetExtension(path).ToLowerInvariant() is ".webp" or ".tif" or ".tiff" or ".ico" or ".avif" or ".heic" or ".heif" or ".svg";

    public static BitmapSource ReadBitmap(IDataObject data)
    {
        foreach (string format in PngFormats)
        {
            if (!data.GetDataPresent(format, false)) continue;
            var item = data.GetData(format, false);
            try
            {
                if (item is Stream stream && stream.CanSeek) return DecodePng(stream);
                if (item is byte[] bytes)
                {
                    using var png = new MemoryStream(bytes, writable: false);
                    return DecodePng(png);
                }
            }
            catch (Exception ex) when (ex is (FileFormatException or NotSupportedException) && data.GetDataPresent(DataFormats.Bitmap, true)) { }
        }
        if (data.GetData(DataFormats.Bitmap, true) is BitmapSource bitmap) return Snapshot(bitmap);
        throw new IOException("剪贴板图片格式无法读取，请保存图片后再粘贴文件。");
    }

    private static BitmapSource DecodePng(Stream stream)
    {
        long position = stream.Position;
        try
        {
            if (stream.Length > FileTransferStore.MaxFileBytes) throw new IOException("单张图片最多 100 MiB。");
            stream.Position = 0;
            var info = StbImageSharp.ImageInfo.FromStream(stream);
            if (info is not { } size) throw new FileFormatException("无法读取剪贴板图片。");
            CheckSize(size.Width, size.Height);
            stream.Position = 0;
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return Snapshot(decoder.Frames[0]);
        }
        finally { stream.Position = position; }
    }

    private static BitmapSource Snapshot(BitmapSource bitmap)
    {
        CheckSize(bitmap.PixelWidth, bitmap.PixelHeight);
        // A frozen BitmapFrame can still retain the clipboard decoder's original dispatcher.
        int stride = checked((bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 7) / 8);
        var pixels = new byte[checked(stride * bitmap.PixelHeight)];
        bitmap.CopyPixels(pixels, stride, 0);
        var copy = BitmapSource.Create(bitmap.PixelWidth, bitmap.PixelHeight, bitmap.DpiX, bitmap.DpiY,
            bitmap.Format, bitmap.Palette, pixels, stride);
        copy.Freeze();
        return copy;
    }

    private static void CheckSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 40_000_000)
            throw new IOException("图片超过 4000 万像素，请先缩小。");
    }

    public static string NewPngPath() => Path.Combine(Path.GetTempPath(), $"FurtherAgent-image-{Guid.NewGuid():N}.png");

    public static Task WritePngAsync(BitmapSource bitmap, string path, CancellationToken ct = default) => Task.Run(() =>
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        encoder.Save(output);
        if (output.Length > FileTransferStore.MaxFileBytes) throw new IOException("单张图片最多 100 MiB。");
    }, ct);
}
