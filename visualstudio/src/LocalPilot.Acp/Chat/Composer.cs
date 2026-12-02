using LocalPilot.Acp.Hosting;

namespace LocalPilot.Acp.Chat;

/// <summary>What the composer shows and allows, from the agent's status and the chat's state.</summary>
public sealed record ComposerState(bool CanSend, bool ShowStop, bool CanEdit, string Placeholder);

/// <summary>The send / stop state machine of the composer (pure, unit-tested).</summary>
public static class Composer
{
    public static ComposerState Compute(AgentStatus status, bool isBusy, bool hasText, int attachments)
    {
        if (isBusy)
        {
            return new ComposerState(false, true, true, "LocalPilot is working. Press Stop (Esc) to end the turn.");
        }

        bool hasInput = hasText || attachments > 0;
        return status switch
        {
            // Sending starts the agent when it is stopped or failed (the send retries the start).
            AgentStatus.Starting => new ComposerState(false, false, true, "Starting LocalPilot…"),
            _ => new ComposerState(hasInput, false, true, "Ask LocalPilot, or type #file:path to add a file. Enter sends, Shift+Enter adds a line."),
        };
    }

    /// <summary>
    /// The composer while a turn may take more input (<paramref name="canQueue"/>): typing stays possible and Send adds
    /// the message to the running turn (or queues it), next to Stop.
    /// </summary>
    public static ComposerState Compute(AgentStatus status, bool isBusy, bool hasText, int attachments, bool canQueue)
    {
        if (isBusy && canQueue)
        {
            return new ComposerState(hasText || attachments > 0, true, true, "LocalPilot is working. Enter adds your message to this turn, Alt+Enter sends it after this turn, Esc stops.");
        }

        return Compute(status, isBusy, hasText, attachments);
    }

    /// <summary>A chat title from its first prompt: one line, at most <paramref name="max"/> characters.</summary>
    public static string TitleFrom(string prompt, int max = 60)
    {
        string line = (prompt ?? string.Empty).Trim().Split('\n')[0].Trim();
        if (line.Length == 0)
        {
            return "New chat";
        }

        return line.Length <= max ? line : line[..(max - 1)].TrimEnd() + "…";
    }
}

/// <summary>When the conversation counts as scrolled away from its newest content (pure, unit-tested).</summary>
public static class ScrollFollow
{
    /// <summary>A few pixels of slack: layout rounding must not show "Jump to latest" at the bottom.</summary>
    public const double Slack = 4;

    public static bool IsAway(double verticalOffset, double scrollableHeight) => scrollableHeight - verticalOffset > Slack;
}
