using System.IO;
using EnvDTE;
using EnvDTE80;
using LocalPilot.Acp.Sql;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms;

/// <summary>
/// The active SSMS query window, through DTE (public automation API): its text or selection, its file name, and its
/// connection as the window caption shows it (<see cref="SqlCaption"/>). SSMS has no public API for a query window's
/// connection, so nothing here touches SSMS's private assemblies.
/// </summary>
internal static class QueryWindow
{
    /// <summary>The active document's SQL context, or null when no text document is active.</summary>
    public static SqlEditorContext? Read(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var doc = dte.ActiveDocument;
        if (doc?.Object("TextDocument") is not TextDocument text)
        {
            return null;
        }

        string selection = text.Selection?.Text ?? string.Empty;
        bool isSelection = selection.Trim().Length > 0;
        string body = isSelection ? selection : text.StartPoint.CreateEditPoint().GetText(text.EndPoint);
        if (body.Trim().Length == 0)
        {
            return null;
        }

        string caption = doc.ActiveWindow?.Caption ?? dte.ActiveWindow?.Caption ?? doc.Name;
        return new SqlEditorContext(SqlCaption.FileName(caption), body, isSelection, SqlCaption.Parse(caption));
    }

    /// <summary>Whether a text document is active (the query window commands show only then).</summary>
    public static bool IsTextDocumentActive(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return dte.ActiveDocument?.Object("TextDocument") is TextDocument;
    }

    /// <summary>Inserts at the caret of the active text document, replacing its selection (one undo step).</summary>
    public static bool Insert(DTE2 dte, string code)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (dte.ActiveDocument?.Object("TextDocument") is not TextDocument text || dte.ActiveDocument.ReadOnly)
        {
            return false;
        }

        bool undo = !dte.UndoContext.IsOpen;
        if (undo)
        {
            dte.UndoContext.Open("Insert from LocalPilot");
        }

        try
        {
            text.Selection.Insert(code.Replace("\r\n", "\n").Replace("\n", "\r\n"), (int)vsInsertFlags.vsInsertFlagsContainNewText);
        }
        finally
        {
            if (undo)
            {
                dte.UndoContext.Close();
            }
        }

        return true;
    }

    /// <summary>The open solution's directory, if any.</summary>
    public static string? SolutionDirectory(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string? file = dte.Solution?.FullName;
        return string.IsNullOrEmpty(file) ? null : Path.GetDirectoryName(file);
    }
}
