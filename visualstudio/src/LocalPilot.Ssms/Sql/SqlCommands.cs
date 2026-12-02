using System.ComponentModel.Design;
using System.Data.SqlClient;
using EnvDTE80;
using LocalPilot.Acp.Sql;
using LocalPilot.Ssms.Chat;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;

namespace LocalPilot.Ssms.Sql;

/// <summary>
/// The SQL commands of the "LocalPilot SQL" menu (query window right-click menu and Tools menu): Write SQL, Optimize
/// Query, Explain Execution Plan, Explain Error, Format SQL and Database Object. Prompts and checks are LocalPilot.Acp.Sql
/// (unit-tested); this class reads the editor, asks <see cref="SqlDatabase"/> for read-only metadata and plans, and
/// talks to the chat. Nothing here ever runs a user's query: generated SQL is inserted for review only.
/// </summary>
internal sealed class SqlCommands
{
    private readonly AsyncPackage package;
    private readonly JoinableTaskFactory jtf;
    private readonly DTE2 dte;
    private readonly Func<SqlOptions> options;
    private readonly Func<ChatPaneViewModel> chat;
    private readonly Func<Task> showChat;
    private readonly IVsMonitorSelection? monitor;
    private readonly Action<string> log;
    private readonly SqlDatabase database;

    public SqlCommands(AsyncPackage package, DTE2 dte, Func<SqlOptions> options, Func<ChatPaneViewModel> chat, Func<Task> showChat, IVsMonitorSelection? monitor, Action<string> log)
    {
        this.package = package;
        this.jtf = package.JoinableTaskFactory;
        this.dte = dte;
        this.options = options;
        this.chat = chat;
        this.showChat = showChat;
        this.monitor = monitor;
        this.log = log;
        this.database = new SqlDatabase(options, async (server, login) =>
        {
            await this.jtf.SwitchToMainThreadAsync();
            return SqlDialogs.AskLogin(server, login);
        });
    }

