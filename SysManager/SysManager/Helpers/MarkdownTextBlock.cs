// SysManager · MarkdownTextBlock — lightweight markdown-to-Inlines for TextBlock
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SysManager.Helpers;

/// <summary>
/// Attached property that parses simple GitHub-flavoured markdown and
/// populates a <see cref="TextBlock"/>'s <see cref="TextBlock.Inlines"/>
/// with formatted <see cref="Run"/>, <see cref="Bold"/>, and
/// <see cref="LineBreak"/> elements.
///
/// Supported syntax: ## headings, **bold**, - / * bullets, `code`,
/// blank-line paragraph breaks. Anything else is rendered as plain text.
/// <para>The lines of a paragraph, and the lines under a bullet, are read as one, as Markdown reads them: the
/// changelog the release notes come from is wrapped at a fixed width, and drawing each of its lines on its own broke
/// every paragraph at that width and showed the asterisks of a bold summary that ran onto a second line (#3257).</para>
/// </summary>
public static partial class MarkdownTextBlock
{
    public static readonly DependencyProperty MarkdownProperty =
        DependencyProperty.RegisterAttached(
            "Markdown",
            typeof(string),
            typeof(MarkdownTextBlock),
            new PropertyMetadata(null, OnMarkdownChanged));

    public static string? GetMarkdown(DependencyObject obj) => (string?)obj.GetValue(MarkdownProperty);
    public static void SetMarkdown(DependencyObject obj, string? value) => obj.SetValue(MarkdownProperty, value);

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.Inlines.Clear();

        var md = e.NewValue as string;
        if (string.IsNullOrWhiteSpace(md)) return;

        var isFirst = true;
        foreach (var block in Blocks(md))
        {
            // A blank line or a horizontal rule: a paragraph break, never text.
            if (block.Kind == BlockKind.Break)
            {
                if (!isFirst)
                    tb.Inlines.Add(new LineBreak());
                continue;
            }

            if (!isFirst)
                tb.Inlines.Add(new LineBreak());
            isFirst = false;

            switch (block.Kind)
            {
                case BlockKind.Code:
                    // Verbatim, monospace, no inline parsing.
                    tb.Inlines.Add(new Run(block.Text) { FontFamily = CodeFontFamily });
                    break;
                case BlockKind.Heading:
                    tb.Inlines.Add(new Bold(new Run(block.Text)));
                    break;
                case BlockKind.Bullet:
                    tb.Inlines.Add(new Run("  • "));
                    AddFormattedText(tb, block.Text);
                    break;
                default:
                    AddFormattedText(tb, block.Text);
                    break;
            }
        }
    }

    /// <summary>What a piece of the text is drawn as, each on a line of its own.</summary>
    private enum BlockKind { Break, Code, Heading, Bullet, Paragraph }

    /// <summary>A piece of the text: its kind, and its text with the marker that made it one taken off.</summary>
    private readonly record struct Block(BlockKind Kind, string Text);

    /// <summary>
    /// The text's pieces, in order. A line that is not blank, a rule, a heading, a bullet or inside a fence goes on the
    /// paragraph or bullet above it, joined by a space. A fence's lines are each a piece, and its markers none.
    /// </summary>
    private static List<Block> Blocks(string markdown)
    {
        List<Block> blocks = [];
        var inFence = false;
        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var trimmed = line.Trim();

            // ``` toggles a fence, with or without a language tag such as ```powershell.
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence)
                blocks.Add(new Block(BlockKind.Code, line));
            else if (trimmed.Length == 0 || IsHorizontalRule(trimmed))
                blocks.Add(new Block(BlockKind.Break, ""));
            else if (line.StartsWith('#'))
                blocks.Add(new Block(BlockKind.Heading, line.TrimStart('#').Trim()));
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
                blocks.Add(new Block(BlockKind.Bullet, trimmed.TrimStart('-', '*').Trim()));
            else if (blocks.Count > 0 && blocks[^1] is { Kind: BlockKind.Paragraph or BlockKind.Bullet } open)
                blocks[^1] = open with { Text = $"{open.Text} {trimmed}" };
            else
                blocks.Add(new Block(BlockKind.Paragraph, trimmed));
        }
        return blocks;
    }

    [GeneratedRegex(@"\*\*(.+?)\*\*|`([^`]+)`")]
    private static partial Regex InlineFormattingRegex();

    // A markdown horizontal rule: 3+ of the SAME char among -, *, _ (strict, so a real
    // sentence like "a - b" is not mistaken for a rule).
    private static bool IsHorizontalRule(string trimmed)
        => trimmed.Length >= 3
           && (trimmed.All(c => c == '-') || trimmed.All(c => c == '*') || trimmed.All(c => c == '_'));

    // Cached so that rendering a code span does not allocate a new FontFamily (#298).
    private static readonly FontFamily CodeFontFamily = new("Consolas");

    /// <summary>
    /// Parses a single line for **bold** and `code` inline formatting
    /// and appends the resulting Inlines to the TextBlock.
    /// </summary>
    private static void AddFormattedText(TextBlock tb, string text)
    {
        // Merge bold and code patterns, process left-to-right
        var combined = InlineFormattingRegex().Matches(text);
        var pos = 0;

        foreach (Match m in combined)
        {
            // Plain text before this match
            if (m.Index > pos)
                tb.Inlines.Add(new Run(text[pos..m.Index]));

            if (m.Groups[1].Success)
            {
                // **bold**
                tb.Inlines.Add(new Bold(new Run(m.Groups[1].Value)));
            }
            else if (m.Groups[2].Success)
            {
                // `code`, in the accent: a reference to it, not the brush, which a theme switch replaces (#2818).
                var code = new Run(m.Groups[2].Value) { FontFamily = CodeFontFamily };
                code.SetResourceReference(TextElement.ForegroundProperty, "Accent");
                tb.Inlines.Add(code);
            }

            pos = m.Index + m.Length;
        }

        // Remaining plain text
        if (pos < text.Length)
            tb.Inlines.Add(new Run(text[pos..]));
    }
}
