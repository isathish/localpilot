using EnvDTE;
using EnvDTE80;
using LocalPilot.Acp.Text;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms.Native;

/// <summary>
/// Reads SSMS's Error List (T-SQL IntelliSense and parse errors) through DTE's public ErrorList automation object, for
/// "Fix Errors with LocalPilot".
/// </summary>
internal static class ErrorListReader
{
    public static IReadOnlyList<ErrorListEntry> Read(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var list = new List<ErrorListEntry>();
        ErrorItems? items = dte.ToolWindows?.ErrorList?.ErrorItems;
        if (items is null)
        {
            return list;
        }

        for (int i = 1; i <= items.Count; i++)
        {
            ErrorItem item = items.Item(i);
            var severity = item.ErrorLevel switch
            {
                vsBuildErrorLevel.vsBuildErrorLevelHigh => ErrorListSeverity.Error,
                vsBuildErrorLevel.vsBuildErrorLevelMedium => ErrorListSeverity.Warning,
                _ => ErrorListSeverity.Message,
            };
            string? file = string.IsNullOrEmpty(item.FileName) ? null : item.FileName;
            list.Add(new ErrorListEntry(severity, item.Description ?? string.Empty, file, item.Line, item.Column, string.IsNullOrEmpty(item.Project) ? null : item.Project));
        }

        return list;
    }

    /// <summary>The active document's full path, or null.</summary>
    public static string? ActiveDocumentPath(DTE2 dte)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            return dte.ActiveDocument?.FullName is { Length: > 0 } path ? path : null;
        }
        catch (ArgumentException)
        {
            // A document without a file (some designers) throws here.
            return null;
        }
    }
}
