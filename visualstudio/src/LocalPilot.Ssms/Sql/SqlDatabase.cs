using System.Data;
using System.Data.SqlClient;
using System.Security;
using System.Security.Principal;
using LocalPilot.Acp.Sql;

namespace LocalPilot.Ssms.Sql;

/// <summary>Why LocalPilot did not or could not read the database (shown to the user, never retried silently).</summary>
internal sealed class SqlAccessException : Exception
{
    public SqlAccessException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>A login and its password, as the password prompt returns them (the password never becomes a string).</summary>
internal sealed record SqlLoginSecret(string Login, SecureString Password);

/// <summary>
/// LocalPilot's own read-only connection to the query window's server, through .NET Framework's System.Data.SqlClient
/// (part of the framework SSMS runs on, so nothing ships and none of SSMS's assemblies is used).
/// <list type="bullet">
/// <item>Windows authentication as the current user uses integrated security. A SQL login's password is asked once and kept,
/// as a read-only <see cref="SecureString"/> in a <see cref="SqlCredential"/>, in memory for this SSMS session only.</item>
/// <item>Every statement passes <see cref="ReadOnlySql.Ensure"/> right before it runs, runs inside a transaction that is
/// always rolled back, with the command timeout from the options and a row cap. Only the fixed catalog queries
/// (<see cref="SqlMetadataQueries"/>) and a user's SELECT under SET SHOWPLAN_XML (compiled, never executed) are sent.</item>
/// <item>No pooling, so no session state (SHOWPLAN, a transaction) can outlive one operation.</item>
/// </list>
/// </summary>
internal sealed class SqlDatabase
{
    private const int MaxRows = 20_000;
    private const int MaxPlanChars = 8_000_000;
    private readonly Func<SqlOptions> options;
    private readonly Func<string, string?, Task<SqlLoginSecret?>> askLogin;
    private readonly Dictionary<string, SqlCredential> credentials = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="options">Tools > Options > LocalPilot > SQL.</param>
    /// <param name="askLogin">Asks for a login and password for a server (null: cancelled); called on any thread.</param>
    public SqlDatabase(Func<SqlOptions> options, Func<string, string?, Task<SqlLoginSecret?>> askLogin)
    {
        this.options = options;
        this.askLogin = askLogin;
    }

    /// <summary>The database's user tables, views, procedures and functions.</summary>
    public async Task<IReadOnlyList<SqlObject>> ListObjectsAsync(SqlConnectionInfo info, CancellationToken ct)
    {
        using var c = await this.OpenAsync(info, ct).ConfigureAwait(false);
        return SqlSchemaBuilder.ReadObjects(await QueryAsync(c, SqlMetadataQueries.Objects, null, this.options().Timeout, ct).ConfigureAwait(false));
    }

    /// <summary>The metadata of <paramref name="objects"/>; <paramref name="truncated"/> says the selection was capped.</summary>
    public async Task<SqlSchemaSnapshot> ReadSchemaAsync(SqlConnectionInfo info, IReadOnlyList<SqlObject> objects, bool truncated, CancellationToken ct)
    {
        var builder = new SqlSchemaBuilder(objects);
        if (objects.Count == 0)
        {
            return builder.Build(info.Database, truncated);
        }

        int timeout = this.options().Timeout;
        string ids = SqlMetadataQueries.IdList(objects.Select(o => o.Id));
        using var c = await this.OpenAsync(info, ct).ConfigureAwait(false);
        builder.AddColumns(await QueryAsync(c, SqlMetadataQueries.Columns, ids, timeout, ct).ConfigureAwait(false));
        builder.AddParameters(await QueryAsync(c, SqlMetadataQueries.Parameters, ids, timeout, ct).ConfigureAwait(false));
        builder.AddIndexes(await QueryAsync(c, SqlMetadataQueries.Indexes, ids, timeout, ct).ConfigureAwait(false));
        builder.AddForeignKeys(await QueryAsync(c, SqlMetadataQueries.ForeignKeys, ids, timeout, ct).ConfigureAwait(false));
        builder.AddRowCounts(await QueryAsync(c, SqlMetadataQueries.RowCounts, ids, timeout, ct).ConfigureAwait(false));
        return builder.Build(info.Database, truncated);
    }

    /// <summary>The source of a view, procedure or function (null for tables, or when encrypted or not visible).</summary>
    public async Task<string?> ReadDefinitionAsync(SqlConnectionInfo info, int objectId, CancellationToken ct)
    {
        ReadOnlySql.Ensure(SqlMetadataQueries.Definition);
        using var c = await this.OpenAsync(info, ct).ConfigureAwait(false);
        using var tx = c.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            using var cmd = new SqlCommand(SqlMetadataQueries.Definition, c, tx) { CommandTimeout = this.options().Timeout };
            cmd.Parameters.Add(new SqlParameter("@id", SqlDbType.Int) { Value = objectId });
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        }
        finally
        {
            tx.Rollback();
        }
    }

