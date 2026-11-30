namespace FurtherAgent.Core;

public static class ChatFilePreview
{
    public const string AttachmentPrefix = "preview/";

    public static bool IsGif(string name) => string.Equals(Path.GetExtension(name), ".gif", StringComparison.OrdinalIgnoreCase);

    public static bool IsHtml(string name) => Path.GetExtension(name).ToLowerInvariant() is ".html" or ".htm";

    public static bool IsSupported(string name) => ImageThumbnail.Supported(name) || IsHtml(name);

    public static bool RequiresClick(RemoteFile file) => file.Id.StartsWith(AttachmentPrefix, StringComparison.Ordinal) ||
        IsGif(file.Name) || IsHtml(file.Name);
}
