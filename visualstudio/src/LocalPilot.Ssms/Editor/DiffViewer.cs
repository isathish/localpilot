using System.IO;
using LocalPilot.Acp.FileSystem;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace LocalPilot.Ssms.Editor;

/// <summary>
/// The shell's own diff viewer (<see cref="IVsDifferenceService"/>, <c>SVsDifferenceService</c>), which SSMS has as part
/// of the Visual Studio shell: a file the agent changed against its text from before the first write, or the text Apply
/// would write against the file's current text. The "before" side is a temp file; nothing is written to the file itself.
/// </summary>
internal static class DiffViewer
{
    /// <summary>Compares a changed file with its text from before LocalPilot's first write.</summary>
    public static void ShowChange(IVsDifferenceService diff, ChangedFile change)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string name = Path.GetFileName(change.Path);
        string before = TempFile(name, "before", change.Before ?? string.Empty);
        Open(
            diff,
            before,
            change.Path,
            $"{name}: LocalPilot's changes",
            change.IsNew ? $"{name} (new file)" : $"{name} (before LocalPilot)",
            $"{name} (now)",
            leftTemporary: true,
            rightTemporary: false);
    }

    /// <summary>Shows what Apply would change: <paramref name="current"/> against <paramref name="proposed"/>.</summary>
    public static void ShowProposed(IVsDifferenceService diff, string name, string current, string proposed)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        string left = TempFile(name, "current", current);
        string right = TempFile(name, "proposed", proposed);
        Open(diff, left, right, $"{name}: Apply", $"{name} (now)", $"{name} (after Apply)", leftTemporary: true, rightTemporary: true);
    }

    private static void Open(IVsDifferenceService diff, string left, string right, string caption, string leftLabel, string rightLabel, bool leftTemporary, bool rightTemporary)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        uint options = 0;
        if (leftTemporary)
        {
            options |= (uint)__VSDIFFSERVICEOPTIONS.VSDIFFOPT_LeftFileIsTemporary;
        }

        if (rightTemporary)
        {
            options |= (uint)__VSDIFFSERVICEOPTIONS.VSDIFFOPT_RightFileIsTemporary;
        }

        var frame = diff.OpenComparisonWindow2(left, right, caption, caption, leftLabel, rightLabel, string.Empty, string.Empty, options);
        if (frame is not null)
        {
            ErrorHandler.ThrowOnFailure(frame.Show());
        }
    }

    private static string TempFile(string name, string tag, string text)
    {
        string dir = Path.Combine(Path.GetTempPath(), "LocalPilot", "diff", Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)}.{tag}{Path.GetExtension(name)}");
        File.WriteAllText(file, text);
        return file;
    }
}
