using System.Globalization;
using System.Text;

namespace LocalPilot.Acp.Sql;

/// <summary>A schema-qualified object name; <see cref="Schema"/> is null when the query did not say.</summary>
public sealed record SqlObjectName(string? Schema, string Name)
{
    /// <summary><c>[schema].[name]</c>, or <c>[name]</c>.</summary>
    public override string ToString() => this.Schema is null ? SqlNames.Quote(this.Name) : $"{SqlNames.Quote(this.Schema)}.{SqlNames.Quote(this.Name)}";

    /// <summary>Reads <c>dbo.Orders</c>, <c>[dbo].[Order Lines]</c>, <c>db.dbo.Orders</c> or <c>Orders</c>; null if it is not a name.</summary>
    public static SqlObjectName? Parse(string? text)
    {
        var tokens = SqlTokenizer.Code(text);
        var parts = new List<string>();
        for (int i = 0; i < tokens.Count; i++)
        {
            bool expectName = i % 2 == 0;
            if (expectName ? !tokens[i].IsName : tokens[i].Text != ".")
            {
                return null;
            }

            if (expectName)
            {
                parts.Add(tokens[i].Value);
            }
        }

        if (parts.Count == 0 || parts.Count > 4 || tokens.Count % 2 == 0)
        {
            return null;
        }

        return new SqlObjectName(parts.Count >= 2 ? parts[parts.Count - 2] : null, parts[parts.Count - 1]);
    }
}

/// <summary>Quoting of T-SQL identifiers.</summary>
public static class SqlNames
{
    public static string Quote(string name) => "[" + (name ?? string.Empty).Replace("]", "]]") + "]";
}

/// <summary>A user object from <c>sys.objects</c>: tables, views, procedures and functions.</summary>
public sealed record SqlObject(int Id, string Schema, string Name, string Type)
{
    public SqlObjectName FullName => new(this.Schema, this.Name);

    /// <summary>"table", "view", "procedure" or "function".</summary>
    public string Kind => this.Type.Trim().ToUpperInvariant() switch
    {
        "U" => "table",
        "V" => "view",
        "P" => "procedure",
        _ => "function",
    };

    public bool HasColumns => this.Type.Trim().ToUpperInvariant() is "U" or "V" or "IF" or "TF";

    public override string ToString() => $"{this.FullName} ({this.Kind})";
}

public sealed record SqlColumn(string Name, string Type, bool IsNullable, bool IsIdentity, bool IsComputed)
{
    /// <summary>A column the server fills (identity, computed, rowversion): an INSERT leaves it out.</summary>
    public bool IsGenerated => this.IsIdentity || this.IsComputed || this.Type.Equals("timestamp", StringComparison.OrdinalIgnoreCase) || this.Type.Equals("rowversion", StringComparison.OrdinalIgnoreCase);
}

public sealed record SqlObjectParameter(string Name, string Type, bool IsOutput);

public sealed record SqlIndex(string Name, string Kind, bool IsPrimaryKey, bool IsUnique, IReadOnlyList<string> Keys, IReadOnlyList<string> Includes, string? Filter);

public sealed record SqlForeignKey(string Name, IReadOnlyList<string> Columns, SqlObjectName Referenced, IReadOnlyList<string> ReferencedColumns);

/// <summary>One object's metadata: its columns (tables, views, table functions), parameters, indexes, keys and size.</summary>
public sealed class SqlTableInfo
{
    public SqlTableInfo(SqlObject obj) => this.Object = obj;

    public SqlObject Object { get; }

    public long? Rows { get; set; }

    public List<SqlColumn> Columns { get; } = new();

    public List<SqlObjectParameter> Parameters { get; } = new();

    public List<SqlIndex> Indexes { get; } = new();

    public List<SqlForeignKey> ForeignKeys { get; } = new();
}

/// <summary>What LocalPilot read about a database (read-only metadata), and whether a cap cut it short.</summary>
public sealed record SqlSchemaSnapshot(string Database, IReadOnlyList<SqlTableInfo> Objects, bool Truncated);

