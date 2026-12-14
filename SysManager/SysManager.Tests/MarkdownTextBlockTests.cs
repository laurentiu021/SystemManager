// SysManager · MarkdownTextBlockTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Windows.Controls;
using System.Windows.Documents;
using SysManager.Helpers;
using Xunit;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="MarkdownTextBlock"/> attached property.
/// Verifies that markdown syntax is converted to proper WPF Inlines.
/// </summary>
public class MarkdownTextBlockTests
{
    [StaFact]
    public void NullMarkdown_ClearsInlines()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "hello");
        MarkdownTextBlock.SetMarkdown(tb, null);
        Assert.Empty(tb.Inlines);
    }

    [StaFact]
    public void EmptyMarkdown_ClearsInlines()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "");
        Assert.Empty(tb.Inlines);
    }

    [StaFact]
    public void PlainText_ProducesRun()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "Hello world");
        Assert.Single(tb.Inlines);
        Assert.IsType<Run>(tb.Inlines.FirstInline);
        Assert.Equal("Hello world", ((Run)tb.Inlines.FirstInline).Text);
    }

    [StaFact]
    public void Heading_ProducesBold()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "## Fixed");
        Assert.Single(tb.Inlines);
        Assert.IsType<Bold>(tb.Inlines.FirstInline);
        var bold = (Bold)tb.Inlines.FirstInline;
        Assert.Equal("Fixed", ((Run)bold.Inlines.FirstInline).Text);
    }

    [StaFact]
    public void BulletDash_ProducesBulletSymbol()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "- Item one");
        // Should produce: Run("  • ") + Run("Item one")
        Assert.Equal(2, tb.Inlines.Count);
        var first = (Run)tb.Inlines.FirstInline;
        Assert.Equal("  • ", first.Text);
    }

    [StaFact]
    public void BulletAsterisk_ProducesBulletSymbol()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "* Item two");
        Assert.Equal(2, tb.Inlines.Count);
        var first = (Run)tb.Inlines.FirstInline;
        Assert.Equal("  • ", first.Text);
    }

    [StaFact]
    public void BoldInline_ProducesBoldRun()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "This is **important** text");
        // Should produce: Run("This is ") + Bold("important") + Run(" text")
        Assert.Equal(3, tb.Inlines.Count);
        var inlines = tb.Inlines.ToList();
        Assert.IsType<Run>(inlines[0]);
        Assert.IsType<Bold>(inlines[1]);
        Assert.IsType<Run>(inlines[2]);
        Assert.Equal("important", ((Run)((Bold)inlines[1]).Inlines.FirstInline).Text);
    }

    [StaFact]
    public void CodeInline_ProducesConsolasRun()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "Use `dotnet build` here");
        var inlines = tb.Inlines.ToList();
        Assert.Equal(3, inlines.Count);
        Assert.IsType<Run>(inlines[1]);
        var codeRun = (Run)inlines[1];
        Assert.Equal("dotnet build", codeRun.Text);
        Assert.Equal("Consolas", codeRun.FontFamily.Source);
    }

    /// <summary>
    /// The lines of one paragraph are one line of text, as Markdown reads them, wrapped by the window. Each line of the
    /// changelog, which is wrapped at a fixed width, drew on a line of its own (#3257).
    /// </summary>
    [StaFact]
    public void TheLinesOfOneParagraph_FlowAsOne()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "Line 1\nLine 2\r\nLine 3");
        var run = Assert.IsType<Run>(Assert.Single(tb.Inlines));
        Assert.Equal("Line 1 Line 2 Line 3", run.Text);
    }

    /// <summary>
    /// A bold summary the changelog wrapped onto a second line is bold. Each line was read on its own, so neither held
    /// both of its <c>**</c> and the asterisks showed (#3257).
    /// </summary>
    [StaFact]
    public void ABoldSummaryWrappedOntoASecondLine_IsBold()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "**A description no longer stops\nWindows from making the point.**");
        var bold = Assert.IsType<Bold>(Assert.Single(tb.Inlines));
        Assert.Equal("A description no longer stops Windows from making the point.",
            Assert.IsType<Run>(bold.Inlines.FirstInline).Text);
    }

    /// <summary>
    /// The indented lines under a bullet are part of it, and a new bullet, a heading and a blank line still start a new
    /// line (#3257).
    /// </summary>
    [StaFact]
    public void TheIndentedLinesUnderABullet_AreItsText_AndANewBulletStartsANewLine()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb,
            "### Fixed\n- The first change, which runs\n  onto a **second\n  line**.\n- The second.\n\nAfter.");
        var drawn = string.Concat(tb.Inlines.Select(i => i switch
        {
            LineBreak => "|",
            Bold b => $"<{((Run)b.Inlines.FirstInline).Text}>",
            Run r => r.Text,
            _ => "?",
        }));
        Assert.Equal("<Fixed>|  \u2022 The first change, which runs onto a <second line>.|  \u2022 The second.||After.", drawn);
    }

    [StaFact]
    public void BlankLine_ProducesExtraLineBreak()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "Paragraph 1\n\nParagraph 2");
        // Line 1: Run("Paragraph 1")
        // Blank: LineBreak (paragraph break)
        // Line 2: LineBreak + Run("Paragraph 2")
        var inlines = tb.Inlines.ToList();
        Assert.True(inlines.Count >= 3);
        Assert.True(inlines.Count(i => i is LineBreak) >= 2);
    }

    // Regression: fenced code blocks used to leak their ``` markers (and the language tag) as literal
    // text because there was no rule for them; the content also wasn't rendered monospace.
    [StaFact]
    public void FencedCodeBlock_SwallowsFences_AndRendersContentMonospace()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "```powershell\nGet-FileHash file.exe\n```");
        var runs = tb.Inlines.OfType<Run>().ToList();
        // No inline should contain the fence marker or the language tag.
        Assert.DoesNotContain(runs, r => r.Text.Contains("```"));
        Assert.DoesNotContain(runs, r => r.Text.Contains("powershell"));
        // The code line renders, in the monospace code font.
        var codeRun = runs.FirstOrDefault(r => r.Text.Contains("Get-FileHash"));
        Assert.NotNull(codeRun);
        Assert.Equal("Consolas", codeRun!.FontFamily.Source);
    }

    // Regression: a horizontal-rule line (---) used to render as three literal dashes.
    [StaFact]
    public void HorizontalRule_DoesNotLeakLiteralDashes()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "Above\n\n---\n\nBelow");
        var runs = tb.Inlines.OfType<Run>().ToList();
        Assert.DoesNotContain(runs, r => r.Text.Trim() == "---");
        // The surrounding content still renders.
        Assert.Contains(runs, r => r.Text.Contains("Above"));
        Assert.Contains(runs, r => r.Text.Contains("Below"));
    }

    // A real sentence containing a dash must NOT be swallowed as a horizontal rule.
    [StaFact]
    public void DashInSentence_IsNotTreatedAsRule()
    {
        var tb = new TextBlock();
        MarkdownTextBlock.SetMarkdown(tb, "a - b");
        Assert.Contains(tb.Inlines.OfType<Run>(), r => r.Text.Contains("a - b"));
    }
}
