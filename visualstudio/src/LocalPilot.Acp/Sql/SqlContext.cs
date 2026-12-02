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

/// <summary>The SSMS object actions that go to the model (SELECT and INSERT scripts are written locally, <see cref="SqlScripts"/>).</summary>
public enum SqlObjectAction
{
    Explain,
    Document,
    GenerateTests,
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

    /// <summary>"Optimize this query": indexes and rewrites, each with its reason, as reviewable T-SQL. Nothing is run.</summary>
    public static string Optimize(SqlEditorContext context, string? schema)
    {
        var sb = new StringBuilder();
        sb.Append("Optimize this T-SQL ").Append(context.IsSelection ? "selection" : "query").Append(" from SQL Server Management Studio");
        sb.Append(context.FileName.Length > 0 ? $" ({context.FileName})" : string.Empty).Append(".\n");
        AppendConnection(sb, context.Connection);
        sb.Append("Find what makes it slow or fragile, then suggest, in order of expected benefit: rewrites (sargable predicates, ")
          .Append("set-based logic instead of loops or cursors, removing implicit conversions, better joins, EXISTS instead of IN or ")
          .Append("DISTINCT where it fits, fewer columns), and indexes (CREATE INDEX statements with key and INCLUDE columns). Give each ")
          .Append("suggestion its reason and its trade-off (write cost, storage). Show the rewritten query in one ```sql block. ")
          .Append(schema is null
              ? "The database schema is not available, so say which indexes you assume exist. "
              : "Use the schema below, and do not suggest an index that already exists. ")
          .Append("Do not run anything and do not change any files.\n\n");
        AppendQuery(sb, context.Text);
        AppendSchema(sb, schema);
        return sb.ToString();
    }

    /// <summary>"Explain this execution plan", from a plan summary (<see cref="ShowPlan.Summarize"/>) and, if known, the query.</summary>
    public static string ExplainPlan(string planSummary, SqlEditorContext? query, string? schema)
    {
        var sb = new StringBuilder();
        sb.Append("Explain this SQL Server execution plan from SQL Server Management Studio.\n");
        if (query is not null)
        {
            AppendConnection(sb, query.Connection);
        }

        sb.Append("Say in plain words how SQL Server runs the query, which operators cost the most and why, and what each warning ")
          .Append("means. Then list concrete fixes (indexes, rewrites, statistics) with their reasons. Estimated plans have no ")
          .Append("actual row counts; say so when it matters. Do not run anything and do not change any files.\n\n");
        sb.Append("Plan summary:\n```text\n").Append(planSummary.Replace("\r\n", "\n").TrimEnd()).Append("\n```\n");
        if (query is not null)
        {
            sb.Append("\nThe query:\n");
            AppendQuery(sb, query.Text);
        }

        AppendSchema(sb, schema);
        return sb.ToString();
    }

    /// <summary>"Explain this error": the messages from SSMS, the query with line numbers, and how to fix it.</summary>
    public static string ExplainError(string messages, SqlEditorContext? query, string? schema)
    {
        var sb = new StringBuilder();
        sb.Append("Explain this SQL Server error from SQL Server Management Studio, find its cause, and show the fix.\n");
        if (query is not null)
        {
            AppendConnection(sb, query.Connection);
        }

        var errors = SqlMessages.Parse(messages);
        sb.Append("\nMessages:\n```text\n").Append(Cap(messages.Replace("\r\n", "\n").Trim(), 8_000)).Append("\n```\n");
        if (errors.Count > 0 && errors.Any(e => e.BatchStartLine is not null))
        {
            sb.Append("Errors are at query window line ").Append(string.Join(", ", errors.Select(e => e.EditorLine).Distinct()))
              .Append(" (SSMS reports lines from the start of each batch).\n");
        }

        if (query is not null)
        {
            sb.Append("\nThe query (with line numbers):\n");
            AppendQuery(sb, Numbered(query.Text));
        }

        sb.Append("\nGive the corrected T-SQL in one ```sql block. Do not run anything and do not change any files.\n");
        AppendSchema(sb, schema);
        return sb.ToString();
    }