    /// <summary>
    /// The estimated plan of a read-only query: SET SHOWPLAN_XML ON makes SQL Server compile the batch and return its plan
    /// instead of running it. The query must also pass <see cref="ReadOnlySql"/>, so even a mistake here could not write.
    /// </summary>
    public async Task<string> EstimatedPlanAsync(SqlConnectionInfo info, string query, CancellationToken ct)
    {
        ReadOnlySql.Ensure(query);
        int timeout = this.options().Timeout;
        using var c = await this.OpenAsync(info, ct).ConfigureAwait(false);

        // SET SHOWPLAN_XML must be alone in its batch; these two fixed statements are the only non-SELECT text LocalPilot sends.
        using (var on = new SqlCommand("SET SHOWPLAN_XML ON;", c) { CommandTimeout = timeout })
        {
            await on.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        try
        {
            using var cmd = new SqlCommand(query, c) { CommandTimeout = timeout };
            using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await r.ReadAsync(ct).ConfigureAwait(false) && r.GetValue(0) is string xml)
            {
                if (xml.Length > MaxPlanChars)
                {
                    throw new SqlAccessException("The execution plan is too large for LocalPilot to read.");
                }

                return xml;
            }

            throw new SqlAccessException("SQL Server returned no execution plan.");
        }
        finally
        {
            using var off = new SqlCommand("SET SHOWPLAN_XML OFF;", c) { CommandTimeout = timeout };
            await off.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Forgets the passwords of this session (the user changed a login, or a password was wrong).</summary>
    public void ForgetCredentials()
    {
        lock (this.credentials)
        {
            this.credentials.Clear();
        }
    }

    private static async Task<List<object?[]>> QueryAsync(SqlConnection c, string sql, string? ids, int timeout, CancellationToken ct)
    {
        ReadOnlySql.Ensure(sql);
        var rows = new List<object?[]>();
        using var tx = c.BeginTransaction(IsolationLevel.ReadCommitted);
        try
        {
            using var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = timeout };
            cmd.Parameters.Add(new SqlParameter("@maxRows", SqlDbType.Int) { Value = MaxRows });
            if (ids is not null)
            {
                cmd.Parameters.Add(new SqlParameter("@ids", SqlDbType.NVarChar, -1) { Value = ids });
            }

            using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (rows.Count < MaxRows && await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var row = new object?[r.FieldCount];
                r.GetValues(row!);
                for (int i = 0; i < row.Length; i++)
                {
                    row[i] = row[i] is DBNull ? null : row[i];
                }

                rows.Add(row);
            }
        }
        finally
        {
            tx.Rollback();
        }

        return rows;
    }

    private async Task<SqlConnection> OpenAsync(SqlConnectionInfo info, CancellationToken ct)
    {
        var o = this.options();
        if (!o.AllowDatabaseQueries)
        {
            throw new SqlAccessException("Database queries are turned off (Tools > Options > LocalPilot > SQL > Allow read-only database queries).");
        }

        var kind = SqlAuth.Infer(info.Login, WindowsIdentity.GetCurrent().Name);
        if (SqlAuth.Unsupported(kind) is string why)
        {
            throw new SqlAccessException(why);
        }

        var b = new SqlConnectionStringBuilder
        {
            DataSource = info.Server,
            InitialCatalog = info.Database,
            ApplicationName = "LocalPilot (read-only metadata)",
            ApplicationIntent = ApplicationIntent.ReadOnly,
            ConnectTimeout = o.Timeout,
            Encrypt = o.EncryptConnection,
            TrustServerCertificate = o.TrustServerCertificate,
            Pooling = false,
            PersistSecurityInfo = false,
            MultipleActiveResultSets = false,
        };

        if (kind is SqlAuthKind.Windows or SqlAuthKind.Unknown)
        {
            b.IntegratedSecurity = true;
            try
            {
                return await OpenAsync(b.ConnectionString, null, ct).ConfigureAwait(false);
            }
            catch (SqlException e) when (kind == SqlAuthKind.Unknown && e.Number == 18456)
            {
                // Object Explorer does not say the login; Windows authentication was refused, so ask for a SQL login.
                b.IntegratedSecurity = false;
            }
        }

        string key = info.Server + "|" + (info.Login ?? string.Empty);
        SqlCredential? credential;
        lock (this.credentials)
        {
            this.credentials.TryGetValue(key, out credential);
        }

        if (credential is null)
        {
            var secret = await this.askLogin(info.Server, info.Login).ConfigureAwait(false)
                ?? throw new SqlAccessException("No password was given, so LocalPilot did not connect.");
            secret.Password.MakeReadOnly();
            credential = new SqlCredential(secret.Login, secret.Password);
        }

        try
        {
            var c = await OpenAsync(b.ConnectionString, credential, ct).ConfigureAwait(false);
            lock (this.credentials)
            {
                this.credentials[key] = credential;
            }

            return c;
        }
        catch (SqlException e) when (e.Number == 18456)
        {
            lock (this.credentials)
            {
                this.credentials.Remove(key);
            }

            throw new SqlAccessException($"Login failed for {credential.UserId} on {info.Server}.", e);
        }
    }

    private static async Task<SqlConnection> OpenAsync(string connectionString, SqlCredential? credential, CancellationToken ct)
    {
        var c = credential is null ? new SqlConnection(connectionString) : new SqlConnection(connectionString, credential);
        try
        {
            await c.OpenAsync(ct).ConfigureAwait(false);
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }
}
