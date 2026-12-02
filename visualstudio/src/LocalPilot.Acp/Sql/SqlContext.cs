using System.Text;
using System.Text.RegularExpressions;

namespace LocalPilot.Acp.Sql;

/// <summary>The connection of an SSMS query window, as its caption shows it.</summary>
public sealed record SqlConnectionInfo(string Server, string Database, string? Login)
{
    /// <summary>The kind of server, from the host name: what the T-SQL dialect and the available features depend on.</summary>
    public string Platform
    {
        get
        {
            // "tcp:host,port" → "host".
            string s = this.Server.Trim().ToLowerInvariant();
            if (s.StartsWith("tcp:", StringComparison.Ordinal))
            {
                s = s.Substring(4);
            }

            int comma = s.IndexOf(',');
            if (comma >= 0)
            {
                s = s.Substring(0, comma);
            }

            if (s.EndsWith(".fabric.microsoft.com", StringComparison.Ordinal))
            {
                return "SQL in Microsoft Fabric";
            }

            if (s.EndsWith(".sql.azuresynapse.net", StringComparison.Ordinal))
            {
                return "Azure Synapse Analytics";
            }

            if (s.EndsWith(".database.windows.net", StringComparison.Ordinal))
            {
                // A database server is <name>.database.windows.net; a Managed Instance adds its DNS zone
                // (<name>.<zone>.database.windows.net, or <name>.public.<zone>.database.windows.net).
                return s.Split('.').Length >= 5 ? "Azure SQL Managed Instance" : "Azure SQL Database";
            }

            return "SQL Server";
        }
    }
}

/// <summary>A query window's text and connection, which the SSMS commands turn into a prompt.</summary>
public sealed record SqlEditorContext(string FileName, string Text, bool IsSelection, SqlConnectionInfo? Connection);

/// <summary>
/// SSMS's query windows have no public API for their connection, but every window's caption (DTE <c>Window.Caption</c>)
/// carries it: <c>SQLQuery1.sql - MYSERVER.AdventureWorks (CONTOSO\ana (57))</c>. This reads it back (pure, unit-tested).
/// </summary>
public static class SqlCaption
{
    // "<file> - <server>.<database> (<login> (<spid>))", optionally followed by "*" (unsaved) or " [Read Only]". A server
    // name has no spaces but can hold dots (host names) and a backslash (instances); a database name can hold spaces, and
    // is taken as the part after the server's last dot. A login can hold spaces and parentheses, so it is everything up to
    // the trailing "(<spid>))".
    private static readonly Regex Pattern = new(
        @"^(?<file>.+?) - (?<server>\S+)\.(?<db>[^.]+?) \((?<login>.+) \((?<spid>\d+)\)\)\s*(?:\*|\[[^\]]*\]|\s)*$",
        RegexOptions.CultureInvariant);

    /// <summary>The file name of a caption (before " - "), or the whole caption.</summary>
    public static string FileName(string? caption)
    {
        string c = (caption ?? string.Empty).Trim();
        var m = Pattern.Match(c);
        int dash = m.Success ? m.Groups["file"].Length : c.IndexOf(" - ", StringComparison.Ordinal);
        string name = (dash > 0 ? c.Substring(0, dash) : c).TrimEnd('*', ' ');
        return name.Length > 0 ? name : "query.sql";
    }

    /// <summary>The connection a caption shows, or null (not connected, or not a query window).</summary>
    public static SqlConnectionInfo? Parse(string? caption)
    {
        if (string.IsNullOrWhiteSpace(caption))
        {
            return null;
        }

        var m = Pattern.Match(caption!.Trim());
        if (!m.Success)
        {
            return null;
        }

        string server = m.Groups["server"].Value;
        string database = m.Groups["db"].Value.Trim();
        string login = m.Groups["login"].Value.Trim();
        return new SqlConnectionInfo(server, database, login.Length > 0 ? login : null);
    }
}

/// <summary>The prompts the SSMS commands send (pure, unit-tested).</summary>
public static class SqlPrompts
{
    /// <summary>Longest query text sent as is; longer text is cut, with a note, so one huge script does not fill the model's context.</summary>
    public const int MaxQueryChars = 60_000;

    /// <summary>"Explain this query": what it does, step by step, and what to watch for. Read-only: the agent is told not to run or change anything.</summary>
    public static string Explain(SqlEditorContext context)
    {
        var sb = new StringBuilder();
        sb.Append("Explain this T-SQL ").Append(context.IsSelection ? "selection" : "query").Append(" from SQL Server Management Studio");
        sb.Append(context.FileName.Length > 0 ? $" ({context.FileName})" : string.Empty).Append(".\n");
        AppendConnection(sb, context.Connection);
        sb.Append("Say what it does in plain words, then walk through it step by step (joins, filters, grouping, subqueries, ")
          .Append("CTEs and window functions). Point out anything that could be slow or wrong (non-sargable predicates, implicit ")
          .Append("conversions, missing join conditions, NOLOCK, SELECT *, parameter sniffing) and what to check in the execution plan. ")
          .Append("Do not run it and do not change any files.\n\n");
        AppendQuery(sb, context.Text);
        return sb.ToString();
    }

    /// <summary>The block "Add to chat" puts in the composer: the query (or selection) with its connection, for a question of the user's own.</summary>
    public static string Attach(SqlEditorContext context)
    {
        var sb = new StringBuilder();
        sb.Append("T-SQL ").Append(context.IsSelection ? "selection" : "query").Append(" from SQL Server Management Studio");
        sb.Append(context.FileName.Length > 0 ? $" ({context.FileName})" : string.Empty).Append(".\n");
        AppendConnection(sb, context.Connection);
        sb.Append('\n');
        AppendQuery(sb, context.Text);
        return sb.ToString();
    }

    private static void AppendConnection(StringBuilder sb, SqlConnectionInfo? connection)
    {
        if (connection is null)
        {
            sb.Append("The query window is not connected.\n");
            return;
        }

        sb.Append("It runs against database `").Append(connection.Database).Append("` on server `").Append(connection.Server)
          .Append("` (").Append(connection.Platform).Append(").\n");
    }

    private static void AppendQuery(StringBuilder sb, string text)
    {
        string query = (text ?? string.Empty).Replace("\r\n", "\n").Trim('\n');
        bool cut = query.Length > MaxQueryChars;
        if (cut)
        {
            query = query.Substring(0, MaxQueryChars);
        }

        // A fence longer than any backtick run in the query, so the query cannot close it.
        int run = 0, longest = 0;
        foreach (char c in query)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        string fence = new('`', Math.Max(3, longest + 1));
        sb.Append(fence).Append("sql\n").Append(query).Append('\n').Append(fence).Append('\n');
        if (cut)
        {
            sb.Append($"(Only the first {MaxQueryChars:N0} characters of the query are included.)\n");
        }
    }
}