    public void Register(IMenuCommandService commands)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        this.Add(commands, PackageIds.WriteSql, this.WriteSqlAsync);
        this.Add(commands, PackageIds.OptimizeQuery, this.OptimizeAsync);
        this.Add(commands, PackageIds.ExplainPlan, this.ExplainPlanAsync);
        this.Add(commands, PackageIds.ExplainError, this.ExplainErrorAsync);
        this.Add(commands, PackageIds.FormatSql, this.FormatAsync);
        this.Add(commands, PackageIds.DatabaseObject, this.DatabaseObjectAsync);
    }

    private CancellationToken Token => this.package.DisposalToken;

    private void Add(IMenuCommandService commands, int id, Func<Task> run)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        commands.AddCommand(new MenuCommand((_, _) => this.Run(run), new CommandID(PackageIds.CommandSet, id)));
    }

    private void Run(Func<Task> work) => _ = this.jtf.RunAsync(async () =>
    {
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        try
        {
            await work();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.log($"SQL command error: {e}");
            await this.jtf.SwitchToMainThreadAsync();
            this.Info(e is SqlException s ? $"SQL Server: {s.Message}" : e.Message);
        }
    });

    private async Task WriteSqlAsync()
    {
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        var snap = QueryEditor.Snapshot(this.dte);
        string? request = SqlDialogs.AskText(
            "LocalPilot: Write SQL",
            "Describe the query you want",
            "LocalPilot writes T-SQL and inserts it at the cursor of the query window for you to review. It never runs it. Ctrl+Enter accepts.",
            string.Empty);
        if (request is null)
        {
            return;
        }

        var conn = snap?.Context.Connection;
        string? current = snap is null || ShowPlan.IsPlanXml(snap.FullText) ? null : snap.Context.Text;
        string? schema = await this.SchemaAsync(conn, request, fillWithDatabase: true);
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        await this.showChat();
        string? answer = await this.chat().AskAsync(SqlPrompts.WriteSql(request, conn, schema, current), "Write SQL: " + request);
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        string? sql = SqlAnswer.ExtractSql(answer);
        if (answer is null)
        {
            return;
        }

        if (sql is null)
        {
            this.chat().AddNotice("The answer has no SQL block, so nothing was inserted.");
            return;
        }

        if (snap is null || !QueryEditor.InsertAtCaret(this.dte, snap.Document, SqlAnswer.ForInsertion(request, sql)))
        {
            this.chat().AddNotice("No query window to insert into: open one and use Insert on the code block.");
            return;
        }

        this.dte.StatusBar.Text = "LocalPilot inserted the SQL. Review it before you run it.";
    }

    private async Task OptimizeAsync()
    {
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        var snap = this.RequireQuery();
        if (snap is null)
        {
            return;
        }

        string? schema = await this.SchemaAsync(snap.Context.Connection, snap.Context.Text, fillWithDatabase: false);
        await this.SendAsync(SqlPrompts.Optimize(snap.Context, schema), (snap.Context.IsSelection ? "Optimize the selection in " : "Optimize ") + snap.Context.FileName);
    }

    private async Task ExplainPlanAsync()
    {
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        var snap = QueryEditor.Snapshot(this.dte);
        if (snap is null)
        {
            this.Info("Open a query window, or an execution plan's XML (right-click a plan, then Show Execution Plan XML…), first.");
            return;
        }

        if (ShowPlan.IsPlanXml(snap.FullText))
        {
            string summary = ShowPlan.Summarize(snap.FullText);
            await this.SendAsync(SqlPrompts.ExplainPlan(summary, null, null), "Explain the execution plan in " + snap.Context.FileName);
            return;
        }

        const string Manual = "For this query, show the plan in SSMS (Display Estimated Execution Plan, or Include Actual Execution Plan and run it), right-click the plan, choose Show Execution Plan XML…, and run Explain Execution Plan in that window.";
        var conn = snap.Context.Connection;
        if (conn is null)
        {
            this.Info("The query window is not connected. " + Manual);
            return;
        }

        if (!this.options().AllowDatabaseQueries)
        {
            this.Info("Read-only database queries are turned off (Tools > Options > LocalPilot > SQL). " + Manual);
            return;
        }

        var check = ReadOnlySql.Check(snap.Context.Text);
        if (!check.IsReadOnly)
        {
            this.Info($"LocalPilot asks the server for an estimated plan only for a read-only SELECT. {check.Reason} {Manual}");
            return;
        }

        this.dte.StatusBar.Text = "LocalPilot is getting the estimated execution plan…";
        string xml = await Task.Run(() => this.database.EstimatedPlanAsync(conn, snap.Context.Text, this.Token));
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        string text = ShowPlan.Summarize(xml);
        string? schema = await this.SchemaAsync(conn, snap.Context.Text, fillWithDatabase: false);
        await this.SendAsync(SqlPrompts.ExplainPlan(text, snap.Context, schema), "Explain the estimated plan of " + snap.Context.FileName);
    }

    private async Task ExplainErrorAsync()
    {
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        var snap = QueryEditor.Snapshot(this.dte);
        if (snap is not null && ShowPlan.IsPlanXml(snap.FullText))
        {
            snap = null;
        }

        string clipboard = string.Empty;
        try
        {
            clipboard = System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : string.Empty;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // The clipboard is busy; start empty.
        }

        string? messages = SqlDialogs.AskText(
            "LocalPilot: Explain Error",
            "Error messages",
            "In the Messages tab, select the messages (Ctrl+A) and copy them (Ctrl+C). LocalPilot fills this in when the clipboard holds a SQL Server error. The query window's text is sent with it.",
            SqlMessages.ContainsError(clipboard) ? clipboard.Trim() : string.Empty);
        if (messages is null)
        {
            return;
        }

        string? schema = await this.SchemaAsync(snap?.Context.Connection, snap?.Context.Text, fillWithDatabase: false);
        var first = SqlMessages.Parse(messages).FirstOrDefault();
        await this.SendAsync(SqlPrompts.ExplainError(messages, snap?.Context, schema), first is null ? "Explain this error" : $"Explain error {first.Number}: {first.Message}");
    }

    private async Task FormatAsync()
    {
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        var snap = this.RequireQuery();
        if (snap is null)
        {
            return;
        }

        if (snap.Context.Text.Length > SqlPrompts.MaxQueryChars)
        {
            this.Info($"Select at most {SqlPrompts.MaxQueryChars:N0} characters to format.");
            return;
        }

        await this.showChat();
        string? answer = await this.chat().AskAsync(SqlPrompts.Format(snap.Context), (snap.Context.IsSelection ? "Format the selection in " : "Format ") + snap.Context.FileName);
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        if (answer is null)
        {
            return;
        }

        string? sql = SqlAnswer.ExtractSql(answer);
        string original = snap.Context.Text;
        if (sql is null || !SqlFormatCheck.SameQuery(original, sql))
        {
            this.chat().AddNotice("LocalPilot did not apply the formatting: the answer changes more than the layout (or has no SQL block). Compare it yourself, and use Insert if you want it.");
            return;
        }

        string leading = original.Substring(0, original.Length - original.TrimStart().Length);
        string trailing = original.Substring(original.TrimEnd().Length);
        if (!QueryEditor.Replace(this.dte, snap, leading.Replace("\r\n", "\n") + sql + trailing.Replace("\r\n", "\n")))
        {
            this.chat().AddNotice("The query changed while LocalPilot was formatting it, so nothing was replaced. Use Insert on the code block instead.");
            return;
        }

        this.dte.StatusBar.Text = "LocalPilot formatted the SQL (Undo reverts it).";
    }

    private async Task DatabaseObjectAsync()
    {
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        SqlConnectionInfo? conn = null;
        SqlObjectName? candidate = null;
        if (QueryEditor.ObjectExplorerSelection(this.dte, this.monitor) is { Server: not null, Database: not null } node)
        {
            conn = new SqlConnectionInfo(node.Server, node.Database, null);
            candidate = node.Name is null ? null : new SqlObjectName(node.Schema, node.Name);
        }
        else if (QueryEditor.Snapshot(this.dte) is QuerySnapshot snap)
        {
            conn = snap.Context.Connection;
            candidate = snap.Context.IsSelection ? SqlObjectName.Parse(snap.Context.Text) : null;
        }

        if (conn is null)
        {
            this.Info("Open a connected query window (and select an object's name in it, if you like), or select a database object in Object Explorer, then run this command again.");
            return;
        }

        if (!this.options().AllowDatabaseQueries)
        {
            this.Info("This command reads the database's list of objects. Allow read-only database queries in Tools > Options > LocalPilot > SQL.");
            return;
        }

        var objects = await Task.Run(() => this.database.ListObjectsAsync(conn, this.Token));
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        var preselected = candidate is null ? null : SqlReferences.Resolve([candidate], objects).FirstOrDefault();
        var picked = SqlDialogs.PickObject(conn.Database, objects, preselected);
        if (picked is null)
        {
            return;
        }

        var (obj, command) = picked.Value;

        var schema = await Task.Run(() => this.database.ReadSchemaAsync(conn, [obj], false, this.Token));
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        var info = schema.Objects.FirstOrDefault() ?? new SqlTableInfo(obj);
        switch (command)
        {
            case ObjectCommand.GenerateSelect:
                if (obj.Kind is not ("table" or "view"))
                {
                    this.Info("Generate SELECT is for tables and views.");
                    return;
                }

                this.InsertScript(SqlScripts.Select(info), "SELECT");
                return;
            case ObjectCommand.GenerateInsert:
                if (SqlScripts.Insert(info) is not string insert)
                {
                    this.Info("Generate INSERT is for tables.");
                    return;
                }

                this.InsertScript(insert, "INSERT");
                return;
        }

        var (allowed, _) = await this.SchemaConsentAsync();
        await this.jtf.SwitchToMainThreadAsync(this.Token);
        string? definition = allowed && obj.Kind != "table" ? await Task.Run(() => this.database.ReadDefinitionAsync(conn, obj.Id, this.Token)) : null;
        var action = command switch
        {
            ObjectCommand.Document => SqlObjectAction.Document,
            ObjectCommand.GenerateTests => SqlObjectAction.GenerateTests,
            _ => SqlObjectAction.Explain,
        };
        string verb = action switch
        {
            SqlObjectAction.Document => "Document",
            SqlObjectAction.GenerateTests => "Write tSQLt tests for",
            _ => "Explain",
        };
        string? metadata = allowed ? SqlSchemaText.Describe(info) : null;
        await this.SendAsync(SqlPrompts.ObjectAction(action, obj.FullName, obj.Kind, conn, metadata, definition), $"{verb} {obj.FullName}");
    }

    private void InsertScript(string script, string what)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var doc = this.dte.ActiveDocument;
        if (doc is not null && QueryEditor.InsertAtCaret(this.dte, doc, script))
        {
            this.dte.StatusBar.Text = $"LocalPilot inserted a {what} script. Review it before you run it.";
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(script);
            this.Info($"No query window is open, so the {what} script is on the clipboard.");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            this.Info($"No query window is open to insert the {what} script into.");
        }
    }

    /// <summary>The query window's snapshot, or null after telling the user what is missing.</summary>
    private QuerySnapshot? RequireQuery()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var snap = QueryEditor.Snapshot(this.dte);
        if (snap is null || snap.Context.Text.Trim().Length == 0 || ShowPlan.IsPlanXml(snap.FullText))
        {
            this.Info("Open a query window with a query (or select part of one) first.");
            return null;
        }

        return snap;
    }

    private async Task SendAsync(string prompt, string display)
    {
        await this.showChat();
        await this.chat().SendAsync(prompt, display);
    }

    /// <summary>Whether schema may go into prompts now (the option, and for "local models only" the chat's model); the reason when not.</summary>
    private async Task<(bool Allowed, string? Reason)> SchemaConsentAsync()
    {
        var o = this.options();
        if (!o.AllowDatabaseQueries || o.SchemaContext == SchemaContextPolicy.Off)
        {
            return (false, null);
        }

        bool? remote = null;
        if (o.SchemaContext == SchemaContextPolicy.LocalModelsOnly)
        {
            var (models, current) = await this.chat().GetModelsAsync();
            remote = SqlConsent.IsRemote(models, current);
        }

        return SqlConsent.MayAttachSchema(o.SchemaContext, remote)
            ? (true, null)
            : (false, "Schema was not attached: the chat's model is not a local one. To share table and column names with it, set Tools > Options > LocalPilot > SQL > Schema in prompts to Always.");
    }

    /// <summary>
    /// The schema text for a prompt, or null (no consent, no connection, or an error, which is logged and noted in the chat).
    /// The objects <paramref name="sql"/> names come first; <paramref name="fillWithDatabase"/> adds the database's other
    /// tables and views up to the cap.
    /// </summary>
    private async Task<string?> SchemaAsync(SqlConnectionInfo? conn, string? sql, bool fillWithDatabase)
    {
        if (conn is null)
        {
            return null;
        }

        var (allowed, reason) = await this.SchemaConsentAsync();
        if (!allowed)
        {
            if (reason is not null)
            {
                this.chat().AddNotice(reason);
            }

            return null;
        }

        var o = this.options();
        try
        {
            await this.jtf.SwitchToMainThreadAsync(this.Token);
            this.dte.StatusBar.Text = "LocalPilot is reading the schema…";
            var objects = await Task.Run(() => this.database.ListObjectsAsync(conn, this.Token));
            var chosen = SqlReferences.Resolve(SqlReferences.Extract(sql), objects).ToList();
            if (fillWithDatabase)
            {
                chosen.AddRange(objects.Where(x => x.Kind is "table" or "view" && !chosen.Contains(x)));
            }

            if (chosen.Count == 0)
            {
                return null;
            }

            bool truncated = chosen.Count > o.MaxObjects;
            var snapshot = await Task.Run(() => this.database.ReadSchemaAsync(conn, chosen.Take(o.MaxObjects).ToList(), truncated, this.Token));
            return SqlSchemaText.Format(snapshot, o.SchemaBudget);
        }
        catch (Exception e) when (e is SqlException or SqlAccessException or InvalidOperationException)
        {
            this.log($"Schema read failed: {e}");
            this.chat().AddNotice($"LocalPilot could not read the schema of {conn.Database} on {conn.Server}, so it is not attached: {e.Message}");
            return null;
        }
        finally
        {
            await this.jtf.SwitchToMainThreadAsync();
            this.dte.StatusBar.Text = string.Empty;
        }
    }

    private void Info(string message)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        VsShellUtilities.ShowMessageBox(this.package, message, "LocalPilot", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }
}
