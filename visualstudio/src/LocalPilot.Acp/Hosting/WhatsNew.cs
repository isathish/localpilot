namespace LocalPilot.Acp.Hosting;

/// <summary>
/// "What's new" after an update, without telemetry: the last version the user ran is kept in a local file and
/// compared with the running one. Nothing is sent anywhere; the release notes open only when the user asks.
/// </summary>
public static class WhatsNew
{
    /// <summary>LocalPilot's release notes (the CHANGELOG on GitHub).</summary>
    public const string ReleaseNotesUrl = "https://github.com/isathish/localpilot/blob/main/CHANGELOG.md";

    /// <summary>
    /// True when the user just updated: a version was recorded before and the running one is newer. A first install
    /// (nothing recorded) and a downgrade say nothing.
    /// </summary>
    public static bool ShouldAnnounce(string? lastSeen, string current)
    {
        if (string.IsNullOrWhiteSpace(lastSeen) || !TryParse(current, out var now) || !TryParse(lastSeen!, out var before))
        {
            return false;
        }

        return now > before;
    }

    /// <summary>The one-line notice of an update ("LocalPilot was updated to 1.14.0.").</summary>
    public static string Notice(string current) => $"LocalPilot was updated to {current}.";

    /// <summary>
    /// Reads the version recorded in <paramref name="stateFile"/>, records <paramref name="current"/>, and says whether
    /// to announce an update. A missing or unreadable file counts as a first install.
    /// </summary>
    public static bool CheckAndRecord(string stateFile, string current)
    {
        string? last = null;
        try
        {
            if (File.Exists(stateFile))
            {
                last = File.ReadAllText(stateFile).Trim();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            last = null;
        }

        bool announce = ShouldAnnounce(last, current);
        if (!string.Equals(last, current, StringComparison.Ordinal))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(stateFile)!);
                File.WriteAllText(stateFile, current);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Not recorded: the next start asks again, which is harmless.
            }
        }

        return announce;
    }

    private static bool TryParse(string text, out Version version)
    {
        // "1.14.0-beta.1" and "v1.14.0" compare by their numeric part.
        string t = text.Trim().TrimStart('v', 'V');
        int cut = t.IndexOfAny(['-', '+', ' ']);
        if (cut >= 0)
        {
            t = t.Substring(0, cut);
        }

        return Version.TryParse(t, out version!);
    }
}
