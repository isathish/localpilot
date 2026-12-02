using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LocalPilot.Acp.Management;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Sql;

/// <summary>When LocalPilot may attach database schema (table, column, key and index names) to a prompt.</summary>
public enum SchemaContextPolicy
{
    /// <summary>Never.</summary>
    Off,

    /// <summary>Only when the chat's model runs on this machine or the private network (the default).</summary>
    LocalModelsOnly,

    /// <summary>Also for cloud models.</summary>
    Always,
}

/// <summary>Consent for schema context (pure, unit-tested).</summary>
public static class SqlConsent
{
    /// <summary>Whether schema may go into a prompt; an unknown model (<paramref name="modelIsRemote"/> null) counts as a cloud one.</summary>
    public static bool MayAttachSchema(SchemaContextPolicy policy, bool? modelIsRemote) => policy switch
    {
        SchemaContextPolicy.Always => true,
        SchemaContextPolicy.LocalModelsOnly => modelIsRemote == false,
        _ => false,
    };

    /// <summary>
    /// Whether the chat's model is a cloud one, from the agent's <c>_localpilot/models/list</c> answer: the current model,
    /// or the default when the session has none. Null when the model is not in the list.
    /// </summary>
    public static bool? IsRemote(JsonNode? modelsList, string? currentModelId)
    {
        var models = Json.Items(modelsList?["models"]).Select(ModelEntry.Parse).ToList();
        string? id = string.IsNullOrEmpty(currentModelId) ? Json.Str(modelsList?["defaultModel"]) : currentModelId;
        var model = models.FirstOrDefault(m => m.Id == id) ?? models.FirstOrDefault(m => m.IsDefault && string.IsNullOrEmpty(currentModelId));
        return model?.Remote;
    }
}

public enum SqlAuthKind
{
    /// <summary>Windows authentication as the user SSMS runs as: LocalPilot connects with integrated security.</summary>
    Windows,

    /// <summary>A SQL Server login: LocalPilot asks for the password and keeps it in memory for the SSMS session only.</summary>
    SqlLogin,

    /// <summary>Windows authentication as another user (SSMS started with runas /netonly): not supported.</summary>
    OtherWindowsUser,

    /// <summary>Microsoft Entra ID (user@domain): not supported by the .NET Framework SqlClient without extra libraries.</summary>
    EntraId,

    /// <summary>The login is not known (Object Explorer): integrated security is tried.</summary>
    Unknown,
}

/// <summary>How LocalPilot authenticates a read-only metadata connection, from the login a query window shows (pure, unit-tested).</summary>
public static class SqlAuth
{
    /// <param name="login">The window's login (DOMAIN\user, a SQL login, or user@domain), or null.</param>
    /// <param name="windowsUser">The Windows user SSMS runs as, DOMAIN\user.</param>
    public static SqlAuthKind Infer(string? login, string windowsUser)
    {
        string l = (login ?? string.Empty).Trim();
        if (l.Length == 0)
        {
            return SqlAuthKind.Unknown;
        }

        if (l.Contains('\\'))
        {
            return string.Equals(l, windowsUser, StringComparison.OrdinalIgnoreCase) ? SqlAuthKind.Windows : SqlAuthKind.OtherWindowsUser;
        }

        return l.Contains('@') ? SqlAuthKind.EntraId : SqlAuthKind.SqlLogin;
    }

    /// <summary>Why LocalPilot cannot connect with this kind of login, or null when it can.</summary>
    public static string? Unsupported(SqlAuthKind kind) => kind switch
    {
        SqlAuthKind.OtherWindowsUser => "This window is connected as another Windows user than the one SSMS runs as; LocalPilot can only connect as the current Windows user.",
        SqlAuthKind.EntraId => "This window uses Microsoft Entra ID authentication, which LocalPilot cannot use for its own read-only connection yet.",
        _ => null,
    };
}

/// <summary>An Object Explorer node's identity, from its SMO URN.</summary>
public sealed record SqlUrnInfo(string? Server, string? Database, string? Kind, string? Schema, string? Name);

/// <summary>
/// Reads an SMO URN, such as <c>Server[@Name='SQL01']/Database[@Name='Sales']/Table[@Name='Orders' and @Schema='dbo']</c>,
/// which Object Explorer exposes for its nodes (pure, unit-tested).
/// </summary>
public static class SqlUrn
{
    private static readonly Regex Segment = new(@"(?<type>[A-Za-z]+)(?:\[(?<filter>(?:[^'\]]|'(?:[^']|'')*')*)\])?(?:/|$)", RegexOptions.CultureInvariant);
    private static readonly Regex Property = new(@"@(?<key>[A-Za-z]+)\s*=\s*'(?<value>(?:[^']|'')*)'", RegexOptions.CultureInvariant);

    public static SqlUrnInfo? Parse(string? urn)
    {
        if (string.IsNullOrWhiteSpace(urn) || !urn!.TrimStart().StartsWith("Server", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? server = null, database = null, kind = null, schema = null, name = null;
        foreach (Match m in Segment.Matches(urn.Trim()))
        {
            if (m.Length == 0)
            {
                continue;
            }

            string type = m.Groups["type"].Value;
            var props = Property.Matches(m.Groups["filter"].Value).Cast<Match>()
                .ToDictionary(p => p.Groups["key"].Value, p => p.Groups["value"].Value.Replace("''", "'"), StringComparer.OrdinalIgnoreCase);
            props.TryGetValue("Name", out var n);
            switch (type)
            {
                case "Server":
                    server = n;
                    break;
                case "Database":
                    database = n;
                    break;
                default:
                    if (kind is null || type is "Table" or "View" or "StoredProcedure" or "UserDefinedFunction")
                    {
                        kind = type;
                        name = n;
                        schema = props.TryGetValue("Schema", out var s) ? s : null;
                    }

                    break;
            }
        }

        return server is null ? null : new SqlUrnInfo(server, database, kind, schema, name);
    }
}
