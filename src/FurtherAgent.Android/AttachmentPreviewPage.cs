using FurtherAgent.Core;

namespace FurtherAgent.AndroidApp;

internal sealed class AttachmentPreviewPage : ContentPage
{
    private readonly Image picture;
    private readonly bool animated;

    public AttachmentPreviewPage(string path, Func<Task> openExternal)
    {
        Title = Path.GetFileName(path);
        animated = ChatFilePreview.IsGif(path);
        Ui.Theme(this);
        picture = new Image { Source = ImageSource.FromFile(path), Aspect = Aspect.AspectFit };
        SemanticProperties.SetDescription(picture, Title);
        picture.Loaded += (_, _) => picture.IsAnimationPlaying = animated;
        Content = new Grid { Padding = 12, Children = { picture } };

        var external = new ToolbarItem { Text = "外部打开" };
        external.Clicked += async (_, _) => await ActAsync(openExternal);
        var share = new ToolbarItem { Text = "保存或分享" };
        share.Clicked += async (_, _) => await ActAsync(() => Share.Default.RequestAsync(new ShareFileRequest
        { Title = "保存或分享文件", File = new ShareFile(path) }));
        ToolbarItems.Add(external);
        ToolbarItems.Add(share);
    }

    // Large originals remain available to an external viewer without decoding them in the app.
    public static Task<bool> CanDisplayAsync(string path) => Task.Run(() =>
    {
        try
        {
            if (new FileInfo(path).Length > 20L * 1024 * 1024) return false;
            using var input = File.OpenRead(path);
            var info = StbImageSharp.ImageInfo.FromStream(input);
            return info is { Width: > 0 and <= 16384, Height: > 0 and <= 16384 } &&
                (long)info.Value.Width * info.Value.Height <= 40000000;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { return false; }
    });

    protected override void OnAppearing()
    {
        base.OnAppearing();
        picture.IsAnimationPlaying = animated;
    }

    protected override void OnDisappearing()
    {
        picture.IsAnimationPlaying = false;
        base.OnDisappearing();
    }

    private async Task ActAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { await DisplayAlertAsync("无法打开文件", ex.Message, "知道了"); }
    }
}
