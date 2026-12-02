using System.ComponentModel;
using EnvDTE;
using EnvDTE80;
using LocalPilot.Acp.Sql;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace LocalPilot.Ssms.Sql;

/// <summary>A query window's document, its SQL context, and the character range the context came from.</summary>
internal sealed record QuerySnapshot(Document Document, SqlEditorContext Context, int Start, int End, string FullText);

/// <summary>
/// The query window through DTE (public automation API) for the SQL commands: a snapshot with the range of the selection
/// (or the whole text), insertion at the caret of a given document, and a guarded replacement of a range. Every edit is
/// one Undo step; nothing here runs a query.
/// </summary>
internal static class QueryEditor
{
    /// <summary>The active text document's text or selection, its connection (from the caption), and the range; null when none.</summary>
    public static QuerySnapshot? Snapshot(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var doc = dte.ActiveDocument;
        if (doc?.Object("TextDocument") is not TextDocument text)
        {
            return null;
        }

        string full = text.StartPoint.CreateEditPoint().GetText(text.EndPoint);
        var sel = text.Selection;
        string selected = sel?.Text ?? string.Empty;
        bool isSelection = selected.Trim().Length > 0;
        int start = isSelection ? sel!.TopPoint.AbsoluteCharOffset : text.StartPoint.AbsoluteCharOffset;
        int end = isSelection ? sel!.BottomPoint.AbsoluteCharOffset : text.EndPoint.AbsoluteCharOffset;
        string caption = doc.ActiveWindow?.Caption ?? dte.ActiveWindow?.Caption ?? doc.Name;
        var context = new SqlEditorContext(SqlCaption.FileName(caption), isSelection ? selected : full, isSelection, SqlCaption.Parse(caption));
        return new QuerySnapshot(doc, context, start, end, full);
    }

    /// <summary>Inserts text at the caret of <paramref name="doc"/> (on a line of its own), replacing nothing; false if the document is gone or read-only.</summary>
    public static bool InsertAtCaret(DTE2 dte, Document doc, string code)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!IsOpen(dte, doc) || doc.ReadOnly || doc.Object("TextDocument") is not TextDocument text)
        {
            return false;
        }

        doc.Activate();
        var sel = text.Selection;
        sel.Collapse();
        string prefix = sel.ActivePoint.LineCharOffset > 1 ? "\n" : string.Empty;
        return Edit(dte, "Insert SQL from LocalPilot", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            sel.Insert(Crlf(prefix + code), (int)vsInsertFlags.vsInsertFlagsContainNewText);
        });
    }

    /// <summary>Replaces the snapshot's range with <paramref name="replacement"/>, only if the range still holds the snapshot's text.</summary>
    public static bool Replace(DTE2 dte, QuerySnapshot snapshot, string replacement)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (!IsOpen(dte, snapshot.Document) || snapshot.Document.ReadOnly || snapshot.Document.Object("TextDocument") is not TextDocument text)
        {
            return false;
        }

        var from = text.CreateEditPoint();
        from.MoveToAbsoluteOffset(snapshot.Start);
        var to = text.CreateEditPoint();
        to.MoveToAbsoluteOffset(snapshot.End);
        if (Normalize(from.GetText(to)) != Normalize(snapshot.Context.Text))
        {
            return false;
        }

        snapshot.Document.Activate();
        return Edit(dte, "Format SQL with LocalPilot", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            from.ReplaceText(to, Crlf(replacement), (int)vsEPReplaceTextOptions.vsEPReplaceTextKeepMarkers);
        });
    }

    /// <summary>
    /// Object Explorer's selected node, read the way the Properties window reads it: the shell's selection container
    /// (IVsMonitorSelection, a public VS shell service) and the node's property descriptors (Urn, or Name and Schema).
    /// SSMS does not document what its nodes expose, so this is best effort; null when nothing usable is selected.
    /// </summary>
    public static SqlUrnInfo? ObjectExplorerSelection(DTE2 dte, IVsMonitorSelection? monitor)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string caption = dte.ActiveWindow?.Caption ?? string.Empty;
        if (monitor is null || !caption.StartsWith("Object Explorer", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (ErrorHandler.Failed(monitor.GetCurrentSelection(out var hierarchy, out _, out _, out var container)))
        {
            return null;
        }

        try
        {
            if (System.Runtime.InteropServices.Marshal.GetObjectForIUnknown(container) is not Microsoft.VisualStudio.Shell.Interop.ISelectionContainer selection)
            {
                return null;
            }

            var objects = new object[1];
            if (ErrorHandler.Failed(selection.CountObjects((uint)Microsoft.VisualStudio.Shell.Interop.Constants.GETOBJS_SELECTED, out uint count)) || count == 0 ||
                ErrorHandler.Failed(selection.GetObjects((uint)Microsoft.VisualStudio.Shell.Interop.Constants.GETOBJS_SELECTED, 1, objects)) || objects[0] is null)
            {
                return null;
            }

            var props = TypeDescriptor.GetProperties(objects[0]);
            string? Get(string name) => props.Find(name, ignoreCase: true)?.GetValue(objects[0])?.ToString();
            if (SqlUrn.Parse(Get("Urn")) is SqlUrnInfo urn)
            {
                return urn;
            }

            string? server = Get("Server") ?? Get("ServerName");
            string? database = Get("Database") ?? Get("DatabaseName");
            string? name = Get("Name");
            return server is null ? null : new SqlUrnInfo(server, database, null, Get("Schema"), name);
        }
        catch (Exception e) when (e is InvalidCastException or System.Runtime.InteropServices.COMException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            if (hierarchy != IntPtr.Zero)
            {
                System.Runtime.InteropServices.Marshal.Release(hierarchy);
            }

            if (container != IntPtr.Zero)
            {
                System.Runtime.InteropServices.Marshal.Release(container);
            }
        }
    }

    private static bool IsOpen(DTE2 dte, Document doc)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            return dte.Documents.Cast<Document>().Any(d => d == doc) && doc.FullName.Length >= 0;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    private static bool Edit(DTE2 dte, string name, Action edit)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        bool undo = !dte.UndoContext.IsOpen;
        if (undo)
        {
            dte.UndoContext.Open(name);
        }

        try
        {
            edit();
            return true;
        }
        finally
        {
            if (undo)
            {
                dte.UndoContext.Close();
            }
        }
    }

    private static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static string Normalize(string s) => (s ?? string.Empty).Replace("\r\n", "\n");
}