/// <summary>
/// The fixed, parameterised, read-only metadata queries LocalPilot runs (catalog views only; never user data). Each one
/// passes <see cref="ReadOnlySql.Check"/>, which the tests and the runner both enforce. <c>@ids</c> is a list of object ids
/// written as <c>|1|2|3|</c> (<see cref="IdList"/>), which works on every SQL Server version and Azure SQL.
/// </summary>
public static class SqlMetadataQueries
{
    /// <summary>object_id, schema, name, type of the database's user tables, views, procedures and functions.</summary>
    public const string Objects =
        "SELECT TOP (@maxRows) o.object_id, s.name, o.name, o.type\n" +
        "FROM sys.objects AS o JOIN sys.schemas AS s ON s.schema_id = o.schema_id\n" +
        "WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V', 'P', 'FN', 'IF', 'TF')\n" +
        "ORDER BY s.name, o.name;";

    /// <summary>object_id, column_id, name, type, max_length, precision, scale, is_nullable, is_identity, is_computed.</summary>
    public const string Columns =
        "SELECT TOP (@maxRows) c.object_id, c.column_id, c.name, t.name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.is_computed\n" +
        "FROM sys.columns AS c JOIN sys.types AS t ON t.user_type_id = c.user_type_id\n" +
        "WHERE CHARINDEX(N'|' + CAST(c.object_id AS nvarchar(20)) + N'|', @ids) > 0\n" +
        "ORDER BY c.object_id, c.column_id;";

    /// <summary>object_id, parameter_id, name, type, max_length, precision, scale, is_output.</summary>
    public const string Parameters =
        "SELECT TOP (@maxRows) p.object_id, p.parameter_id, p.name, t.name, p.max_length, p.precision, p.scale, p.is_output\n" +
        "FROM sys.parameters AS p JOIN sys.types AS t ON t.user_type_id = p.user_type_id\n" +
        "WHERE p.parameter_id > 0 AND CHARINDEX(N'|' + CAST(p.object_id AS nvarchar(20)) + N'|', @ids) > 0\n" +
        "ORDER BY p.object_id, p.parameter_id;";

    /// <summary>object_id, index_id, name, type_desc, is_primary_key, is_unique, filter_definition, is_included_column, is_descending_key, column.</summary>
    public const string Indexes =
        "SELECT TOP (@maxRows) i.object_id, i.index_id, i.name, i.type_desc, i.is_primary_key, i.is_unique, i.filter_definition, ic.is_included_column, ic.is_descending_key, c.name\n" +
        "FROM sys.indexes AS i\n" +
        "JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id\n" +
        "JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id\n" +
        "WHERE i.index_id > 0 AND i.is_hypothetical = 0 AND CHARINDEX(N'|' + CAST(i.object_id AS nvarchar(20)) + N'|', @ids) > 0\n" +
        "ORDER BY i.object_id, i.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id;";

    /// <summary>parent object_id, name, column, referenced schema, referenced table, referenced column.</summary>
    public const string ForeignKeys =
        "SELECT TOP (@maxRows) fk.parent_object_id, fk.name, pc.name, rs.name, ro.name, rc.name\n" +
        "FROM sys.foreign_keys AS fk\n" +
        "JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id\n" +
        "JOIN sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id\n" +
        "JOIN sys.objects AS ro ON ro.object_id = fk.referenced_object_id\n" +
        "JOIN sys.schemas AS rs ON rs.schema_id = ro.schema_id\n" +
        "JOIN sys.columns AS rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id\n" +
        "WHERE CHARINDEX(N'|' + CAST(fk.parent_object_id AS nvarchar(20)) + N'|', @ids) > 0\n" +
        "ORDER BY fk.parent_object_id, fk.name, fkc.constraint_column_id;";

