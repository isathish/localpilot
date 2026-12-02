using System.Text;

namespace LocalPilot.Acp.Text;

/// <summary>The severity of an Error List row.</summary>
public enum ErrorListSeverity
{
    Error,
    Warning,
    Message,
}

/// <summary>One Error List row (the IDE's own error list, read in process).</summary>
public sealed record ErrorListEntry(ErrorListSeverity Severity, string Description, string? File, int Line, int Column, string? Project = null);

/// <summary>Builds the "Fix errors" prompt from the Error List (pure, unit-tested).</summary>
public static class ErrorListPrompt
{
    /// <summary>At most this many rows go into one prompt; the rest are counted.</summary>
    public const int MaxEntries = 50;

    /// <summary>
    /// The errors and warnings to fix (messages are left out), those of <paramref name="file"/> only when one is given,
    /// errors first, each row once.
    /// </summary>
    public static IReadOnlyList<ErrorListEntry> Select(IEnumerable<ErrorListEntry> entries, string? file = null) =>
        entries
            .Where(e => e.Severity != ErrorListSeverity.Message && e.Description.Trim().Length > 0)
            .Where(e => file is null || SameFile(e.File, file))
            .GroupBy(e => (e.Severity, e.Description.Trim(), e.File ?? string.Empty, e.Line, e.Column))
            .Select(g => g.First())
            .OrderBy(e => e.Severity)
            .ThenBy(e => e.File ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Line)
            .ToList();

    /// <summary>
    /// The prompt: the rows as a list ("error at Query1.sql(3,5): Incorrect syntax near 'FROM'"), then what to do.
    /// Null when there is nothing to fix.
    /// </summary>
    public static string? Build(IReadOnlyList<ErrorListEntry> selected, string subject)
    {
        if (selected.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        int errors = selected.Count(e => e.Severity == ErrorListSeverity.Error);
        int warnings = selected.Count - errors;
        sb.Append("Fix the ").Append(Count(errors, "error")).Append(errors > 0 && warnings > 0 ? " and " : string.Empty)
            .Append(warnings > 0 ? Count(warnings, "warning") : string.Empty)
            .Append(" that the Error List shows for ").Append(subject).AppendLine(":");
        foreach (var e in selected.Take(MaxEntries))
        {
            sb.Append("- ").Append(e.Severity == ErrorListSeverity.Error ? "error" : "warning");
            if (!string.IsNullOrEmpty(e.File))
            {
                sb.Append(" at ").Append(e.File);
                if (e.Line > 0)
                {
                    sb.Append('(').Append(e.Line);
                    if (e.Column > 0)
                    {
                        sb.Append(',').Append(e.Column);
                    }

                    sb.Append(')');
                }
            }

            sb.Append(": ").AppendLine(OneLine(e.Description));
        }

        if (selected.Count > MaxEntries)
        {
            sb.Append("- … and ").Append(selected.Count - MaxEntries).AppendLine(" more.");
        }

        sb.Append("Find the cause of each one, fix it at its source, and say what you changed. Check the result again (build, parse or run the query) to confirm the errors are gone.");
        return sb.ToString();
    }

    private static string Count(int n, string noun) => n == 0 ? string.Empty : n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static string OneLine(string text) => string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));

    private static bool SameFile(string? a, string b) =>
        a is not null && string.Equals(a.Replace('\\', '/').TrimEnd('/'), b.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
