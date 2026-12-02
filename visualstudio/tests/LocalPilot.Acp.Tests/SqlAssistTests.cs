using System.Text.Json.Nodes;
using LocalPilot.Acp.Sql;
using Xunit;

namespace LocalPilot.Acp.Tests;

public class SqlTokenizerTests
{
    [Fact]
    public void StringsCommentsAndQuotedNamesAreSingleTokens()
    {
        var t = SqlTokenizer.Tokenize("SELECT 'it''s DELETE', N'x' /* a /* nested */ DROP */ FROM [Order]]s] -- UPDATE\n WHERE \"a\"\"b\" = @p AND x = 1.5e3");
        Assert.Equal(SqlTokenKind.String, t[1].Kind);
        Assert.Equal("'it''s DELETE'", t[1].Text);
        Assert.Equal("N'x'", t[3].Text);
        Assert.Equal(SqlTokenKind.Comment, t[4].Kind);
        Assert.EndsWith("DROP */", t[4].Text);
        Assert.Equal("Order]s", t[6].Value);
        Assert.Equal(SqlTokenKind.Comment, t[7].Kind);
        Assert.Equal("a\"b", t[9].Value);
        Assert.Contains(t, x => x.Kind == SqlTokenKind.Variable && x.Text == "@p");
        Assert.Contains(t, x => x.Kind == SqlTokenKind.Number && x.Text == "1.5e3");
    }

    [Fact]
    public void UnterminatedStringsAndCommentsRunToTheEnd()
    {
        Assert.Single(SqlTokenizer.Tokenize("'abc DELETE"));
        Assert.Single(SqlTokenizer.Tokenize("/* DELETE"));
        Assert.Equal("#tmp", SqlTokenizer.Tokenize("SELECT * FROM #tmp")[3].Text);
    }
}

public class ReadOnlySqlTests
{
    [Theory]
    [InlineData("SELECT * FROM dbo.Orders WHERE Id = 1")]
    [InlineData("  -- note\n(SELECT 1) UNION ALL (SELECT 2)")]
    [InlineData("WITH c AS (SELECT 1 AS x) SELECT x FROM c")]
    [InlineData("SELECT 'DELETE FROM t; DROP TABLE x' AS s, [update], [set] FROM t /* EXEC xp_cmdshell */")]
    [InlineData("SELECT o.name FROM sys.objects AS o WITH (NOLOCK) OPTION (MAXDOP 1);")]
    public void ReadOnlyBatchesPass(string sql) => Assert.True(ReadOnlySql.Check(sql).IsReadOnly, ReadOnlySql.Check(sql).Reason);

    [Theory]
    [InlineData("", "no statement")]
    [InlineData("-- only a comment", "no statement")]
    [InlineData("DELETE FROM dbo.Orders", "starts with")]
    [InlineData("sp_who", "starts with")]
    [InlineData("SELECT 1; DELETE FROM t", "DELETE")]
    [InlineData("SELECT * INTO dbo.Copy FROM dbo.Orders", "INTO")]
    [InlineData("WITH c AS (SELECT 1 AS x) DELETE FROM t", "DELETE")]
    [InlineData("SELECT 1\nGO\nDROP TABLE t", "GO")]
    [InlineData("SELECT 1; EXEC('DROP TABLE t')", "EXEC")]
    [InlineData("SELECT 1; xp_cmdshell 'dir'", "xp_cmdshell")]
    [InlineData("SELECT NEXT VALUE FOR dbo.Seq", "NEXT")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 'x', 'SELECT 1')", "OPENROWSET")]
    [InlineData("SELECT 1; SET SHOWPLAN_XML OFF", "SET")]
    [InlineData("SELECT 1 WAITFOR DELAY '01:00'", "WAITFOR")]
    [InlineData("SELECT 1; SHUTDOWN", "SHUTDOWN")]
    [InlineData("SELECT 1; BEGIN TRAN", "BEGIN")]
    [InlineData("SELECT * FROM t; TRUNCATE TABLE t", "TRUNCATE")]
    [InlineData("SELECT 1 merge t using s on 1=1 when matched then delete;", "MERGE")]
    public void AnythingThatCouldWriteIsRefused(string sql, string reason)
    {
        var check = ReadOnlySql.Check(sql);
        Assert.False(check.IsReadOnly);
        Assert.Contains(reason, check.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidOperationException>(() => ReadOnlySql.Ensure(sql));
    }

    [Fact]
    public void EveryBuiltInMetadataQueryIsReadOnly()
    {
        foreach (var q in SqlMetadataQueries.All)
        {
            Assert.True(ReadOnlySql.Check(q).IsReadOnly, q + "\n" + ReadOnlySql.Check(q).Reason);
        }
    }
}

public class SqlSchemaTests
{
    private static readonly SqlObject Orders = new(10, "dbo", "Orders", "U");
    private static readonly SqlObject Customers = new(11, "dbo", "Customers", "U");
    private static readonly SqlObject SalesOrders = new(12, "sales", "Orders", "U");
    private static readonly SqlObject Proc = new(13, "dbo", "GetOrders", "P");

