namespace LocalPilot.Acp.Sql;

public enum SqlTokenKind
{
    /// <summary>A keyword or a bare identifier (also <c>#temp</c> names).</summary>
    Word,

    /// <summary><c>[name]</c> or <c>"name"</c>; <see cref="SqlToken.Value"/> is the unquoted name.</summary>
    QuotedIdentifier,

    /// <summary><c>'text'</c> or <c>N'text'</c>.</summary>
    String,
    Number,

    /// <summary><c>@name</c> or <c>@@name</c>.</summary>
    Variable,

    /// <summary><c>-- line</c> or <c>/* block */</c> (nested, as T-SQL allows).</summary>
    Comment,

    /// <summary>Any other single character (operators, parentheses, commas, dots, semicolons).</summary>
    Symbol,
}

/// <summary>A T-SQL token: its kind, its text as written, and where it starts.</summary>
public readonly record struct SqlToken(SqlTokenKind Kind, string Text, int Start)
{
    /// <summary>The identifier a quoted identifier names (<c>[a]]b]</c> is <c>a]b</c>); the text for every other token.</summary>
    public string Value => this.Kind != SqlTokenKind.QuotedIdentifier || this.Text.Length < 2
        ? this.Text
        : this.Text[0] == '['
            ? this.Text.Substring(1, this.Text.Length - (this.Text.EndsWith("]", StringComparison.Ordinal) ? 2 : 1)).Replace("]]", "]")
            : this.Text.Substring(1, this.Text.Length - (this.Text.EndsWith("\"", StringComparison.Ordinal) && this.Text.Length > 1 ? 2 : 1)).Replace("\"\"", "\"");

    /// <summary>A keyword or bare word, compared without case.</summary>
    public bool IsWord(string word) => this.Kind == SqlTokenKind.Word && string.Equals(this.Text, word, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name: a bare word or a quoted identifier.</summary>
    public bool IsName => this.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedIdentifier;
}

/// <summary>
/// A T-SQL tokenizer for the checks LocalPilot makes before anything reaches a server (<see cref="ReadOnlySql"/>), for
/// finding the objects a query uses (<see cref="SqlReferences"/>) and for comparing a formatted query with the original
/// (<see cref="SqlFormatCheck"/>). Strings, comments and quoted identifiers are single tokens, so a keyword inside one is
/// never mistaken for a statement. Unterminated strings and comments run to the end (pure, unit-tested).
/// </summary>
public static class SqlTokenizer
{
    public static IReadOnlyList<SqlToken> Tokenize(string? sql)
    {
        var tokens = new List<SqlToken>();
        string s = sql ?? string.Empty;
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            int start = i;
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && At(s, i + 1) == '-')
            {
                while (i < s.Length && s[i] != '\n' && s[i] != '\r')
                {
                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.Comment, s.Substring(start, i - start), start));
                continue;
            }

            if (c == '/' && At(s, i + 1) == '*')
            {
                int depth = 0;
                while (i < s.Length)
                {
                    if (s[i] == '/' && At(s, i + 1) == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (s[i] == '*' && At(s, i + 1) == '/')
                    {
                        depth--;
                        i += 2;
                        if (depth == 0)
                        {
                            break;
                        }
                    }
                    else
                    {
                        i++;
                    }
                }

                tokens.Add(new SqlToken(SqlTokenKind.Comment, s.Substring(start, Math.Min(i, s.Length) - start), start));
                continue;
            }

            if (c == '\'' || ((c == 'N' || c == 'n') && At(s, i + 1) == '\''))
            {
                i = Quoted(s, c == '\'' ? i + 1 : i + 2, '\'');
                tokens.Add(new SqlToken(SqlTokenKind.String, s.Substring(start, i - start), start));
                continue;
            }

            if (c == '[')
            {
                i = Quoted(s, i + 1, ']');
                tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, s.Substring(start, i - start), start));
                continue;
            }

            if (c == '"')
            {
                i = Quoted(s, i + 1, '"');
                tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, s.Substring(start, i - start), start));
                continue;
            }

            if (c == '@')
            {
                i++;
                while (i < s.Length && (IsWordChar(s[i]) || s[i] == '@'))
                {
                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.Variable, s.Substring(start, i - start), start));
                continue;
            }

            if (char.IsDigit(c) || (c == '.' && char.IsDigit(At(s, i + 1))))
            {
                i = Number(s, i);
                tokens.Add(new SqlToken(SqlTokenKind.Number, s.Substring(start, i - start), start));
                continue;
            }

            if (char.IsLetter(c) || c == '_' || c == '#')
            {
                while (i < s.Length && (IsWordChar(s[i]) || s[i] == '#'))
                {
                    i++;
                }

                tokens.Add(new SqlToken(SqlTokenKind.Word, s.Substring(start, i - start), start));
                continue;
            }

            i++;
            tokens.Add(new SqlToken(SqlTokenKind.Symbol, c.ToString(), start));
        }

        return tokens;
    }

    /// <summary>The tokens without comments.</summary>
    public static IReadOnlyList<SqlToken> Code(string? sql) => Tokenize(sql).Where(t => t.Kind != SqlTokenKind.Comment).ToList();

    private static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    // After the opening quote: up to and including the closing one; a doubled closing character is an escaped one.
    private static int Quoted(string s, int i, char close)
    {
        while (i < s.Length)
        {
            if (s[i] == close)
            {
                if (At(s, i + 1) == close)
                {
                    i += 2;
                    continue;
                }

                return i + 1;
            }

            i++;
        }

        return s.Length;
    }

    private static int Number(string s, int i)
    {
        if (s[i] == '0' && (At(s, i + 1) == 'x' || At(s, i + 1) == 'X'))
        {
            i += 2;
            while (i < s.Length && Uri.IsHexDigit(s[i]))
            {
                i++;
            }

            return i;
        }

        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.'))
        {
            i++;
        }

        if (i < s.Length && (s[i] == 'e' || s[i] == 'E') && (char.IsDigit(At(s, i + 1)) || ((At(s, i + 1) == '+' || At(s, i + 1) == '-') && char.IsDigit(At(s, i + 2)))))
        {
            i += 2;
            while (i < s.Length && char.IsDigit(s[i]))
            {
                i++;
            }
        }

        return i;
    }
}