    /// <summary>object_id, approximate row count (sys.partitions: metadata, no VIEW DATABASE STATE needed).</summary>
    public const string RowCounts =
        "SELECT TOP (@maxRows) p.object_id, SUM(p.rows)\n" +
        "FROM sys.partitions AS p\n" +
        "WHERE p.index_id IN (0, 1) AND CHARINDEX(N'|' + CAST(p.object_id AS nvarchar(20)) + N'|', @ids) > 0\n" +
        "GROUP BY p.object_id;";

    /// <summary>The source of one view, procedure, function or trigger (null when encrypted or not visible).</summary>
    public const string Definition = "SELECT TOP (1) m.definition FROM sys.sql_modules AS m WHERE m.object_id = @id;";

    public static IReadOnlyList<string> All => [Objects, Columns, Parameters, Indexes, ForeignKeys, RowCounts, Definition];

    public static string IdList(IEnumerable<int> ids) => "|" + string.Join("|", ids.Select(i => i.ToString(CultureInfo.InvariantCulture))) + "|";
}

/// <summary>Turns the rows of <see cref="SqlMetadataQueries"/> into a <see cref="SqlSchemaSnapshot"/> (pure, unit-tested).</summary>
public sealed class SqlSchemaBuilder
{
    private readonly Dictionary<int, SqlTableInfo> byId = new();
    private readonly List<SqlTableInfo> order = new();

    public SqlSchemaBuilder(IEnumerable<SqlObject> objects)
    {
        foreach (var o in objects)
        {
            if (!this.byId.ContainsKey(o.Id))
            {
                var info = new SqlTableInfo(o);
                this.byId[o.Id] = info;
                this.order.Add(info);
            }
        }
    }

    /// <summary>Rows of <see cref="SqlMetadataQueries.Objects"/>.</summary>
    public static IReadOnlyList<SqlObject> ReadObjects(IEnumerable<object?[]> rows) =>
        rows.Where(r => r.Length >= 4 && r[0] is not null && r[2] is not null)
            .Select(r => new SqlObject(Int(r[0]), Str(r[1]), Str(r[2]), Str(r[3]).Trim()))
            .ToList();

    public void AddColumns(IEnumerable<object?[]> rows)
    {
        foreach (var r in rows)
        {
            if (this.byId.TryGetValue(Int(r[0]), out var t))
            {
                t.Columns.Add(new SqlColumn(Str(r[2]), SqlTypes.Format(Str(r[3]), Int(r[4]), Int(r[5]), Int(r[6])), Bool(r[7]), Bool(r[8]), Bool(r[9])));
            }
        }
    }

    public void AddParameters(IEnumerable<object?[]> rows)
    {
        foreach (var r in rows)
        {
            if (this.byId.TryGetValue(Int(r[0]), out var t))
            {
                t.Parameters.Add(new SqlObjectParameter(Str(r[2]), SqlTypes.Format(Str(r[3]), Int(r[4]), Int(r[5]), Int(r[6])), Bool(r[7])));
            }
        }
    }

    public void AddIndexes(IEnumerable<object?[]> rows)
    {
        foreach (var g in rows.GroupBy(r => (Object: Int(r[0]), Index: Int(r[1]))))
        {
            if (!this.byId.TryGetValue(g.Key.Object, out var t))
            {
                continue;
            }

            var first = g.First();
            var keys = g.Where(r => !Bool(r[7])).Select(r => Bool(r[8]) ? Str(r[9]) + " DESC" : Str(r[9])).ToList();
            var includes = g.Where(r => Bool(r[7])).Select(r => Str(r[9])).ToList();
            string? filter = first[6] is null ? null : Str(first[6]);
            t.Indexes.Add(new SqlIndex(Str(first[2]), Str(first[3]), Bool(first[4]), Bool(first[5]), keys, includes, string.IsNullOrEmpty(filter) ? null : filter));
        }
    }

    public void AddForeignKeys(IEnumerable<object?[]> rows)
    {
        foreach (var g in rows.GroupBy(r => (Object: Int(r[0]), Name: Str(r[1]))))
        {
            if (this.byId.TryGetValue(g.Key.Object, out var t))
            {
                var first = g.First();
                t.ForeignKeys.Add(new SqlForeignKey(g.Key.Name, g.Select(r => Str(r[2])).ToList(), new SqlObjectName(Str(first[3]), Str(first[4])), g.Select(r => Str(r[5])).ToList()));
            }
        }
    }

