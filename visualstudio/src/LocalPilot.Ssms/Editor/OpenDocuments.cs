using System.IO;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms.Editor;

/// <summary>
/// SSMS's open documents (query windows and other text editors) through DTE, the public automation API: find one by
/// path, read its buffer, replace its text as one Undo step, and open a file. Every member runs on the UI thread.
/// </summary>
internal static class OpenDocuments
{
    /// <summary>The open text document for <paramref name="path"/>, or null.</summary>
    public static TextDocument? FindOpen(DTE2 dte, string path, out Document? document)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        document = null;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        foreach (Document d in dte.Documents)
        {
            string name;
            try
            {
                name = d.FullName;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                continue; // a document that is closing
            }

            if (string.Equals(name, full, StringComparison.OrdinalIgnoreCase) && d.Object("TextDocument") is TextDocument text)
            {
                document = d;
                return text;
            }
        }

        return null;
    }

    /// <summary>All the text of a document's buffer (unsaved changes included).</summary>
    public static string Text(TextDocument text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return text.StartPoint.CreateEditPoint().GetText(text.EndPoint);
    }

    /// <summary>
    /// Replaces all of a document's text as one Undo step named <paramref name="undoName"/>, so Ctrl+Z in the query window
    /// puts the text back. <paramref name="crlf"/> turns line breaks into the editor's CRLF (a code block from an answer);
    /// a file the agent writes keeps its own.
    /// </summary>
    public static void ReplaceAll(DTE2 dte, TextDocument text, string content, string undoName, bool crlf)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        bool undo = !dte.UndoContext.IsOpen;
        if (undo)
        {
            dte.UndoContext.Open(undoName);
        }

        try
        {
            var start = text.StartPoint.CreateEditPoint();
            start.ReplaceText(text.EndPoint, crlf ? Crlf(content) : content, (int)vsEPReplaceTextOptions.vsEPReplaceTextKeepMarkers);
        }
        finally
        {
            if (undo)
            {
                dte.UndoContext.Close();
            }
        }
    }

    /// <summary>Opens a file in SSMS (a .sql file opens in a query window).</summary>
    public static void Open(DTE2 dte, string path)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        dte.ItemOperations.OpenFile(path);
    }

    /// <summary>The active document's path when it is a file on disk, else null (an unsaved query window).</summary>
    public static string? ActiveFile(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            string? name = dte.ActiveDocument?.FullName;
            return !string.IsNullOrEmpty(name) && Path.IsPathRooted(name) && File.Exists(name) ? name : null;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>The active text document and its document, or null.</summary>
    public static TextDocument? Active(DTE2 dte, out Document? document)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        document = dte.ActiveDocument;
        return document?.Object("TextDocument") as TextDocument;
    }

    private static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");
}
