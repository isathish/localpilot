namespace LocalPilot.Acp.Sql;

/// <summary>The outcome of <see cref="ReadOnlySql.Check"/>: whether the batch only reads, and if not, why.</summary>
public sealed record SqlSafety(bool IsReadOnly, string? Reason)
{
    public static readonly SqlSafety Ok = new(true, null);
}

/// <summary>
/// The gate every statement passes before LocalPilot sends it to a server: its own metadata queries, and a user's query
/// it asks an estimated plan for. Only a batch that can do nothing but read passes: it starts with SELECT or WITH (or a
/// parenthesised SELECT), and no keyword that can change data, schema, permissions, session state or the server occurs
/// anywhere outside strings, comments and quoted identifiers (pure, unit-tested).
/// <para>
/// The check is deliberately stricter than T-SQL: a bare column named like one of the keywords (<c>next</c>, say) is
/// refused too; quote it (<c>[next]</c>) to pass. It is one layer: the connection also runs every batch in a transaction
/// that is always rolled back, with a timeout and a row cap.
/// </para>
/// </summary>
public static class ReadOnlySql
{
    // Statements and clauses that write (INTO covers SELECT … INTO; OUTPUT only exists in DML), run code (EXEC, implicit
    // procedure calls through sp_/xp_), change the session or transaction state (SET, USE, BEGIN, COMMIT …), touch the
    // server (BACKUP, DBCC, KILL, SHUTDOWN …), reach other servers or files (OPENROWSET, OPENQUERY, OPENDATASOURCE, BULK),
    // advance a sequence (NEXT VALUE FOR) or wait (WAITFOR).
    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "TRUNCATE", "INTO", "OUTPUT", "WRITETEXT", "UPDATETEXT",
        "CREATE", "ALTER", "DROP", "RENAME", "GRANT", "REVOKE", "DENY", "ENABLE", "DISABLE",
        "EXEC", "EXECUTE", "SP_EXECUTESQL", "DECLARE", "SET", "USE", "GO",
        "BEGIN", "COMMIT", "ROLLBACK", "SAVE", "TRAN", "TRANSACTION",
        "BACKUP", "RESTORE", "DBCC", "KILL", "SHUTDOWN", "RECONFIGURE", "CHECKPOINT",
        "OPENROWSET", "OPENQUERY", "OPENDATASOURCE", "BULK", "NEXT", "WAITFOR", "SEND", "RECEIVE", "MOVE",
        "REVERT", "SETUSER",
    };

    public static SqlSafety Check(string? sql)
    {
        var tokens = SqlTokenizer.Code(sql);
        if (tokens.Count == 0)
        {
            return new SqlSafety(false, "There is no statement.");
        }

        var first = tokens.FirstOrDefault(t => !(t.Kind == SqlTokenKind.Symbol && t.Text is "(" or ";"));
        if (!first.IsWord("SELECT") && !first.IsWord("WITH"))
        {
            return new SqlSafety(false, $"Only a SELECT can be run read-only; this starts with `{Shorten(first.Text)}`.");
        }

        foreach (var t in tokens)
        {
            if (t.Kind != SqlTokenKind.Word)
            {
                continue;
            }

            if (Forbidden.Contains(t.Text))
            {
                return new SqlSafety(false, $"`{t.Text.ToUpperInvariant()}` is not allowed in a read-only query.");
            }

            if (t.Text.StartsWith("sp_", StringComparison.OrdinalIgnoreCase) || t.Text.StartsWith("xp_", StringComparison.OrdinalIgnoreCase))
            {
                return new SqlSafety(false, $"`{t.Text}` looks like a stored procedure call, which is not allowed in a read-only query.");
            }
        }

        return SqlSafety.Ok;
    }

    /// <summary>Throws unless <paramref name="sql"/> passes <see cref="Check"/> (the last guard before a command runs).</summary>
    public static void Ensure(string sql)
    {
        var check = Check(sql);
        if (!check.IsReadOnly)
        {
            throw new InvalidOperationException("LocalPilot refused to run a statement that is not read-only. " + check.Reason);
        }
    }

    private static string Shorten(string text) => text.Length > 30 ? text.Substring(0, 30) + "…" : text;
}
