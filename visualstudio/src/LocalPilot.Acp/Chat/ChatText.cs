using System.Globalization;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>The short texts of the chat window, shared by the Visual Studio and SSMS chats (pure, unit-tested).</summary>
public static class ChatText
{
    private const string ErrorMarker = "**Error:**";

    /// <summary>"just now", "5 min ago", "3 h ago", or the date ("2 Dec"): when a saved chat was last used.</summary>
    public static string When(DateTimeOffset time, DateTimeOffset now, CultureInfo? culture = null)
    {
        var age = now - time;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours} h ago"
            : time.ToLocalTime().ToString("d MMM", culture ?? CultureInfo.CurrentCulture);
    }

    /// <summary>The status line: starting, working or ready with the model, or not running.</summary>
    public static string Status(AgentStatus status, bool busy, string? model, string detail) => status switch
    {
        AgentStatus.Starting => "Starting LocalPilot…",
        AgentStatus.Ready when busy => string.IsNullOrEmpty(model) ? "Working" : $"Working · {model}",
        AgentStatus.Ready => string.IsNullOrEmpty(model) ? (detail.Length > 0 ? $"Ready · {detail}" : "Ready") : $"Ready · {model}",
        AgentStatus.Error => "LocalPilot is not running",
        _ => "LocalPilot is stopped",
    };

    /// <summary>A tool call's state as a word: Waiting, Running, Done or Failed.</summary>
    public static string ToolState(string status) => status switch
    {
        "completed" => "Done",
        "failed" => "Failed",
        "in_progress" => "Running",
        _ => "Waiting",
    };

    /// <summary>A plan entry's mark: done, running or to do.</summary>
    public static string PlanGlyph(string status) => status switch
    {
        "completed" => "✓",
        "in_progress" => "▸",
        _ => "○",
    };

    /// <summary>A changed file's line in Changes to review: new, edited, or edited ×3.</summary>
    public static string ChangeSummary(ChangedFile change) =>
        change.IsNew ? "new" : change.Writes == 1 ? "edited" : $"edited ×{change.Writes}";

    /// <summary>The changed file's folder, relative to the working folder when it is inside it ("" for the folder itself).</summary>
    public static string ChangeFolder(string path, string? workingDirectory)
    {
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        if (string.IsNullOrEmpty(workingDirectory))
        {
            return dir;
        }

        string root = workingDirectory!.TrimEnd('\\', '/');
        if (string.Equals(dir.TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        string prefix = root + Path.DirectorySeparatorChar;
        string altPrefix = root + Path.AltDirectorySeparatorChar;
        return dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? dir.Substring(prefix.Length)
            : dir.StartsWith(altPrefix, StringComparison.OrdinalIgnoreCase) ? dir.Substring(altPrefix.Length)
            : dir;
    }

    /// <summary>Whether a finished answer is the agent's error report (the CLI writes <c>**Error:** …</c>).</summary>
    public static bool IsErrorAnswer(string? text, bool streaming) => !streaming && text is not null && text.Contains(ErrorMarker, StringComparison.Ordinal);

    /// <summary>The error part of an answer (from <c>**Error:**</c> on), for the setup bar.</summary>
    public static string ErrorPart(string text)
    {
        int i = text.IndexOf(ErrorMarker, StringComparison.Ordinal);
        return i < 0 ? text : text.Substring(i);
    }

    /// <summary>The question Apply asks before writing a code block (the diff shows meanwhile).</summary>
    public static string ApplyQuestion(CodePlan plan, string name) => plan.Kind switch
    {
        "create" => $"Create {name} from this code block?",
        "merge" => $"Replace lines {plan.From + 1}-{plan.To + 1} of {name} with this code block?",
        _ => $"Replace the contents of {name} with this code block?",
    };

    /// <summary>
    /// The full path Apply writes for a file a code block names: absolute as given, else under the working folder; null
    /// when the block names no file or there is no folder to resolve a relative name in.
    /// </summary>
    public static string? ApplyTarget(string? named, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(named))
        {
            return null;
        }

        string p = named!.Trim();
        try
        {
            if (Path.IsPathRooted(p))
            {
                return Path.GetFullPath(p);
            }

            return workingDirectory is null ? null : Path.GetFullPath(Path.Combine(workingDirectory, p.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

/// <summary>A ready prompt of the welcome screen: a title, a line of detail, a KnownMonikers image name and the prompt.</summary>
public sealed record Suggestion(string Title, string Detail, string Icon, string Prompt);

/// <summary>The welcome screens' ready prompts.</summary>
public static class Suggestions
{
    /// <summary>SQL Server Management Studio: T-SQL work, which the agent does by reading and writing scripts.</summary>
    public static readonly IReadOnlyList<Suggestion> Ssms =
    [
        new("Write a query", "Describe the result, get T-SQL", "Table", "Help me write a T-SQL query. Ask me what result I need and which tables I have (or I will paste their definitions), then write the query with comments. Do not run anything."),
        new("Explain a query", "The query window you are in", "StatusHelp", "Explain the T-SQL query I attached (my current query window) step by step, and point out anything that could be slow or wrong and what to check in the execution plan. If nothing is attached, ask me to paste the query. Do not run anything."),
        new("Tune a slow query", "Indexes, sargability, plans", "Performance", "I have a slow T-SQL query. Ask me for the query, the table definitions and, if I have it, the actual execution plan, then suggest rewrites and indexes, most impact first, with the trade-offs."),
        new("Review a script", "Before you run it in production", "CodeReview", "Review the T-SQL script I will paste before it runs in production: transactions, locking, error handling, idempotence and anything destructive, most important first. Do not change anything."),
    ];
}