    public void AddRowCounts(IEnumerable<object?[]> rows)
    {
        foreach (var r in rows)
        {
            if (this.byId.TryGetValue(Int(r[0]), out var t) && r[1] is not null)
            {
                t.Rows = Convert.ToInt64(r[1], CultureInfo.InvariantCulture);
            }
        }
    }

    public SqlSchemaSnapshot Build(string database, bool truncated) => new(database, this.order, truncated);

    private static int Int(object? v) => v is null ? 0 : Convert.ToInt32(v, CultureInfo.InvariantCulture);

    private static bool Bool(object? v) => v is not null && Convert.ToBoolean(v, CultureInfo.InvariantCulture);

    private static string Str(object? v) => v is null ? string.Empty : Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty;
}

/// <summary>T-SQL type names as they are declared, from sys.columns' max_length, precision and scale.</summary>
public static class SqlTypes
{
    public static string Format(string type, int maxLength, int precision, int scale)
    {
        string t = type.ToLowerInvariant();
        return t switch
        {
            "varchar" or "char" or "varbinary" or "binary" => $"{t}({(maxLength < 0 ? "max" : maxLength.ToString(CultureInfo.InvariantCulture))})",
            "nvarchar" or "nchar" => $"{t}({(maxLength < 0 ? "max" : (maxLength / 2).ToString(CultureInfo.InvariantCulture))})",
            "decimal" or "numeric" => $"{t}({precision},{scale})",
            "datetime2" or "datetimeoffset" or "time" => $"{t}({scale})",
            _ => type,
        };
    }
}

/// <summary>The objects a query names (FROM, JOIN, UPDATE, INSERT INTO, MERGE, DELETE, EXEC …), and their match in a database's catalog (pure, unit-tested).</summary>
public static class SqlReferences
{
    private static readonly HashSet<string> Introducers = new(StringComparer.OrdinalIgnoreCase)
    {
        "FROM", "JOIN", "UPDATE", "INTO", "MERGE", "EXEC", "EXECUTE", "REFERENCES", "APPLY", "TABLE", "VIEW", "PROCEDURE", "PROC", "FUNCTION",
    };

