using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Synapse.Desktop;

/// <summary>
/// Lightweight native WPF FlowDocument renderer for AI chat replies.
/// Supports **bold**, `inline code`, # headings, bullet/numbered lists, and ``` code fences
/// with full native text selection & copy — zero WebView/third-party dependency.
/// </summary>
public static partial class MarkdownFlowDocumentBuilder
{
    private static readonly Brush TextMain = Freeze(new SolidColorBrush(Color.FromRgb(232, 237, 245)));
    private static readonly Brush TextHeading = Freeze(new SolidColorBrush(Color.FromRgb(248, 250, 252)));
    private static readonly Brush TextMuted = Freeze(new SolidColorBrush(Color.FromRgb(148, 163, 184)));
    private static readonly Brush CodeBg = Freeze(new SolidColorBrush(Color.FromRgb(15, 20, 30)));
    private static readonly Brush CodeFg = Freeze(new SolidColorBrush(Color.FromRgb(165, 214, 255)));
    private static readonly Brush CodeBorder = Freeze(new SolidColorBrush(Color.FromRgb(45, 58, 79)));
    private static readonly FontFamily MonoFont = new("Cascadia Code, Consolas, Courier New");

    public static FlowDocument Build(string? markdown)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            FontSize = 13,
            Foreground = TextMain,
            LineHeight = 21
        };

        if (string.IsNullOrEmpty(markdown)) return doc;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        bool inCodeFence = false;
        var codeBuffer = new List<string>();

        foreach (var raw in lines)
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCodeFence)
                {
                    inCodeFence = true;
                    codeBuffer.Clear();
                }
                else
                {
                    AddCodeBlock(doc, string.Join("\n", codeBuffer));
                    inCodeFence = false;
                    codeBuffer.Clear();
                }
                continue;
            }

            if (inCodeFence)
            {
                codeBuffer.Add(raw);
                continue;
            }

            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                var p = CreateParagraph(new Thickness(0, 2, 0, 5));
                p.BorderBrush = CodeBorder;
                p.BorderThickness = new Thickness(3, 0, 0, 0);
                p.Padding = new Thickness(10, 2, 0, 2);
                p.Foreground = TextMuted;
                AppendInlineMarkdown(p.Inlines, trimmed[2..]);
                doc.Blocks.Add(p);
                continue;
            }

            var hMatch = HeadingRegex().Match(trimmed);
            if (hMatch.Success)
            {
                var level = hMatch.Groups[1].Value.Length;
                var p = CreateParagraph(new Thickness(0, level == 1 ? 8 : 6, 0, 3));
                p.FontSize = level switch { 1 => 16, 2 => 14.5, _ => 13.5 };
                p.FontWeight = FontWeights.SemiBold;
                p.Foreground = TextHeading;
                AppendInlineMarkdown(p.Inlines, hMatch.Groups[2].Value);
                doc.Blocks.Add(p);
                continue;
            }

            var bMatch = BulletRegex().Match(trimmed);
            if (bMatch.Success)
            {
                var p = CreateParagraph(new Thickness(10, 1, 0, 3));
                p.TextIndent = -10;
                p.Inlines.Add(new Run("• ") { Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250)), FontWeight = FontWeights.Bold });
                AppendInlineMarkdown(p.Inlines, bMatch.Groups[1].Value);
                doc.Blocks.Add(p);
                continue;
            }

            var nMatch = NumberRegex().Match(trimmed);
            if (nMatch.Success)
            {
                var p = CreateParagraph(new Thickness(8, 2, 0, 3));
                p.Inlines.Add(new Run(nMatch.Groups[1].Value + " ") { Foreground = new SolidColorBrush(Color.FromRgb(129, 140, 248)), FontWeight = FontWeights.SemiBold });
                AppendInlineMarkdown(p.Inlines, nMatch.Groups[2].Value);
                doc.Blocks.Add(p);
                continue;
            }

            var body = CreateParagraph(new Thickness(0, 1, 0, 5));
            AppendInlineMarkdown(body.Inlines, raw);
            doc.Blocks.Add(body);
        }

        if (inCodeFence && codeBuffer.Count > 0)
            AddCodeBlock(doc, string.Join("\n", codeBuffer));

        return doc;
    }

    private static void AddCodeBlock(FlowDocument doc, string code)
    {
        var p = new Paragraph(new Run(code))
        {
            FontFamily = MonoFont,
            FontSize = 12,
            Foreground = CodeFg,
            Background = CodeBg,
            BorderBrush = CodeBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 4, 0, 6)
        };
        doc.Blocks.Add(p);
    }

    private static Paragraph CreateParagraph(Thickness margin) => new()
    {
        Margin = margin,
        LineHeight = 21
    };

    private static void AppendInlineMarkdown(InlineCollection inlines, string text)
    {
        int pos = 0;
        foreach (Match m in InlineTokenRegex().Matches(text))
        {
            if (m.Index > pos)
                inlines.Add(new Run(text[pos..m.Index]));

            if (m.Groups["bold"].Success)
            {
                inlines.Add(new Run(m.Groups["bold"].Value)
                {
                    FontWeight = FontWeights.Bold,
                    Foreground = TextHeading
                });
            }
            else if (m.Groups["code"].Success)
            {
                inlines.Add(new Run($" {m.Groups["code"].Value} ")
                {
                    FontFamily = MonoFont,
                    FontSize = 12,
                    Background = CodeBg,
                    Foreground = CodeFg
                });
            }
            pos = m.Index + m.Length;
        }
        if (pos < text.Length)
            inlines.Add(new Run(text[pos..]));
    }

    private static T Freeze<T>(T brush) where T : Freezable
    {
        brush.Freeze();
        return brush;
    }

    [GeneratedRegex(@"^(#{1,3})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^[-*•]\s+(.+)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"^(\d+[\.\)、])\s*(.+)$")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`")]
    private static partial Regex InlineTokenRegex();
}
