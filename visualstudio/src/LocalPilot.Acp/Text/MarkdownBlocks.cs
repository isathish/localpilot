using System.Text;
using System.Text.RegularExpressions;

namespace LocalPilot.Acp.Text;

public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    Code,
    ListItem,
    Quote,
    Rule,
    Table,
}

/// <summary>A block of an answer: the chat renders paragraphs as wrapped text and code as a monospace box with Copy.</summary>
public sealed record MarkdownBlock(MarkdownBlockKind Kind, string Text, int Level = 0, string? Language = null, string? Marker = null)
{
    /// <summary>Code blocks: the file the block is for (<see cref="CodeTargets"/>), or null.</summary>
    public string? FilePath { get; init; }

    /// <summary>Code blocks: the closing fence was seen (false while the block is still streaming).</summary>
    public bool IsClosed { get; init; } = true;
}

/// <summary>
/// Splits markdown into blocks for a native (non-HTML) rendering: fenced code (also while it is still streaming),
/// headings, list items, quotes, rules, tables (kept as monospace text) and paragraphs. Inline emphasis and code spans
/// are reduced to plain text, links to "text (url)".
/// </summary>
public static partial class MarkdownBlocks
{
    public static IReadOnlyList<MarkdownBlock> Parse(string? markdown)
    {
        var blocks = new List<MarkdownBlock>();
        if (string.IsNullOrEmpty(markdown))
        {
            return blocks;
        }

        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var para = new StringBuilder();
        void FlushPara()
        {
            if (para.Length > 0)
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, Inline(para.ToString().Trim())));
                para.Clear();
            }
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            var fence = FencePattern().Match(line);
            if (fence.Success)
            {
                FlushPara();
                string marker = fence.Groups[1].Value;
                string lang = fence.Groups[2].Value.Trim();
                var code = new StringBuilder();
                int j = i + 1;
                for (; j < lines.Length; j++)
                {
                    if (lines[j].TrimStart().StartsWith(marker, StringComparison.Ordinal) && lines[j].Trim().Trim(marker[0]).Length == 0)
                    {
                        break;
                    }

                    code.Append(code.Length > 0 ? "\n" : string.Empty).Append(lines[j]);
                }

                string body = code.ToString();
                string language = CodeTargets.Language(lang);
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, body, Language: language.Length > 0 ? language : null)
                {
                    FilePath = CodeTargets.Find(lang, i > 0 ? lines[i - 1] : null, body.Split('\n', 2)[0]),
                    IsClosed = j < lines.Length,
                });
                i = j;
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                FlushPara();
                continue;
            }

            var heading = HeadingPattern().Match(line);
            if (heading.Success)
            {
                FlushPara();
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, Inline(heading.Groups[2].Value.Trim()), heading.Groups[1].Value.Length));
                continue;
            }

            if (RulePattern().IsMatch(line))
            {
                FlushPara();
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Rule, string.Empty));
                continue;
            }

            var item = ListPattern().Match(line);
            if (item.Success)
            {
                FlushPara();
                string marker = item.Groups[2].Value;
                string text = item.Groups[3].Value;
                var task = TaskPattern().Match(text);
                if (task.Success)
                {
                    marker = task.Groups[1].Value.Trim().Length > 0 ? "☑" : "☐";
                    text = text[task.Length..];
                }
                else if (!char.IsDigit(marker[0]))
                {
                    marker = "•";
                }

                blocks.Add(new MarkdownBlock(MarkdownBlockKind.ListItem, Inline(text.Trim()), item.Groups[1].Value.Replace("\t", "  ", StringComparison.Ordinal).Length / 2, Marker: marker));
                continue;
            }

            if (line.TrimStart().StartsWith('>'))
            {
                FlushPara();
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Quote, Inline(line.TrimStart().TrimStart('>').Trim())));
                continue;
            }

            if (line.TrimStart().StartsWith('|'))
            {
                FlushPara();
                var table = new StringBuilder(line.Trim());
                while (i + 1 < lines.Length && lines[i + 1].TrimStart().StartsWith('|'))
                {
                    string row = lines[++i].Trim();
                    if (!TableRulePattern().IsMatch(row))
                    {
                        table.Append('\n').Append(row);
                    }
                }

                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Table, table.ToString()));
                continue;
            }

            para.Append(para.Length > 0 ? " " : string.Empty).Append(line.Trim());
        }

        FlushPara();
        return blocks;
    }

    /// <summary>Plain text of inline markdown: **bold**, *em*, `code`, [text](url) → text (url).</summary>
    public static string Inline(string text)
    {
        text = LinkPattern().Replace(text, m => m.Groups[1].Value == m.Groups[2].Value ? m.Groups[1].Value : $"{m.Groups[1].Value} ({m.Groups[2].Value})");
        text = BoldPattern().Replace(text, "$2");
        text = CodeSpanPattern().Replace(text, "$1");
        return text;
    }

    // A cached Regex rather than [GeneratedRegex]: this assembly also builds for .NET Framework (the SSMS package).
    private static Regex? s_FencePattern;
    private static Regex FencePattern() => s_FencePattern ??= new Regex(@"^\s*(```+|~~~+)(.*)$");

    private static Regex? s_HeadingPattern;
    private static Regex HeadingPattern() => s_HeadingPattern ??= new Regex(@"^(#{1,6})\s+(.*)$");

    private static Regex? s_RulePattern;
    private static Regex RulePattern() => s_RulePattern ??= new Regex(@"^\s*([-*_])(\s*\1){2,}\s*$");

    private static Regex? s_ListPattern;
    private static Regex ListPattern() => s_ListPattern ??= new Regex(@"^(\s*)([-*+]|\d+[.)])\s+(.*)$");

    private static Regex? s_TaskPattern;
    private static Regex TaskPattern() => s_TaskPattern ??= new Regex(@"^\[([ xX])\]\s+");

    private static Regex? s_TableRulePattern;
    private static Regex TableRulePattern() => s_TableRulePattern ??= new Regex(@"^\|?\s*:?-{2,}");

    private static Regex? s_LinkPattern;
    private static Regex LinkPattern() => s_LinkPattern ??= new Regex(@"\[([^\]]+)\]\(([^)\s]+)\)");

    private static Regex? s_BoldPattern;
    private static Regex BoldPattern() => s_BoldPattern ??= new Regex(@"(\*\*|__)(.+?)\1");

    private static Regex? s_CodeSpanPattern;
    private static Regex CodeSpanPattern() => s_CodeSpanPattern ??= new Regex(@"`([^`]+)`");
}