    private static readonly HashSet<string> NotNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "VALUES", "SET", "WHERE", "AS", "ON", "OUTPUT", "TOP", "OPENJSON", "OPENXML", "STRING_SPLIT",
    };

    public static IReadOnlyList<SqlObjectName> Extract(string? sql)
    {
        var tokens = SqlTokenizer.Code(sql);
        var ctes = CteNames(tokens);
        var found = new List<SqlObjectName>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != SqlTokenKind.Word || !Introducers.Contains(tokens[i].Text))
            {
                continue;
            }

            bool commaList = tokens[i].IsWord("FROM");
            int j = i + 1;
            while (true)
            {
                var (name, next) = ReadName(tokens, j);
                if (name is not null && (name.Schema is not null || !ctes.Contains(name.Name)) && !name.Name.StartsWith("#", StringComparison.Ordinal))
                {
                    found.Add(name);
                }

                if (!commaList || name is null)
                {
                    break;
                }

                // FROM a x, b AS y: skip an alias, then continue after a comma (not inside a nested parenthesis).
                j = next;
                if (j < tokens.Count && tokens[j].IsWord("AS"))
                {
                    j++;
                }

                if (j < tokens.Count && tokens[j].IsName && !tokens[j].IsWord("WHERE") && !tokens[j].IsWord("JOIN"))
                {
                    j++;
                }

                if (j < tokens.Count && tokens[j].Text == ",")
                {
                    j++;
                    continue;
                }

                break;
            }
        }

        return found
            .GroupBy(n => (n.Schema?.ToUpperInvariant(), n.Name.ToUpperInvariant()))
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>The catalog objects the names refer to: a schema must match; a bare name prefers dbo, then any single match.</summary>
    public static IReadOnlyList<SqlObject> Resolve(IEnumerable<SqlObjectName> names, IReadOnlyList<SqlObject> catalog)
    {
        var result = new List<SqlObject>();
        foreach (var n in names)
        {
            var byName = catalog.Where(o => string.Equals(o.Name, n.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var match = n.Schema is not null
                ? byName.FirstOrDefault(o => string.Equals(o.Schema, n.Schema, StringComparison.OrdinalIgnoreCase))
                : byName.FirstOrDefault(o => string.Equals(o.Schema, "dbo", StringComparison.OrdinalIgnoreCase)) ?? (byName.Count == 1 ? byName[0] : null);
            if (match is not null && !result.Contains(match))
            {
                result.Add(match);
            }
        }

        return result;
    }

    private static (SqlObjectName? Name, int Next) ReadName(IReadOnlyList<SqlToken> tokens, int i)
    {
        var parts = new List<string>();
        while (i < tokens.Count && tokens[i].IsName && !(tokens[i].Kind == SqlTokenKind.Word && (NotNames.Contains(tokens[i].Text) || Introducers.Contains(tokens[i].Text))))
        {
            parts.Add(tokens[i].Value);
            i++;
            if (i < tokens.Count && tokens[i].Text == "." && i + 1 < tokens.Count && tokens[i + 1].IsName)
            {
                i++;
                continue;
            }

            break;
        }

        if (parts.Count == 0)
        {
            return (null, i);
        }

        return (new SqlObjectName(parts.Count >= 2 ? parts[parts.Count - 2] : null, parts[parts.Count - 1]), i);
    }

    // WITH a AS (…), b (x, y) AS (…): the names a CTE defines, which are not catalog objects.
    private static HashSet<string> CteNames(IReadOnlyList<SqlToken> tokens)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < tokens.Count; i++)
        {
            if (!tokens[i].IsName || !(tokens[i - 1].IsWord("WITH") || tokens[i - 1].Text == ","))
            {
                continue;
            }

            int j = i + 1;
            if (j < tokens.Count && tokens[j].Text == "(")
            {
                while (j < tokens.Count && tokens[j].Text != ")")
                {
                    j++;
                }

                j++;
            }

            if (j + 1 < tokens.Count && tokens[j].IsWord("AS") && tokens[j + 1].Text == "(")
            {
                names.Add(tokens[i].Value);
            }
        }

        return names;
    }
}

/// <summary>Schema metadata as compact text for a prompt, cut at a character budget (pure, unit-tested).</summary>
public static class SqlSchemaText
{
    public static string Format(SqlSchemaSnapshot schema, int maxChars)
    {
        var sb = new StringBuilder();
        int written = 0;
        foreach (var t in schema.Objects)
        {
            string block = Describe(t);
            if (sb.Length + block.Length > maxChars && written > 0)
            {
                break;
            }

            if (block.Length > maxChars)
            {
                block = block.Substring(0, Math.Max(0, maxChars - 2)) + "…\n";
            }

            sb.Append(block);
            written++;
        }

        int omitted = schema.Objects.Count - written;
        if (omitted > 0 || schema.Truncated)
        {
            sb.Append(omitted > 0 ? $"({omitted} more objects not shown.)\n" : "(The database has more objects than LocalPilot reads.)\n");
        }

        return sb.ToString();
    }

