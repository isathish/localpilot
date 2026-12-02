namespace LocalPilot.Acp.Hosting;

/// <summary>Finds a program on PATH and in its usual install folders (pure, unit-tested; the probe is injected).</summary>
public static class ExecutableSearch
{
    public const string OllamaDownloadUrl = "https://ollama.com/download";

    /// <summary>The first <paramref name="exe"/> in the folders of <paramref name="pathVariable"/> that exists.</summary>
    public static string? FindOnPath(string exe, string? pathVariable, Func<string, bool> fileExists, char separator = ';')
    {
        foreach (string dir in (pathVariable ?? string.Empty).Split([separator], StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string full = Path.Combine(dir.Trim().Trim('"'), exe);
                if (fileExists(full))
                {
                    return full;
                }
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry.
            }
        }

        return null;
    }

    /// <summary>
    /// Ollama's command-line program: on PATH (<c>ollama.exe</c>, then <c>ollama</c>), else the per-user install folder
    /// (<c>%LOCALAPPDATA%\Programs\Ollama\ollama.exe</c>); null when Ollama is not installed.
    /// </summary>
    public static string? FindOllama(string? pathVariable, string? localAppData, Func<string, bool> fileExists, char separator = ';')
    {
        string? onPath = FindOnPath("ollama.exe", pathVariable, fileExists, separator) ?? FindOnPath("ollama", pathVariable, fileExists, separator);
        if (onPath is not null)
        {
            return onPath;
        }

        if (string.IsNullOrEmpty(localAppData))
        {
            return null;
        }

        string installed = Path.Combine(localAppData, "Programs", "Ollama", "ollama.exe");
        return fileExists(installed) ? installed : null;
    }
}
