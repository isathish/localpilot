using LocalPilot.Acp.Sql;
using Xunit;

namespace LocalPilot.Acp.Tests;

public class SqlCaptionTests
{
    [Theory]
    [InlineData(@"SQLQuery1.sql - MYSERVER.AdventureWorks (CONTOSO\ana (57))", "MYSERVER", "AdventureWorks", @"CONTOSO\ana")]
    [InlineData(@"SQLQuery1.sql - MYSERVER.AdventureWorks (CONTOSO\ana (57))*", "MYSERVER", "AdventureWorks", @"CONTOSO\ana")]
    [InlineData(@"SQLQuery2.sql - (local).master (sa (52)) [Read Only]", "(local)", "master", "sa")]
    [InlineData(@"Report.sql - SQL01\PROD.Sales (CONTOSO\John Smith (61))", @"SQL01\PROD", "Sales", @"CONTOSO\John Smith")]
    [InlineData("q.sql - contoso.database.windows.net.orders (ana@contoso.com (88))", "contoso.database.windows.net", "orders", "ana@contoso.com")]
    [InlineData("C:\\work\\a - b.sql - srv.db (me (1))", "srv", "db", "me")]
    public void ReadsTheConnectionFromAQueryWindowCaption(string caption, string server, string database, string login)
    {
        var c = SqlCaption.Parse(caption);
        Assert.NotNull(c);
        Assert.Equal(server, c!.Server);
        Assert.Equal(database, c.Database);
        Assert.Equal(login, c.Login);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SQLQuery1.sql - not connected")]
    [InlineData("Object Explorer")]
    [InlineData("Program.cs")]
    [InlineData("SQLQuery1.sql - nodot (sa (52))")]
    public void NoConnectionWhenTheCaptionHasNone(string? caption) => Assert.Null(SqlCaption.Parse(caption));

    [Theory]
    [InlineData("SQLQuery1.sql - MYSERVER.master (sa (52))", "SQLQuery1.sql")]
    [InlineData("SQLQuery1.sql* - MYSERVER.master (sa (52))", "SQLQuery1.sql")]
    [InlineData("SQLQuery3.sql - not connected", "SQLQuery3.sql")]
    [InlineData(@"C:\work\a - b.sql - srv.db (me (1))", @"C:\work\a - b.sql")]
    [InlineData("", "query.sql")]
    public void FileName(string caption, string name) => Assert.Equal(name, SqlCaption.FileName(caption));

    [Theory]
    [InlineData("MYSERVER", "SQL Server")]
    [InlineData(@"SQL01\PROD", "SQL Server")]
    [InlineData("contoso.database.windows.net", "Azure SQL Database")]
    [InlineData("tcp:contoso.database.windows.net,1433", "Azure SQL Database")]
    [InlineData("mi1.abc123def456.database.windows.net", "Azure SQL Managed Instance")]
    [InlineData("mi1.public.abc123def456.database.windows.net,3342", "Azure SQL Managed Instance")]
    [InlineData("ws1-ondemand.sql.azuresynapse.net", "Azure Synapse Analytics")]
    [InlineData("abc.datawarehouse.fabric.microsoft.com", "SQL in Microsoft Fabric")]
    public void Platform(string server, string platform) => Assert.Equal(platform, new SqlConnectionInfo(server, "db", null).Platform);
}

public class SqlPromptTests
{
    private static readonly SqlConnectionInfo Conn = new("contoso.database.windows.net", "orders", "ana");

    [Fact]
    public void ExplainNamesTheConnectionFencesTheQueryAndAsksNotToRunIt()
    {
        string p = SqlPrompts.Explain(new SqlEditorContext("SQLQuery1.sql", "SELECT *\r\nFROM dbo.Orders", false, Conn));
        Assert.Contains("Explain this T-SQL query from SQL Server Management Studio (SQLQuery1.sql)", p);
        Assert.Contains("database `orders` on server `contoso.database.windows.net` (Azure SQL Database)", p);
        Assert.Contains("Do not run it", p);
        Assert.Contains("```sql\nSELECT *\nFROM dbo.Orders\n```\n", p);
        Assert.DoesNotContain("\r", p);
    }

    [Fact]
    public void ASelectionIsCalledASelectionAndAMissingConnectionIsSaid()
    {
        string p = SqlPrompts.Explain(new SqlEditorContext("q.sql", "SELECT 1", true, null));
        Assert.Contains("T-SQL selection", p);
        Assert.Contains("not connected", p);
    }

    [Fact]
    public void BackticksInTheQueryGetALongerFence()
    {
        string p = SqlPrompts.Attach(new SqlEditorContext("q.sql", "SELECT '```' AS x", false, Conn));
        Assert.Contains("````sql\nSELECT '```' AS x\n````\n", p);
    }

    [Fact]
    public void AHugeScriptIsCutWithANote()
    {
        string p = SqlPrompts.Attach(new SqlEditorContext("q.sql", new string('x', SqlPrompts.MaxQueryChars + 10), false, null));
        Assert.Contains("Only the first", p);
        Assert.DoesNotContain(new string('x', SqlPrompts.MaxQueryChars + 1), p);
    }
}

public class WindowsArgumentTests
{
    // The quoting rules CommandLineToArgvW (and Node.js on Windows) read back; used for .NET Framework, which has no ArgumentList.
    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("", "\"\"")]
    [InlineData(@"C:\Program Files\LocalPilot\cli.js", "\"C:\\Program Files\\LocalPilot\\cli.js\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
    [InlineData(@"a\\b", @"a\\b")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    public void Quotes(string arg, string quoted) => Assert.Equal(quoted, NetCompat.WindowsArgument(arg));
}