    public static string Describe(SqlTableInfo t)
    {
        var sb = new StringBuilder();
        sb.Append(t.Object.Kind.ToUpperInvariant()).Append(' ').Append(t.Object.FullName);
        if (t.Rows is long rows)
        {
            sb.Append(" (~").Append(rows.ToString("N0", CultureInfo.InvariantCulture)).Append(" rows)");
        }

        sb.Append('\n');
        foreach (var p in t.Parameters)
        {
            sb.Append("  ").Append(p.Name).Append(' ').Append(p.Type).Append(p.IsOutput ? " OUTPUT" : string.Empty).Append('\n');
        }

        foreach (var c in t.Columns)
        {
            sb.Append("  ").Append(SqlNames.Quote(c.Name)).Append(' ').Append(c.Type).Append(c.IsNullable ? " NULL" : " NOT NULL");
            sb.Append(c.IsIdentity ? " IDENTITY" : string.Empty).Append(c.IsComputed ? " COMPUTED" : string.Empty).Append('\n');
        }

        foreach (var i in t.Indexes)
        {
            sb.Append("  ").Append(i.IsPrimaryKey ? "PRIMARY KEY" : i.IsUnique ? "UNIQUE INDEX" : "INDEX").Append(' ').Append(i.Name).Append(' ').Append(i.Kind);
            if (i.Keys.Count > 0)
            {
                sb.Append(" (").Append(string.Join(", ", i.Keys)).Append(')');
            }

            if (i.Includes.Count > 0)
            {
                sb.Append(" INCLUDE (").Append(string.Join(", ", i.Includes)).Append(')');
            }

            if (i.Filter is not null)
            {
                sb.Append(" WHERE ").Append(i.Filter);
            }

            sb.Append('\n');
        }

        foreach (var f in t.ForeignKeys)
        {
            sb.Append("  FOREIGN KEY ").Append(f.Name).Append(" (").Append(string.Join(", ", f.Columns)).Append(") REFERENCES ")
              .Append(f.Referenced).Append(" (").Append(string.Join(", ", f.ReferencedColumns)).Append(")\n");
        }

        return sb.ToString();
    }
}

/// <summary>Statements LocalPilot writes from metadata alone, with no model: a SELECT and an INSERT template (pure, unit-tested).</summary>
public static class SqlScripts
{
    public static string Select(SqlTableInfo t, int top = 100)
    {
        List<string> columns = t.Columns.Count == 0 ? ["*"] : t.Columns.Select(c => SqlNames.Quote(c.Name)).ToList();
        return $"SELECT TOP ({top})\n    {string.Join(",\n    ", columns)}\nFROM {t.Object.FullName};\n";
    }

    /// <summary>An INSERT with one parameter-like placeholder per column the server does not fill; null for a non-table.</summary>
    public static string? Insert(SqlTableInfo t)
    {
        if (t.Object.Kind != "table")
        {
            return null;
        }

        var columns = t.Columns.Where(c => !c.IsGenerated).ToList();
        if (columns.Count == 0)
        {
            return $"INSERT INTO {t.Object.FullName} DEFAULT VALUES;\n";
        }

        var sb = new StringBuilder();
        sb.Append("INSERT INTO ").Append(t.Object.FullName).Append("\n    (").Append(string.Join(", ", columns.Select(c => SqlNames.Quote(c.Name)))).Append(")\nVALUES\n    (");
        for (int i = 0; i < columns.Count; i++)
        {
            var c = columns[i];
            sb.Append(i == 0 ? string.Empty : ",\n     ").Append(Placeholder(c)).Append(" /* ").Append(c.Name.Replace("*/", "* /")).Append(' ').Append(c.Type).Append(c.IsNullable ? " NULL" : " NOT NULL").Append(" */");
        }

        sb.Append(");\n");
        return sb.ToString();
    }

    private static string Placeholder(SqlColumn c)
    {
        string t = c.Type.ToLowerInvariant();
        if (t.Contains("char") || t.Contains("text") || t is "xml" or "sysname")
        {
            return t.StartsWith("n", StringComparison.Ordinal) || t == "sysname" ? "N''" : "''";
        }

        if (t.StartsWith("date", StringComparison.Ordinal) || t.StartsWith("time", StringComparison.Ordinal) || t == "smalldatetime")
        {
            return "SYSDATETIME()";
        }

        if (t == "uniqueidentifier")
        {
            return "NEWID()";
        }

        if (t.Contains("binary") || t == "image")
        {
            return "0x";
        }

        return c.IsNullable ? "NULL" : "0";
    }
}
