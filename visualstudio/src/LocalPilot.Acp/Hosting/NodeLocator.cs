using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LocalPilot.Acp.Hosting;

/// <summary>A Node.js found on this machine.</summary>
public sealed record NodeInstall(string Path, Version Version);

/// <summary>Why no usable Node.js was found, with what was tried.</summary>
public sealed record NodeProblem(string Message, IReadOnlyList<string> Tried);

/// <summary>
/// Finds a Node.js the CLI can run on: the configured path, else <c>node</c> on PATH, else the usual install folders
/// (the nodejs.org installer, nvm-windows, Volta, fnm, Scoop, Chocolatey, Homebrew). VS Code's own Node (inside
/// Electron) is not a standalone runtime and is never used.
/// </summary>
public static partial class NodeLocator
{
    /// <summary>The oldest Node.js the CLI supports.</summary>
    public static readonly Version Minimum = new(18, 17, 0);

    public const string DownloadUrl = "https://nodejs.org/en/download";

    /// <summary>Parses <c>v20.11.1</c> (or <c>20.11.1</c>); null when it is not a version.</summary>
    public static Version? ParseVersion(string? output)
    {
        var m = VersionPattern().Match(output ?? string.Empty);
        return m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)) : null;
    }

    /// <summary>The paths to try, in order (duplicates removed; missing files are skipped by <see cref="Find"/>).</summary>
    public static IReadOnlyList<string> Candidates(string? configured, string? pathVariable, bool windows, Func<string, string?> env)
    {
        var list = new List<string>();
        string exe = windows ? "node.exe" : "node";
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string c = configured.Trim().Trim('"');
            list.Add(Directory.Exists(c) ? System.IO.Path.Combine(c, exe) : c);
        }

        foreach (string dir in (pathVariable ?? string.Empty).Split(windows ? ';' : ':').Select(d => d.Trim()).Where(d => d.Length > 0))
        {
            // VS Code's install folder can be on PATH (its `bin` has the `code` launcher, not a node runtime).
            if (dir.Contains("Microsoft VS Code", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            list.Add(System.IO.Path.Combine(dir.Trim('"'), exe));
        }

        void Add(string? root, params string[] parts)
        {
            if (!string.IsNullOrEmpty(root))
            {
                list.Add(System.IO.Path.Combine([root, .. parts]));
            }
        }

        if (windows)
        {
            Add(env("ProgramFiles"), "nodejs", exe);
            Add(env("ProgramW6432"), "nodejs", exe);
            Add(env("ProgramFiles(x86)"), "nodejs", exe);
            Add(env("LOCALAPPDATA"), "Programs", "nodejs", exe);
            Add(env("NVM_SYMLINK"), exe);
            Add(env("LOCALAPPDATA"), "Volta", "bin", exe);
            Add(env("ProgramFiles"), "Volta", exe);
            Add(env("FNM_MULTISHELL_PATH"), exe);
            Add(env("USERPROFILE"), "scoop", "apps", "nodejs", "current", exe);
            Add(env("USERPROFILE"), "scoop", "apps", "nodejs-lts", "current", exe);
            Add(env("ChocolateyInstall"), "bin", exe);
        }
        else
        {
            Add("/opt/homebrew/bin", exe);
            Add("/usr/local/bin", exe);
            Add("/usr/bin", exe);
            Add(env("HOME"), ".volta", "bin", exe);
        }

        return list.Distinct(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
    }

    /// <summary>The first candidate that runs and is new enough; otherwise a message saying what to install.</summary>
    public static (NodeInstall? Node, NodeProblem? Problem) Find(string? configured, Func<string, Version?>? probe = null)
    {
        bool windows = NetCompat.IsWindows;
        probe ??= Probe;
        var tried = new List<string>();
        NodeInstall? tooOld = null;
        foreach (string c in Candidates(configured, Environment.GetEnvironmentVariable("PATH"), windows, Environment.GetEnvironmentVariable))
        {
            if (!File.Exists(c))
            {
                continue;
            }

            var v = probe(c);
            tried.Add(v is null ? $"{c} (did not run)" : $"{c} (v{v})");
            if (v is null)
            {
                continue;
            }

            if (v >= Minimum)
            {
                return (new NodeInstall(c, v), null);
            }

            tooOld ??= new NodeInstall(c, v);
        }

        string message = tooOld is not null
            ? $"LocalPilot needs Node.js {Minimum} or newer; the newest found is v{tooOld.Version} ({tooOld.Path}). Install the current LTS from {DownloadUrl} and restart LocalPilot."
            : !string.IsNullOrWhiteSpace(configured)
                ? $"The Node.js path in Tools > Options > LocalPilot ({configured}) does not run. Fix it, or clear it to detect Node.js, then restart LocalPilot. Download: {DownloadUrl}"
                : $"LocalPilot needs Node.js {Minimum} or newer, and none was found on PATH or in the usual install folders. Install the LTS from {DownloadUrl} (or set its path in Tools > Options > LocalPilot), then restart LocalPilot.";
        return (null, new NodeProblem(message, tried));
    }

    /// <summary>Runs <c>node --version</c>; null when it does not answer within 10 seconds.</summary>
    public static Version? Probe(string path)
    {
        try
        {
            var psi = new ProcessStartInfo(path, "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(10_000))
            {
                NetCompat.KillTree(p);
                return null;
            }

            return ParseVersion(output.GetAwaiter().GetResult());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    // A cached Regex rather than [GeneratedRegex]: this assembly also builds for .NET Framework (the SSMS package).
    private static Regex? s_VersionPattern;
    private static Regex VersionPattern() => s_VersionPattern ??= new Regex(@"v?(\d+)\.(\d+)\.(\d+)");
}
