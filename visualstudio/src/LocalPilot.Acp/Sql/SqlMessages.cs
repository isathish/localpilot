using System.Globalization;
using System.Text.RegularExpressions;

namespace LocalPilot.Acp.Sql;

/// <summary>A SQL Server error as SSMS's Messages tab shows it: <c>Msg 207, Level 16, State 1, Line 3</c> and its text.</summary>
public sealed record SqlError(int Number, int Level, int State, string? Procedure, int Line, int? BatchStartLine, string Message)
{
    /// <summary>The line in the query window: SSMS 18+ adds "[Batch Start Line n]" (0-based) to the batch-relative line.</summary>
    public int EditorLine => this.BatchStartLine is int start ? start + this.Line : this.Line;

    public override string ToString() =>
        $"Msg {this.Number}, Level {this.Level}, State {this.State}{(this.Procedure is null ? string.Empty : $", Procedure {this.Procedure}")}, Line {this.Line}: {this.Message}";
}

/// <summary>Reads errors out of text copied from SSMS's Messages tab (pure, unit-tested).</summary>
public static class SqlMessages
{
    private static readonly Regex Header = new(
        @"^\s*Msg (?<num>\d+), Level (?<level>\d+), State (?<state>\d+)(?:, (?:Server [^,]+|Procedure (?<proc>[^,]+)))*, Line (?<line>\d+)(?: \[Batch Start Line (?<batch>\d+)\])?\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Multiline);

    public static IReadOnlyList<SqlError> Parse(string? text)
    {
        var errors = new List<SqlError>();
        string t = (text ?? string.Empty).Replace("\r\n", "\n");
        var matches = Header.Matches(t);
        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            int end = i + 1 < matches.Count ? matches[i + 1].Index : t.Length;
            string body = t.Substring(m.Index + m.Length, end - m.Index - m.Length);

            // The message is the lines up to a blank line or SSMS's own trailer ("Completion time: …").
            var lines = body.Split('\n').Select(l => l.Trim()).SkipWhile(l => l.Length == 0).TakeWhile(l => l.Length > 0 && !l.StartsWith("Completion time:", StringComparison.Ordinal));
            errors.Add(new SqlError(
                Int(m.Groups["num"].Value),
                Int(m.Groups["level"].Value),
                Int(m.Groups["state"].Value),
                m.Groups["proc"].Success ? m.Groups["proc"].Value.Trim() : null,
                Int(m.Groups["line"].Value),
                m.Groups["batch"].Success ? Int(m.Groups["batch"].Value) : null,
                string.Join(" ", lines)));
        }

        return errors;
    }

    /// <summary>Whether text (the clipboard, say) holds at least one SQL Server error.</summary>
    public static bool ContainsError(string? text) => Parse(text).Count > 0;

    private static int Int(string s) => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);
}