    /// <summary>"Write SQL": a request in plain words, answered with one T-SQL block that LocalPilot puts into the query window.</summary>
    public static string WriteSql(string request, SqlConnectionInfo? connection, string? schema, string? currentQuery)
    {
        var sb = new StringBuilder();
        sb.Append("Write T-SQL for SQL Server Management Studio.\n");
        AppendConnection(sb, connection);
        sb.Append("Request: ").Append(request.Trim()).Append("\n\n");
        sb.Append("Reply with exactly one ```sql code block holding the complete statement, then at most three short sentences. ")
          .Append("LocalPilot puts the block into the query window for the user to review and run; it never runs it. ")
          .Append("Write a read-only query unless the request asks to change data or schema. Use schema-qualified, bracketed ")
          .Append("names where they help, the T-SQL dialect of the server above, and no placeholder object names when the schema ")
          .Append("below has the real ones. Do not use tools, do not run anything and do not change any files.\n");
        if (!string.IsNullOrWhiteSpace(currentQuery))
        {
            sb.Append("\nThe query window already holds (for context):\n");
            AppendQuery(sb, Cap(currentQuery!, 8_000));
        }

        AppendSchema(sb, schema);
        return sb.ToString();
    }

    /// <summary>"Format SQL": layout only, checked afterwards with <see cref="SqlFormatCheck.SameQuery"/>.</summary>
    public static string Format(SqlEditorContext context)
    {
        var sb = new StringBuilder();
        sb.Append("Reformat this T-SQL for readability: one clause per line, indented subqueries and CTEs, aligned column lists, ")
          .Append("upper-case keywords. Change only whitespace, line breaks and the case of keywords. Keep every identifier, ")
          .Append("literal, comment and the statement order exactly as they are; do not add or remove brackets, aliases or ")
          .Append("statements. Reply with only one ```sql code block. Do not use tools and do not change any files.\n\n");
        AppendQuery(sb, context.Text);
        return sb.ToString();
    }

    /// <summary>An Object Explorer style action on one database object, with its metadata and definition when LocalPilot could read them.</summary>
    public static string ObjectAction(SqlObjectAction action, SqlObjectName name, string kind, SqlConnectionInfo? connection, string? metadata, string? definition)
    {
        var sb = new StringBuilder();
        string what = $"the {kind} {name}";
        sb.Append(action switch
        {
            SqlObjectAction.Explain => $"Explain {what}: what it is for, what it stores or does, how it relates to other objects, and anything risky in it.",
            SqlObjectAction.Document => $"Write documentation for {what}: a summary, then its columns or parameters (name, type, meaning), keys and indexes, dependencies, and an example of use. Reply in Markdown.",
            SqlObjectAction.GenerateTests => $"Write tSQLt unit tests for {what}: a test class, fake tables (tSQLt.FakeTable) for what it reads, and tests for the normal case, edge cases (NULLs, empty input, boundaries) and errors. Reply with one ```sql block.",
            _ => $"Describe {what}.",
        }).Append('\n');
        AppendConnection(sb, connection);
        sb.Append("Do not run anything and do not change any files.\n");
        if (metadata is not null)
        {
            sb.Append("\nMetadata (read-only, from the catalog views):\n```text\n").Append(metadata.TrimEnd()).Append("\n```\n");
        }
        else
        {
            sb.Append("\nThe object's metadata is not included (schema sharing is off for this model, or LocalPilot could not read it); say what you assume.\n");
        }

        if (!string.IsNullOrWhiteSpace(definition))
        {
            sb.Append("\nDefinition:\n");
            AppendQuery(sb, definition!);
        }

        return sb.ToString();
    }

    private static void AppendSchema(StringBuilder sb, string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            return;
        }

        sb.Append("\nDatabase schema (read-only metadata LocalPilot read from the catalog views; no data):\n```text\n")
          .Append(schema!.TrimEnd()).Append("\n```\n");
    }

    private static string Numbered(string text)
    {
        var lines = (text ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        int width = lines.Length.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        return string.Join("\n", lines.Select((l, i) => (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(width) + "| " + l));
    }

    private static string Cap(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "\n(cut)";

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
