using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FurtherAgent.Core;

/// <summary>Registers files explicitly referenced by assistant messages in a Codex conversation.</summary>
internal sealed partial class ChatImageFiles(string? generatedImagesRoot = null)
{
    private const int MaxRegisteredFiles = 200;
    internal const string Prefix = "image/";
    private FileIndex? current;

    internal SessionView Project(SessionView view)
    {
        var workspace = LocalPath(view.Cwd);
        if (workspace is null || Path.TrimEndingDirectorySeparator(workspace) == Path.GetPathRoot(workspace))
            workspace = null;
        var generatedImages = generatedImagesRoot is not null && Guid.TryParseExact(view.Id, "D", out _)
            ? LocalPath(Path.Combine(generatedImagesRoot, view.Id))
            : null;
        if (workspace is null && generatedImages is null)
        {
            Volatile.Write(ref current, null);
            return view;
        }

        var files = new Dictionary<string, RemoteFile>(StringComparer.Ordinal);
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var messages = view.Messages.ToArray();
        for (int i = messages.Length - 1; i >= 0; i--)
        {
            var entry = messages[i];
            if (ChatPresentation.Kind(entry) != "assistant" || !entry.Text.Contains("](", StringComparison.Ordinal)) continue;
            var text = MarkdownTokens().Replace(entry.Text, ProjectFile);
            if (text != entry.Text) messages[i] = entry with { Text = text };
        }

        Volatile.Write(ref current, new FileIndex(view.Id, paths));
        return files.Count == 0 ? view : view with { Messages = messages.ToList(), OutputFiles = [.. view.OutputFiles ?? [], .. files.Values] };

        string ProjectFile(Match token)
        {
            if (!token.Groups["path"].Success) return token.Value;
            var target = token.Groups["path"].Value.Trim();
            if (target.StartsWith('<')) target = target[1..^1];
            var path = LocalPath(target, workspace, markdownTarget: true);
            if (path is null || !ChatFilePreview.IsSupported(path)) return token.Value;

            string? relative = RelativeInside(workspace, path);
            if (relative is null && !ChatFilePreview.IsHtml(path) && RelativeInside(generatedImages, path) is { } generated)
                relative = "generated:" + generated;
            if (relative is null) return token.Value;

            bool inlineImage = token.Groups["image"].Success && ImageThumbnail.Supported(path) && !ChatFilePreview.IsGif(path);
            string key = OperatingSystem.IsWindows() ? relative.ToUpperInvariant() : relative;
            string id = (inlineImage ? Prefix : ChatFilePreview.AttachmentPrefix) +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
            if (!files.ContainsKey(id))
            {
                if (files.Count >= MaxRegisteredFiles || ReadableFile(path) is not { } info) return token.Value;
                files.Add(id, new RemoteFile(id, info.Name, info.Length, Version: FileTransferStore.VersionOf(info)));
                paths.Add(id, path);
            }
            return $"{(inlineImage ? "!" : "")}[{token.Groups["alt"].Value}](attachment:{Uri.EscapeDataString(id)})";
        }
    }

    internal string? Resolve(string session, string id)
    {
        var index = Volatile.Read(ref current);
        if (index is null || index.Session != session || !index.Paths.TryGetValue(id, out var path)) return null;
        return ReadableFile(path) is null ? null : path;
    }

    private static string? RelativeInside(string? root, string path)
    {
        if (root is null) return null;
        string relative = Path.GetRelativePath(root, path);
        return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative) ? null : relative;
    }

    private static string? LocalPath(string path, string? workspace = null, bool markdownTarget = false)
    {
        try
        {
            if (markdownTarget && path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(path, UriKind.Absolute, out var uri) || !uri.IsFile ||
                    (uri.Host.Length != 0 && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))) return null;
                path = uri.AbsolutePath;
            }
            if (markdownTarget) path = Uri.UnescapeDataString(path);
            if (string.IsNullOrWhiteSpace(path)) return null;

            // Codex Desktop uses Markdown links such as /D:/project/validation/image.png.
            if (OperatingSystem.IsWindows())
            {
                path = path.Replace('\\', '/');
                if (path is ['/', '/', '?', '/', var extendedDrive, ':', '/', ..] && char.IsAsciiLetter(extendedDrive))
                    path = path[4..];
                if (path is ['/', var drive, ':', '/', ..] && char.IsAsciiLetter(drive)) path = path[1..];
                bool drivePath = path is [var letter, ':', '/', ..] && char.IsAsciiLetter(letter);
                if (path.IndexOf(':', drivePath ? 2 : 0) >= 0) return null;
            }
            else if (path.Contains(':')) return null;

            if (path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith("\\\\", StringComparison.Ordinal)) return null;
            if (Path.IsPathFullyQualified(path)) return Path.GetFullPath(path);
            return workspace is not null && !Path.IsPathRooted(path) ? Path.GetFullPath(path, workspace) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException or IOException) { return null; }
    }

    private static FileInfo? ReadableFile(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is <= 0 or > FileTransferStore.MaxFileBytes ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            // Check the directory chain too, including the workspace itself.
            for (var dir = file.Directory; dir is not null; dir = dir.Parent)
                if ((File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0) return null;
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Consume code spans and fenced blocks without treating their contents as attachments.
    [GeneratedRegex(@"(?m)^[ \t]{0,3}(?<fence>`{3,}|~{3,})[^\r\n]*(?:\r?\n)[\s\S]*?(?:^[ \t]{0,3}\k<fence>[`~]*[ \t]*\r?$|\z)|(?<ticks>`+)[^\r\n]*?\k<ticks>(?!`)|(?<![!\\])(?<image>!)?\[(?<alt>[^\]\r\n]*)\]\([ \t]*(?<path><[^>\r\n]+>|(?:[^()\r\n]|\([^()\r\n]*\))+?)[ \t]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownTokens();

    private sealed record FileIndex(string Session, Dictionary<string, string> Paths);
}
