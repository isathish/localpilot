using System.Text.RegularExpressions;

namespace LocalPilot.Acp.Text;

/// <summary>
/// The file a code block in an answer is for, by the VS Code chat's rules (<c>codePath</c> in media/chat.js): the
/// fence info wins (<c>```ts src/a.ts</c>, <c>title="src/a.ts"</c>), then a path standing alone on the line before the
/// fence (<c>src/a.ts</c>, <c>**src/a.ts**</c>, <c>File: src/a.ts</c>, "Add this to `src/a.ts`:"), then a comment
/// naming the file on the block's first line (<c>// src/a.ts</c>, <c># file: app.py</c>).
/// </summary>
public static partial class CodeTargets
{
    private const string PathRe = @"((?:[\w.@-]+/)*[\w.@-]*[\w-]\.[A-Za-z][\w]{0,9})";

    public static string? Find(string? info, string? previousLine, string? firstLine)
    {
        string i = info ?? string.Empty;
        var title = TitleAttr().Match(i);
        if (title.Success)
        {
            return title.Groups[2].Value;
        }

        string? fromInfo = i.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(p => InfoPath().IsMatch(p) && !p.Contains('=', StringComparison.Ordinal));
        if (fromInfo is not null)
        {
            return fromInfo;
        }

        string prev = (previousLine ?? string.Empty).Trim();
        if (prev.Length > 0)
        {
            var m = HintLine().Match(prev);
            if (!m.Success)
            {
                m = HintTail().Match(prev);
            }

            if (m.Success && !char.IsDigit(m.Groups[1].Value[0]))
            {
                return m.Groups[1].Value;
            }
        }

        var c = HintComment().Match(firstLine ?? string.Empty);
        return c.Success && (c.Groups[1].Value.Contains('/', StringComparison.Ordinal) || PlainFile().IsMatch(c.Groups[1].Value)) ? c.Groups[1].Value : null;
    }

    /// <summary>The language of a fence info string: its first word unless that looks like a path.</summary>
    public static string Language(string? info)
    {
        string first = (info ?? string.Empty).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return first.IndexOfAny(['.', '/']) >= 0 ? string.Empty : first;
    }

    // A cached Regex rather than [GeneratedRegex]: this assembly also builds for .NET Framework (the SSMS package).
    private static Regex? s_TitleAttr;
    private static Regex TitleAttr() => s_TitleAttr ??= new Regex("""(?:title|file|path)=("?)([^"\s]+)\1""", RegexOptions.ECMAScript);

    private static Regex? s_InfoPath;
    private static Regex InfoPath() => s_InfoPath ??= new Regex(@"[\w-]+\.[a-z0-9]+$", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);

    private static Regex? s_HintLine;
    private static Regex HintLine() => s_HintLine ??= new Regex(@"^(?:#{1,6}\s+)?(?:[-*]\s+)?(?:\*\*|__)?(?:(?:file|path|filename)\s*:\s*)?(?:\*\*|__)?`?" + PathRe + @"`?(?:\*\*|__)?\s*:?$", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);

    private static Regex? s_HintTail;
    private static Regex HintTail() => s_HintTail ??= new Regex("`" + PathRe + @"`(?:\*\*|__)?\s*:$", RegexOptions.ECMAScript);

    private static Regex? s_HintComment;
    private static Regex HintComment() => s_HintComment ??= new Regex(@"^\s*(?://|#|--|<!--|/\*)\s*(?:file(?:name)?\s*:\s*)?" + PathRe + @"\s*(?:-->|\*/)?\s*$", RegexOptions.ECMAScript | RegexOptions.IgnoreCase);

    private static Regex? s_PlainFile;
    private static Regex PlainFile() => s_PlainFile ??= new Regex(@"^\S+\.\w+$", RegexOptions.ECMAScript);
}
