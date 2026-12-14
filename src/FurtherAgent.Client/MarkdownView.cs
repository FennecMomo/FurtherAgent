using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace FurtherAgent.Client;

// Native WPF text only: no HTML renderer, remote image fetches or embedded scripts.
public sealed class MarkdownView : RichTextBox
{
    private const string InlinePattern = @"(`[^`]+`|!?\[[^\]]*\]\([^\r\n)]+\)|MEDIA:[^\s]+|attachment:[^\s]+|\*\*[^*]+\*\*|__[^_]+__|~~[^~]+~~|\*[^*]+\*|(?<!\w)_[^_]+_(?!\w))";
    public readonly record struct Attachment(string Reference, string? Label = null, bool InlineImage = true);

    private static Attachment? ReadAttachment(string token)
    {
        if (token.StartsWith('`')) return null;
        if (token.StartsWith("MEDIA:", StringComparison.Ordinal)) return new(token[6..]);
        if (token.StartsWith("attachment:", StringComparison.Ordinal)) return new(token);
        int split = token.IndexOf("](", StringComparison.Ordinal);
        if (split < 0) return null;
        bool image = token.StartsWith('!');
        return new(token[(split + 2)..^1], token[(image ? 2 : 1)..split], image);
    }
    public static IEnumerable<Attachment> Attachments(string markdown)
    {
        bool fenced = false;
        foreach (string line in markdown.Replace("\r", "").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```")) { fenced = !fenced; continue; }
            if (fenced) continue;
            foreach (Match match in Regex.Matches(line, InlinePattern))
                if (ReadAttachment(match.Value) is { } attachment) yield return attachment;
        }
    }
    static MarkdownView() => VisualTheme.IsCodexProperty.OverrideMetadata(typeof(MarkdownView),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits, (d, _) => ((MarkdownView)d).Refresh()));
    public Func<Attachment, FrameworkElement?>? AttachmentFactory { get; init; }
    internal bool LimitLength { get; init; } = true;
    internal bool IsMiniTranscript { get; init; }
    internal const double MiniParagraphGap = 6;
    internal const double MiniLineHeight = 20;
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(nameof(Markdown), typeof(string), typeof(MarkdownView),
        new PropertyMetadata("", (d, _) => ((MarkdownView)d).Refresh()));
    public string Markdown { get => (string)GetValue(MarkdownProperty); set => SetValue(MarkdownProperty, value); }
    public MarkdownView()
    {
        Loaded += (_, _) => Refresh();
        IsReadOnly = true; IsDocumentEnabled = true; BorderThickness = new Thickness(0); Background = Brushes.Transparent;
        Padding = new Thickness(0); VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
    }
    internal void RefreshAttachmentVisuals() => Refresh();

    private void Refresh()
    {
        bool codex = VisualTheme.GetIsCodex(this);
        var doc = new FlowDocument { PagePadding = new Thickness(0), TextAlignment = codex ? TextAlignment.Left : TextAlignment.Justify, FontFamily = codex ? VisualTheme.CodexFont : new FontFamily("Microsoft YaHei UI"), FontSize = codex ? 14 : 13,
            Language = System.Windows.Markup.XmlLanguage.GetLanguage(codex ? "zh-CN" : Language.IetfLanguageTag),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(codex ? "#202123" : "#202C32")), LineStackingStrategy = codex ? LineStackingStrategy.BlockLineHeight : LineStackingStrategy.MaxHeight, LineHeight = codex ? 23 : double.NaN };
        string text = Markdown ?? "";
        if (LimitLength && text.Length > 30000) text = text[..30000] + "\n[显示已截断]";
        string[] lines = text.Replace("\r", "").Split('\n');
        bool fenced = false; var code = new System.Text.StringBuilder(); Table? table = null;
        foreach (string line in lines)
        {
            if (!fenced && line.Trim().StartsWith('|') && line.Trim().EndsWith('|'))
            {
                if (Regex.IsMatch(line, @"^[\s|:\-]+$")) continue;
                if (table is null) { table = new Table { CellSpacing = 0, Margin = new Thickness(0, 6, 0, 10) }; table.RowGroups.Add(new TableRowGroup()); doc.Blocks.Add(table); }
                var row = new TableRow();
                foreach (string cell in line.Trim().Trim('|').Split('|').Take(20))
                {
                    var para = new Paragraph { Margin = new Thickness(0) }; InlineText(para, cell.Trim());
                    row.Cells.Add(new TableCell(para) { BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(.5), Padding = new Thickness(8, 5, 8, 5) });
                }
                table.RowGroups[0].Rows.Add(row); continue;
            }
            table = null;
            if (line.TrimStart().StartsWith("```"))
            {
                if (fenced) { AddCode(doc, code.ToString()); code.Clear(); }
                fenced = !fenced; continue;
            }
            if (fenced) { code.AppendLine(line); continue; }
            if (line.Trim().Length == 0)
            {
                // A blank line ends a compact list; retain separation from the next paragraph.
                if (!IsMiniTranscript && doc.Blocks.LastBlock is Paragraph { Tag: "list" } lastList)
                    lastList.Margin = new Thickness(12, 0, 0, 9);
                continue;
            }
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 9) };
            string value = line;
            var heading = Regex.Match(line, @"^(#{1,6})\s+(.+)$");
            if (heading.Success)
            {
                int level = heading.Groups[1].Length;
                p.FontSize = doc.FontSize + (IsMiniTranscript ? (level == 1 ? 2 : 1) : Math.Max(1, 4 - level));
                p.Margin = new Thickness(0, 0, 0, 5);
                p.FontWeight = FontWeights.SemiBold;
                value = heading.Groups[2].Value;
            }
            else if (line.StartsWith(">")) { value = line[1..].TrimStart(); p.BorderThickness = new Thickness(3, 0, 0, 0); p.BorderBrush = Brushes.DarkSeaGreen; p.Padding = new Thickness(10, 0, 0, 0); }
            else if (Regex.IsMatch(line, @"^\s*[-*+]\s+\[[ xX]\]\s+"))
            {
                bool done = Regex.IsMatch(line, @"\[[xX]\]");
                value = Regex.Replace(line, @"^\s*[-*+]\s+\[[ xX]\]\s+", done ? "☑ " : "☐ ");
                p.Tag = "list"; p.Margin = new Thickness(12, 0, 0, 4);
            }
            else if (Regex.IsMatch(line, @"^\s*[-*+]\s+")) { value = Regex.Replace(line, @"^\s*[-*+]\s+", "• "); p.Tag = "list"; p.Margin = new Thickness(12, 0, 0, 4); }
            else if (Regex.IsMatch(line, @"^\s*\d+[.)]\s+")) { value = line.TrimStart(); p.Tag = "list"; p.Margin = new Thickness(12, 0, 0, 4); }
            else if (line.Trim() is "---" or "***") { p.BorderThickness = new Thickness(0, 0, 0, 1); p.BorderBrush = Brushes.LightGray; value = ""; }
            InlineText(p, value); doc.Blocks.Add(p);
        }
        if (code.Length > 0) AddCode(doc, code.ToString());
        if (IsMiniTranscript)
        {
            doc.LineHeight = MiniLineHeight;
            foreach (Block block in doc.Blocks)
                block.Margin = new Thickness(block.Margin.Left, block == doc.Blocks.FirstBlock ? 0 : MiniParagraphGap, 0, 0);
        }
        else if (doc.Blocks.LastBlock is { } last)
        {
            var margin = last.Margin;
            last.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 0);
        }
        Document = doc;
    }
    private static void AddCode(FlowDocument doc, string value) => doc.Blocks.Add(new Paragraph(new Run(value.TrimEnd('\n')))
    { FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), Background = new SolidColorBrush(Color.FromRgb(243, 245, 247)), Padding = new Thickness(10), Margin = new Thickness(0, 6, 0, 10) });
    private void InlineText(Paragraph paragraph, string value)
    {
        var output = paragraph.Inlines;
        int offset = 0;
        foreach (Match m in Regex.Matches(value, InlinePattern))
        {
            output.Add(new Run(value[offset..m.Index])); string token = m.Value;
            var attachment = ReadAttachment(token) is { } reference ? AttachmentFactory?.Invoke(reference) : null;
            if (attachment is not null)
            {
                // An inline preview can grow after the placeholder has already been measured.
                paragraph.LineStackingStrategy = LineStackingStrategy.MaxHeight;
                paragraph.LineHeight = double.NaN;
                output.Add(new InlineUIContainer(attachment) { BaselineAlignment = BaselineAlignment.Center });
            }
            else if (token.StartsWith('`')) output.Add(new Run(token[1..^1]) { FontFamily = new FontFamily("Consolas"), Background = Brushes.Gainsboro });
            else if (token.StartsWith("**") || token.StartsWith("__")) output.Add(new Bold(new Run(token[2..^2])));
            else if (token.StartsWith("~~")) output.Add(new Run(token[2..^2]) { TextDecorations = TextDecorations.Strikethrough });
            else if (token.StartsWith('*') || token.StartsWith('_')) output.Add(new Italic(new Run(token[1..^1])));
            else
            {
                int split = token.IndexOf("](", StringComparison.Ordinal);
                if (split >= 0 && !token.StartsWith('!') && Uri.TryCreate(token[(split + 2)..^1], UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    var link = new Hyperlink(new Run(token[1..split])) { NavigateUri = uri, ToolTip = uri.ToString() };
                    link.RequestNavigate += (_, e) => { try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { } e.Handled = true; };
                    output.Add(link);
                }
                else output.Add(new Run(token));
            }
            offset = m.Index + m.Length;
        }
        output.Add(new Run(value[offset..]));
    }
}
