using System.Diagnostics;
using LocalPilot.Acp.FileSystem;

namespace LocalPilot.VisualStudio.Editor;

/// <summary>
/// Opens Visual Studio's diff viewer for a file the agent changed: the text from before the agent's first write
/// (saved to a temp file) against the file as it is now. VisualStudio.Extensibility has no diff API for out-of-process
/// extensions, so this runs Visual Studio's own <c>vsDiffMerge.exe /t</c>, which opens the comparison as a tab in the
/// running instance; <c>devenv /diff</c> is the fallback.
/// </summary>
internal static class DiffLauncher
{
    public static void Open(ChangedFile change)
    {
        string dir = Path.Combine(Path.GetTempPath(), "LocalPilot", "diff", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string name = Path.GetFileName(change.Path);
        string before = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)}.before{Path.GetExtension(name)}");
        File.WriteAllText(before, change.Before ?? string.Empty);
        string leftTitle = change.IsNew ? $"{name} (new file)" : $"{name} (before LocalPilot)";
        string rightTitle = $"{name} (now)";
        OpenTool(before, change.Path, leftTitle, rightTitle);
    }

    private static void OpenTool(string left, string right, string leftTitle, string rightTitle)
    {
        string? ide = IdeDirectory();
        string? diffMerge = ide is null ? null : Path.Combine(ide, "CommonExtensions", "Microsoft", "TeamFoundation", "Team Explorer", "vsDiffMerge.exe");
        if (diffMerge is not null && File.Exists(diffMerge))
        {
            Start(diffMerge, "/t", left, right, leftTitle, rightTitle);
            return;
        }

        string? devenv = ide is null ? null : Path.Combine(ide, "devenv.exe");
        if (devenv is not null && File.Exists(devenv))
        {
            Start(devenv, "/diff", left, right, leftTitle, rightTitle);
            return;
        }

        throw new FileNotFoundException("Visual Studio's diff tool (vsDiffMerge.exe) was not found.");
    }

    /// <summary>
    /// Shows a proposed change before it is written: the file's current text against the text Apply would write, in
    /// Visual Studio's diff viewer (both sides are temp files, so nothing changes until the user confirms).
    /// </summary>
    public static void OpenProposed(string path, string current, string proposed)
    {
        string dir = Path.Combine(Path.GetTempPath(), "LocalPilot", "diff", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string name = Path.GetFileName(path);
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        string left = Path.Combine(dir, $"{stem}.current{ext}");
        string right = Path.Combine(dir, $"{stem}.proposed{ext}");
        File.WriteAllText(left, current);
        File.WriteAllText(right, proposed);
        OpenTool(left, right, $"{name} (now)", $"{name} (after Apply)");
    }

    /// <summary>Common7\IDE of the running Visual Studio.</summary>
    private static string? IdeDirectory()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("VSAPPIDDIR");
        if (!string.IsNullOrEmpty(fromEnv) && Directory.Exists(fromEnv))
        {
            return fromEnv;
        }

        foreach (var p in Process.GetProcessesByName("devenv"))
        {
            try
            {
                string? exe = p.MainModule?.FileName;
                if (exe is not null)
                {
                    return Path.GetDirectoryName(exe);
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Another user's or an elevated instance.
            }
            finally
            {
                p.Dispose();
            }
        }

        return null;
    }

    private static void Start(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        Process.Start(psi)?.Dispose();
    }
}