    [Theory]
    [InlineData("dbo.Orders", "dbo", "Orders")]
    [InlineData("[dbo].[Order Lines]", "dbo", "Order Lines")]
    [InlineData("Sales.dbo.Orders", "dbo", "Orders")]
    [InlineData(" Orders ", null, "Orders")]
    public void ParsesObjectNames(string text, string? schema, string name)
    {
        var n = SqlObjectName.Parse(text);
        Assert.Equal(new SqlObjectName(schema, name), n);
    }

    [Theory]
    [InlineData("")]
    [InlineData("SELECT 1")]
    [InlineData("dbo.")]
    [InlineData("a.b.c.d.e")]
    public void NotANameIsNull(string text) => Assert.Null(SqlObjectName.Parse(text));

    [Fact]
    public void QuotesNamesSafely() => Assert.Equal("[a]]b].[c d]", new SqlObjectName("a]b", "c d").ToString());

    [Fact]
    public void FindsTheObjectsAQueryUses()
    {
        string sql = """
            WITH recent AS (SELECT * FROM dbo.Orders WHERE d > '2026')
            SELECT * FROM recent r
            JOIN [dbo].[Customers] c ON c.Id = r.CustomerId
            CROSS APPLY (SELECT 1 AS x) a
            LEFT JOIN #tmp t ON 1 = 1
            WHERE EXISTS (SELECT 1 FROM Audit);
            SELECT 1 FROM sales.Orders so, Lines AS l, [x y] WHERE 1 = 1;
            UPDATE dbo.Orders SET x = 1; INSERT INTO Archive (a) SELECT 1; EXEC dbo.GetOrders; MERGE INTO dbo.Target AS t USING s ON 1 = 1 WHEN MATCHED THEN DELETE;
            """;
        var names = SqlReferences.Extract(sql).Select(n => n.ToString()).ToList();
        Assert.Equal(["[dbo].[Orders]", "[dbo].[Customers]", "[Audit]", "[sales].[Orders]", "[Lines]", "[x y]", "[Archive]", "[dbo].[GetOrders]", "[dbo].[Target]"], names);
    }

    [Fact]
    public void ResolvesNamesAgainstTheCatalog()
    {
        var catalog = new[] { Orders, Customers, SalesOrders, Proc };
        var refs = new[] { new SqlObjectName(null, "orders"), new SqlObjectName("sales", "Orders"), new SqlObjectName(null, "customers"), new SqlObjectName(null, "Missing") };
        Assert.Equal([Orders, SalesOrders, Customers], SqlReferences.Resolve(refs, catalog));
    }

    [Fact]
    public void AnAmbiguousBareNameOutsideDboIsNotGuessed()
    {
        var catalog = new[] { new SqlObject(1, "a", "T", "U"), new SqlObject(2, "b", "T", "U") };
        Assert.Empty(SqlReferences.Resolve([new SqlObjectName(null, "T")], catalog));
    }

