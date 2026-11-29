namespace LocalPilot.Acp.Workspace;

/// <summary>The folder the agent works in, and whether it is the no-solution fallback.</summary>
public sealed record WorkspaceChoice(string Path, bool IsFallback);

/// <summary>What to do when the solution (and so the right working folder) changes under a running chat.</summary>
public enum FolderSwitch
{
    /// <summary>Keep the current folder.</summary>
    None,

    /// <summary>Start a new chat in the new folder now (nothing would be lost).</summary>
    SwitchNow,

    /// <summary>Offer the switch: the current chat has a conversation the user may want to keep.</summary>
    Offer,
}

/// <summary>
/// Picks the agent's working folder: the open solution's (or folder's) directory, else a LocalPilot folder in the
/// user's profile so the chat works with no code open. Pure, so the choice and the switch rules are unit-tested.
/// </summary>
public static class WorkspaceFolder
{
    public const string NoFolderNotice = "No folder open: chatting without project files. Open a folder or solution to let LocalPilot edit it.";

    /// <summary>The no-solution folder: <c>%USERPROFILE%\LocalPilot</c>.</summary>
    public static string FallbackFor(string userProfile) => System.IO.Path.Combine(userProfile, "LocalPilot");

    public static WorkspaceChoice Choose(string? solutionDirectory, string userProfile, Func<string, bool> directoryExists)
    {
        if (!string.IsNullOrWhiteSpace(solutionDirectory) && directoryExists(solutionDirectory))
        {
            return new WorkspaceChoice(Normalize(solutionDirectory), false);
        }

        return new WorkspaceChoice(Normalize(FallbackFor(userProfile)), true);
    }

    /// <summary>
    /// Whether a chat running in <paramref name="current"/> should move to <paramref name="next"/>. Closing the solution
    /// never moves a chat (its folder is still valid); opening one moves an empty chat at once and offers to move a chat
    /// that has a conversation.
    /// </summary>
    public static FolderSwitch Decide(string? current, WorkspaceChoice next, bool hasConversation)
    {
        if (string.IsNullOrEmpty(current) || next.IsFallback || SameFolder(current, next.Path))
        {
            return FolderSwitch.None;
        }

        return hasConversation ? FolderSwitch.Offer : FolderSwitch.SwitchNow;
    }

    public static bool SameFolder(string? a, string? b) =>
        a is not null && b is not null && string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        string root = System.IO.Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length ? full.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar) : full;
    }
}
