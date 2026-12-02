using System.Text.RegularExpressions;

namespace LocalPilot.Acp.Text;

/// <summary>
/// <c>#file:path</c> references in a prompt (Copilot style): resolved against the working folder (or absolute), kept
/// only when the file exists, so the prompt carries them as <c>resource_link</c> blocks the agent reads.
/// </summary>
public static partial class PromptReferences
{
    public static IReadOnlyList<string> Files(string prompt, string? workingDirectory, Func<string, bool> fileExists)
    {
        var found = new List<string>();
        foreach (Match m in FileRef().Matches(prompt ?? string.Empty))
        {
            string raw = m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["p"].Value.TrimEnd('.', ',', ';', ':', ')', '!', '?');
            if (raw.Length == 0)
            {
                continue;
            }

            string full;
            try
            {
                full = Path.IsPathRooted(raw) || workingDirectory is null ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(workingDirectory, raw));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (fileExists(full) && !found.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                found.Add(full);
            }
        }

        return found;
    }

    // A cached Regex rather than [GeneratedRegex]: this assembly also builds for .NET Framework (the SSMS package).
    private static Regex? s_FileRef;
    private static Regex FileRef() => s_FileRef ??= new Regex("""(?<![\w#])#file:(?:"(?<q>[^"]+)"|(?<p>\S+))""");
}