    [Theory]
    [InlineData("nvarchar", 100, 0, 0, "nvarchar(50)")]
    [InlineData("nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("varchar", 20, 0, 0, "varchar(20)")]
    [InlineData("decimal", 9, 18, 2, "decimal(18,2)")]
    [InlineData("datetime2", 8, 27, 7, "datetime2(7)")]
    [InlineData("int", 4, 10, 0, "int")]
    public void FormatsTypes(string type, int len, int precision, int scale, string expected) => Assert.Equal(expected, SqlTypes.Format(type, len, precision, scale));

    [Fact]
    public void BuildsAndDescribesASchemaFromCatalogRows()
    {
        var objects = SqlSchemaBuilder.ReadObjects([[10, "dbo", "Orders", "U "], [11, "dbo", "Customers", "U"]]);
        var b = new SqlSchemaBuilder(objects);
        b.AddColumns([
            [10, 1, "Id", "int", (short)4, (byte)10, (byte)0, false, true, false],
            [10, 2, "CustomerId", "int", (short)4, (byte)10, (byte)0, false, false, false],
            [10, 3, "Note", "nvarchar", (short)-1, (byte)0, (byte)0, true, false, false],
            [99, 1, "Other", "int", (short)4, (byte)10, (byte)0, false, false, false],
        ]);
        b.AddIndexes([
            [10, 1, "PK_Orders", "CLUSTERED", true, true, null, false, false, "Id"],
            [10, 2, "IX_Orders_Customer", "NONCLUSTERED", false, false, "([Note] IS NOT NULL)", false, true, "CustomerId"],
            [10, 2, "IX_Orders_Customer", "NONCLUSTERED", false, false, "([Note] IS NOT NULL)", true, false, "Note"],
        ]);
        b.AddForeignKeys([[10, "FK_Orders_Customers", "CustomerId", "dbo", "Customers", "Id"]]);
        b.AddRowCounts([[10, 1234567L]]);
        var schema = b.Build("Sales", truncated: false);
        string text = SqlSchemaText.Format(schema, 10_000);
        Assert.Contains("TABLE [dbo].[Orders] (~1,234,567 rows)", text);
        Assert.Contains("  [Id] int NOT NULL IDENTITY\n", text);
        Assert.Contains("  [Note] nvarchar(max) NULL\n", text);
        Assert.Contains("PRIMARY KEY PK_Orders CLUSTERED (Id)", text);
        Assert.Contains("INDEX IX_Orders_Customer NONCLUSTERED (CustomerId DESC) INCLUDE (Note) WHERE ([Note] IS NOT NULL)", text);
        Assert.Contains("FOREIGN KEY FK_Orders_Customers (CustomerId) REFERENCES [dbo].[Customers] (Id)", text);
        Assert.Contains("TABLE [dbo].[Customers]", text);
        Assert.DoesNotContain("Other", text);
    }

    [Fact]
    public void TheSchemaTextKeepsToItsBudget()
    {
        var objects = Enumerable.Range(1, 50).Select(i => new SqlObject(i, "dbo", "Table" + i, "U")).ToList();
        var b = new SqlSchemaBuilder(objects);
        b.AddColumns(objects.Select(o => new object?[] { o.Id, 1, "SomeRatherLongColumnName", "int", 4, 10, 0, false, false, false }));
        string text = SqlSchemaText.Format(b.Build("db", truncated: false), 500);
        Assert.True(text.Length < 600, text);
        Assert.Contains("more objects not shown", text);
        Assert.Contains("(The database has more objects", SqlSchemaText.Format(new SqlSchemaSnapshot("db", [], true), 100));
    }

    [Fact]
    public void WritesSelectAndInsertScriptsLocally()
    {
        var t = new SqlTableInfo(Orders);
        t.Columns.Add(new SqlColumn("Id", "int", false, true, false));
        t.Columns.Add(new SqlColumn("Name", "nvarchar(50)", false, false, false));
        t.Columns.Add(new SqlColumn("Created", "datetime2(7)", true, false, false));
        t.Columns.Add(new SqlColumn("Total", "decimal(18,2)", true, false, true));
        t.Columns.Add(new SqlColumn("Ver", "timestamp", false, false, false));
        Assert.Equal("SELECT TOP (100)\n    [Id],\n    [Name],\n    [Created],\n    [Total],\n    [Ver]\nFROM [dbo].[Orders];\n", SqlScripts.Select(t));
        string insert = SqlScripts.Insert(t)!;
        Assert.StartsWith("INSERT INTO [dbo].[Orders]\n    ([Name], [Created])\nVALUES\n    (N'' /* Name nvarchar(50) NOT NULL */,\n     SYSDATETIME() /* Created datetime2(7) NULL */);", insert);
        Assert.Null(SqlScripts.Insert(new SqlTableInfo(new SqlObject(1, "dbo", "V", "V"))));
    }
}

public class ShowPlanTests
{
    private const string Plan = """
        <?xml version="1.0" encoding="utf-16"?>
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.6" Build="16.0.1000.6">
          <BatchSequence><Batch><Statements>
            <StmtSimple StatementText="SELECT o.Id, o.Note FROM dbo.Orders o WHERE o.CustomerId = 5" StatementType="SELECT" StatementSubTreeCost="10" StatementEstRows="120">
              <QueryPlan DegreeOfParallelism="1" NonParallelPlanReason="MaxDOPSetToOne">
                <MemoryGrantInfo SerialRequiredMemory="0" SerialDesiredMemory="1024" GrantedMemory="1024" MaxUsedMemory="16" />
                <Warnings>
                  <PlanAffectingConvert ConvertIssue="Seek Plan" Expression="CONVERT_IMPLICIT(nvarchar(10),[o].[Code],0)=[@p]" />
                  <ColumnsWithNoStatistics><ColumnReference Table="[o]" Column="Note" /></ColumnsWithNoStatistics>
                </Warnings>
                <MissingIndexes>
                  <MissingIndexGroup Impact="87.5">
                    <MissingIndex Database="[Sales]" Schema="[dbo]" Table="[Orders]">
                      <ColumnGroup Usage="EQUALITY"><Column Name="[CustomerId]" ColumnId="2" /></ColumnGroup>
                      <ColumnGroup Usage="INCLUDE"><Column Name="[Note]" ColumnId="3" /></ColumnGroup>
                    </MissingIndex>
                  </MissingIndexGroup>
                </MissingIndexes>
                <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join" EstimateRows="120" EstimatedTotalSubtreeCost="10">
                  <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="50000" /></RunTimeInformation>
                  <NestedLoops>
                    <RelOp NodeId="1" PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan" EstimateRows="120" EstimatedTotalSubtreeCost="6">
                      <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="50000" /></RunTimeInformation>
                      <IndexScan><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" /></IndexScan>
                    </RelOp>
                    <RelOp NodeId="2" PhysicalOp="Key Lookup" LogicalOp="Key Lookup" EstimateRows="1" EstimateRebinds="119" EstimateRewinds="0" EstimatedTotalSubtreeCost="3.5">
                      <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="50000" /></RunTimeInformation>
                      <IndexScan Lookup="1"><Object Database="[Sales]" Schema="[dbo]" Table="[Orders]" Index="[PK_Orders]" /></IndexScan>
                    </RelOp>
                  </NestedLoops>
                </RelOp>
              </QueryPlan>
            </StmtSimple>
          </Statements></Batch></BatchSequence>
        </ShowPlanXML>
        """;

    [Fact]
    public void RecognisesPlanXml()
    {
        Assert.True(ShowPlan.IsPlanXml(Plan));
        Assert.True(ShowPlan.IsPlanXml("<ShowPlanXML xmlns=\"x\"/>"));
        Assert.False(ShowPlan.IsPlanXml("SELECT '<ShowPlanXML>'"));
        Assert.False(ShowPlan.IsPlanXml(null));
    }

    [Fact]
    public void SummarisesCostsWarningsMissingIndexesAndActualRows()
    {
        string s = ShowPlan.Summarize(Plan);
        Assert.StartsWith("Actual execution plan (SQL Server build 16.0.1000.6).", s);
        Assert.Contains("Statement 1: cost 10, estimated rows 120", s);
        Assert.Contains("SELECT o.Id, o.Note FROM dbo.Orders o WHERE o.CustomerId = 5", s);
        Assert.Contains("Not parallel: MaxDOPSetToOne", s);
        Assert.Contains("Memory grant: desired 1024 KB, granted 1024 KB, used 16 KB", s);
        Assert.Contains("Warning: PlanAffectingConvert (Seek Plan: CONVERT_IMPLICIT(nvarchar(10),[o].[Code],0)=[@p])", s);
        Assert.Contains("Warning: ColumnsWithNoStatistics ([o].Note)", s);
        Assert.Contains("Missing index: [Sales].[dbo].[Orders] ([CustomerId]) INCLUDE ([Note]), estimated impact 87.5%", s);
        Assert.Contains("Operators: 3", s);

        // Own cost: the scan 6 of 10 (60%), the lookup 3.5 (35%), the join 10 - 9.5 (5%); the scan comes first.
        int scan = s.IndexOf("[1] Clustered Index Scan on [dbo].[Orders].[PK_Orders]: 60% of cost", StringComparison.Ordinal);
        int lookup = s.IndexOf("[2] Key Lookup on [dbo].[Orders].[PK_Orders]: 35% of cost", StringComparison.Ordinal);
        int join = s.IndexOf("[0] Nested Loops (Inner Join): 5% of cost", StringComparison.Ordinal);
        Assert.True(scan >= 0 && lookup > scan && join > lookup, s);
        Assert.Contains("lookup: a covering index could remove it", s);
        Assert.Contains("est. executions 120", s);
        Assert.Contains("large scan", s);
        Assert.Contains("estimate off: estimated 120 rows, actual 50,000", s);
    }

    [Fact]
    public void AnEstimatedPlanSaysSoAndTheSummaryIsCapped()
    {
        string estimated = Plan.Replace("<RunTimeInformation><RunTimeCountersPerThread Thread=\"0\" ActualRows=\"50000\" /></RunTimeInformation>", string.Empty);
        string s = ShowPlan.Summarize(estimated);
        Assert.StartsWith("Estimated execution plan", s);
        Assert.DoesNotContain("actual", s);
        Assert.True(ShowPlan.Summarize(Plan, maxChars: 200).Length < 260);
    }

    [Fact]
    public void NotAPlanThrowsFormatException()
    {
        Assert.Throws<FormatException>(() => ShowPlan.Summarize("<root/>"));
        Assert.Throws<FormatException>(() => ShowPlan.Summarize("not xml"));
    }
}

public class SqlMessagesTests
{
    [Fact]
    public void ParsesSsmsMessages()
    {
        string text = "Msg 207, Level 16, State 1, Line 3\r\nInvalid column name 'Totl'.\r\n" +
                      "Msg 50000, Level 16, State 1, Procedure dbo.Check, Line 7 [Batch Start Line 10]\r\nBad\r\ninput.\r\n\r\n" +
                      "Completion time: 2026-12-03T10:00:00.000+00:00\r\n";
        var errors = SqlMessages.Parse(text);
        Assert.Equal(2, errors.Count);
        Assert.Equal(new SqlError(207, 16, 1, null, 3, null, "Invalid column name 'Totl'."), errors[0]);
        Assert.Equal("dbo.Check", errors[1].Procedure);
        Assert.Equal("Bad input.", errors[1].Message);
        Assert.Equal(17, errors[1].EditorLine);
        Assert.Equal("Msg 207, Level 16, State 1, Line 3: Invalid column name 'Totl'.", errors[0].ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Commands completed successfully.")]
    [InlineData("SELECT 1")]
    public void NoErrors(string? text) => Assert.False(SqlMessages.ContainsError(text));
}

public class SqlAnswerTests
{
    [Fact]
    public void TakesTheFirstSqlBlock()
    {
        Assert.Equal("SELECT 1;", SqlAnswer.ExtractSql("Here:\n```python\nx\n```\n```sql\nSELECT 1;\n```\nDone."));
        Assert.Equal("SELECT 2;", SqlAnswer.ExtractSql("```\nSELECT 2;\n```"));
        Assert.Equal("SELECT 3;", SqlAnswer.ExtractSql("```tsql\r\nSELECT 3;\r\n```"));
        Assert.Null(SqlAnswer.ExtractSql("No code here."));
        Assert.Null(SqlAnswer.ExtractSql("```sql\nSELECT 4;"));
    }

    [Fact]
    public void AnInsertionIsCommentedAndWarnsWhenItWrites()
    {
        string read = SqlAnswer.ForInsertion("top customers\nby revenue", "SELECT 1;");
        Assert.Equal("-- LocalPilot: top customers\n-- Generated by a model: review it before you run it.\nSELECT 1;\n", read);
        Assert.Contains("-- WARNING: this script changes data or schema.", SqlAnswer.ForInsertion("archive", "DELETE FROM t WHERE d < '2020';"));
        Assert.DoesNotContain("WARNING", SqlAnswer.ForInsertion("x", "DECLARE @a int = 1; SELECT @a;"));
    }

    [Theory]
    [InlineData("select a,b from t where x=1", "SELECT a,\n       b\nFROM t\nWHERE x = 1;")]
    [InlineData("select a -- c1\nfrom t", "SELECT a  --   c1\nFROM t")]
    [InlineData("SELECT [a] FROM t", "SELECT [a] FROM t")]
    public void FormattingThatKeepsTheQueryPasses(string original, string formatted) => Assert.True(SqlFormatCheck.SameQuery(original, formatted));

    [Theory]
    [InlineData("select a from t where x=1", "SELECT a FROM t WHERE x = 2")]
    [InlineData("select a from t", "SELECT a FROM t WHERE 1 = 0")]
    [InlineData("select a from T", "SELECT a FROM t")]
    [InlineData("select a from t", "SELECT [a] FROM t")]
    [InlineData("select 'a' from t", "SELECT 'A' FROM t")]
    [InlineData("select a -- keep me\nfrom t", "SELECT a FROM t")]
    public void FormattingThatChangesTheQueryFails(string original, string formatted) => Assert.False(SqlFormatCheck.SameQuery(original, formatted));
}

public class SqlAccessTests
{
    [Theory]
    [InlineData(SchemaContextPolicy.Off, false, false)]
    [InlineData(SchemaContextPolicy.LocalModelsOnly, false, true)]
    [InlineData(SchemaContextPolicy.LocalModelsOnly, true, false)]
    [InlineData(SchemaContextPolicy.LocalModelsOnly, null, false)]
    [InlineData(SchemaContextPolicy.Always, true, true)]
    [InlineData(SchemaContextPolicy.Always, null, true)]
    public void SchemaConsent(SchemaContextPolicy policy, bool? remote, bool allowed) => Assert.Equal(allowed, SqlConsent.MayAttachSchema(policy, remote));

    [Fact]
    public void TellsWhetherTheChatModelIsRemote()
    {
        var list = JsonNode.Parse("""
            {"defaultModel":"ollama/qwen3:8b","models":[
              {"id":"ollama/qwen3:8b","name":"qwen3","providerId":"ollama","remote":false,"isDefault":true},
              {"id":"openai/gpt-5","name":"gpt-5","providerId":"openai","remote":true,"isDefault":false}]}
            """);
        Assert.False(SqlConsent.IsRemote(list, "ollama/qwen3:8b"));
        Assert.True(SqlConsent.IsRemote(list, "openai/gpt-5"));
        Assert.False(SqlConsent.IsRemote(list, null));
        Assert.Null(SqlConsent.IsRemote(list, "other/model"));
        Assert.Null(SqlConsent.IsRemote(null, "x"));
    }

    [Theory]
    [InlineData(@"CONTOSO\ana", SqlAuthKind.Windows)]
    [InlineData(@"contoso\ANA", SqlAuthKind.Windows)]
    [InlineData(@"CONTOSO\bob", SqlAuthKind.OtherWindowsUser)]
    [InlineData("sa", SqlAuthKind.SqlLogin)]
    [InlineData("ana@contoso.com", SqlAuthKind.EntraId)]
    [InlineData(null, SqlAuthKind.Unknown)]
    [InlineData(" ", SqlAuthKind.Unknown)]
    public void InfersTheAuthentication(string? login, SqlAuthKind kind)
    {
        Assert.Equal(kind, SqlAuth.Infer(login, @"CONTOSO\ana"));
        Assert.Equal(kind is SqlAuthKind.OtherWindowsUser or SqlAuthKind.EntraId, SqlAuth.Unsupported(kind) is not null);
    }

    [Fact]
    public void ReadsObjectExplorerUrns()
    {
        Assert.Equal(new SqlUrnInfo("SQL01\\PROD", "Sales", "Table", "dbo", "Order's"), SqlUrn.Parse("Server[@Name='SQL01\\PROD']/Database[@Name='Sales']/Table[@Name='Order''s' and @Schema='dbo']"));
        Assert.Equal(new SqlUrnInfo("s", "d", "Table", "dbo", "T"), SqlUrn.Parse("Server[@Name='s']/Database[@Name='d']/Table[@Name='T' and @Schema='dbo']/Column[@Name='c']"));
        Assert.Equal(new SqlUrnInfo("s", "d", "StoredProcedure", "app", "p"), SqlUrn.Parse("Server[@Name='s']/Database[@Name='d']/StoredProcedure[@Name='p' and @Schema='app']"));
        Assert.Equal(new SqlUrnInfo("s", "d", null, null, null), SqlUrn.Parse("Server[@Name='s']/Database[@Name='d']"));
        Assert.Null(SqlUrn.Parse("Table[@Name='x']"));
        Assert.Null(SqlUrn.Parse(null));
    }
}

public class SqlFeaturePromptTests
{
    private static readonly SqlConnectionInfo Conn = new("SQL01", "Sales", @"CONTOSO\ana");
    private static readonly SqlEditorContext Query = new("q.sql", "SELECT *\r\nFROM dbo.Orders\r\nWHERE Totl > 1", false, Conn);

    [Fact]
    public void OptimizeAsksForIndexesAndRewritesWithReasonsAndUsesTheSchema()
    {
        string p = SqlPrompts.Optimize(Query, "TABLE [dbo].[Orders]\n  [Id] int NOT NULL\n");
        Assert.Contains("Optimize this T-SQL query", p);
        Assert.Contains("CREATE INDEX", p);
        Assert.Contains("reason", p);
        Assert.Contains("do not suggest an index that already exists", p);
        Assert.Contains("Database schema (read-only metadata", p);
        Assert.Contains("TABLE [dbo].[Orders]", p);
        Assert.Contains("Do not run anything", p);
        Assert.Contains("say which indexes you assume exist", SqlPrompts.Optimize(Query, null));
        Assert.DoesNotContain("Database schema", SqlPrompts.Optimize(Query, null));
    }

    [Fact]
    public void ExplainPlanCarriesTheSummaryAndTheQuery()
    {
        string p = SqlPrompts.ExplainPlan("Estimated execution plan.\nStatement 1: cost 1", Query, null);
        Assert.Contains("```text\nEstimated execution plan.\nStatement 1: cost 1\n```", p);
        Assert.Contains("FROM dbo.Orders", p);
        Assert.Contains("database `Sales` on server `SQL01`", p);
        Assert.DoesNotContain("The query:", SqlPrompts.ExplainPlan("x", null, null));
    }

    [Fact]
    public void ExplainErrorNumbersTheQueryLinesAndMapsBatchLines()
    {
        string p = SqlPrompts.ExplainError("Msg 207, Level 16, State 1, Line 3 [Batch Start Line 0]\nInvalid column name 'Totl'.", Query, null);
        Assert.Contains("Invalid column name 'Totl'.", p);
        Assert.Contains("query window line 3", p);
        Assert.Contains("1| SELECT *\n2| FROM dbo.Orders\n3| WHERE Totl > 1", p);
        Assert.Contains("corrected T-SQL in one ```sql block", p);
    }

    [Fact]
    public void WriteSqlAsksForOneBlockAndSaysItIsNeverRun()
    {
        string p = SqlPrompts.WriteSql("top 10 customers by revenue", Conn, "TABLE [dbo].[Customers]\n", "SELECT 1");
        Assert.Contains("Request: top 10 customers by revenue", p);
        Assert.Contains("exactly one ```sql code block", p);
        Assert.Contains("it never runs it", p);
        Assert.Contains("read-only query unless the request asks", p);
        Assert.Contains("The query window already holds", p);
        Assert.Contains("TABLE [dbo].[Customers]", p);
        Assert.Contains("not connected", SqlPrompts.WriteSql("x", null, null, null));
    }

    [Fact]
    public void FormatAsksForLayoutOnly()
    {
        string p = SqlPrompts.Format(Query);
        Assert.Contains("Change only whitespace, line breaks and the case of keywords", p);
        Assert.Contains("```sql\nSELECT *\nFROM dbo.Orders\nWHERE Totl > 1\n```", p);
    }

    [Theory]
    [InlineData(SqlObjectAction.Explain, "Explain the table [dbo].[Orders]")]
    [InlineData(SqlObjectAction.Document, "Write documentation for the table [dbo].[Orders]")]
    [InlineData(SqlObjectAction.GenerateTests, "tSQLt unit tests for the table [dbo].[Orders]")]
    public void ObjectActions(SqlObjectAction action, string expected)
    {
        string p = SqlPrompts.ObjectAction(action, new SqlObjectName("dbo", "Orders"), "table", Conn, "TABLE [dbo].[Orders]\n", "CREATE VIEW v AS SELECT 1");
        Assert.Contains(expected, p);
        Assert.Contains("Metadata (read-only", p);
        Assert.Contains("```sql\nCREATE VIEW v AS SELECT 1\n```", p);
        Assert.Contains("could not read the object's metadata", SqlPrompts.ObjectAction(action, new SqlObjectName("dbo", "Orders"), "table", null, null, null));
    }
}
