using System.ComponentModel;
using LocalPilot.Acp.Sql;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms.Sql;

/// <summary>
/// Tools > Options > LocalPilot > SQL: whether and how LocalPilot may read the query window's database. Everything it
/// runs is read-only (catalog views and SET SHOWPLAN_XML, checked by <see cref="ReadOnlySql"/>, in a transaction that is
/// rolled back, with a timeout and a row cap); passwords are kept in memory for the SSMS session only.
/// </summary>
[DesignerCategory("code")]
public sealed class SqlOptions : DialogPage
{
    [Category("Database access")]
    [DisplayName("Allow read-only database queries")]
    [Description("Let LocalPilot connect to the query window's server to read catalog metadata (tables, columns, keys, indexes; never table data) and estimated execution plans (SET SHOWPLAN_XML compiles a SELECT without running it). False: LocalPilot never connects to a database.")]
    [DefaultValue(true)]
    public bool AllowDatabaseQueries { get; set; } = true;

    [Category("Database access")]
    [DisplayName("Schema in prompts")]
    [Description("When table, column, key and index names go into prompts: Off; LocalModelsOnly (only when the chat's model runs on this machine or network; the default); Always (also for cloud models).")]
    [DefaultValue(SchemaContextPolicy.LocalModelsOnly)]
    public SchemaContextPolicy SchemaContext { get; set; } = SchemaContextPolicy.LocalModelsOnly;

    [Category("Database access")]
    [DisplayName("Query timeout (seconds)")]
    [Description("Connection and command timeout of LocalPilot's metadata queries (1 to 120).")]
    [DefaultValue(10)]
    public int QueryTimeoutSeconds { get; set; } = 10;

    [Category("Database access")]
    [DisplayName("Most objects in schema context")]
    [Description("The most tables and views whose metadata goes into one prompt (1 to 500). Objects the query names come first.")]
    [DefaultValue(40)]
    public int MaxSchemaObjects { get; set; } = 40;

    [Category("Database access")]
    [DisplayName("Most schema characters")]
    [Description("The longest schema text in one prompt (1,000 to 200,000 characters).")]
    [DefaultValue(24000)]
    public int MaxSchemaChars { get; set; } = 24000;

    [Category("Connection")]
    [DisplayName("Encrypt connection")]
    [Description("Encrypt LocalPilot's own connection (SSMS 21 and 22 encrypt by default too).")]
    [DefaultValue(true)]
    public bool EncryptConnection { get; set; } = true;

    [Category("Connection")]
    [DisplayName("Trust server certificate")]
    [Description("Accept a server certificate that is not trusted (a development server with a self-signed certificate). Turn on only for servers you trust.")]
    [DefaultValue(false)]
    public bool TrustServerCertificate { get; set; }

    internal int Timeout => Math.Max(1, Math.Min(120, this.QueryTimeoutSeconds));

    internal int MaxObjects => Math.Max(1, Math.Min(500, this.MaxSchemaObjects));

    internal int SchemaBudget => Math.Max(1_000, Math.Min(200_000, this.MaxSchemaChars));
}
