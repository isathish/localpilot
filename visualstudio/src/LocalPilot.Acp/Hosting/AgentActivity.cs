using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Hosting;

/// <summary>What the agent is doing, as the IDE's native surfaces (status bar, toolbar, Task Status Center) show it.</summary>
public enum AgentActivity
{
    /// <summary>Not started yet (the chat was never opened, or the agent was stopped).</summary>
    Stopped,

    /// <summary>Starting the CLI and opening a session.</summary>
    Starting,

    /// <summary>Running and waiting for a message.</summary>
    Idle,

    /// <summary>A turn is running.</summary>
    Working,

    /// <summary>A turn is waiting for the user to answer an approval card.</summary>
    WaitingForApproval,

    /// <summary>The agent could not start or stopped (a setup problem).</summary>
    Error,
}

/// <summary>
/// The text, tooltip and icon of one activity: <see cref="Text"/> fits a status bar or a toolbar button,
/// <see cref="Icon"/> is a KnownMonikers name (theme- and high-contrast-aware in both products).
/// </summary>
public sealed record ActivityDisplay(AgentActivity Activity, string Text, string Tooltip, string Icon, bool IsAnimated);

/// <summary>Turns the agent's status, turn and approvals into one <see cref="AgentActivity"/> and its display (pure, unit-tested).</summary>
public static class AgentActivities
{
    /// <summary>The activity for an agent status, whether a turn runs, and the number of open approval cards.</summary>
    public static AgentActivity From(AgentStatus status, bool isBusy, int pendingApprovals) => status switch
    {
        AgentStatus.Error => AgentActivity.Error,
        AgentStatus.Starting => AgentActivity.Starting,
        AgentStatus.Stopped => AgentActivity.Stopped,
        _ when pendingApprovals > 0 => AgentActivity.WaitingForApproval,
        _ when isBusy => AgentActivity.Working,
        _ => AgentActivity.Idle,
    };

    /// <summary>The activity of a running host (reads its status, turn and approval cards).</summary>
    public static AgentActivity Of(AgentHost host) =>
        From(host.Status, host.Chat.IsBusy, host.Chat.PendingPermissions.Count);

    /// <summary>The display name of the session's current model ("qwen3:8b"), or null when the agent has not said.</summary>
    public static string? ModelName(IReadOnlyList<ModelChoice> models, string? currentModelId)
    {
        if (string.IsNullOrWhiteSpace(currentModelId))
        {
            return null;
        }

        var model = models.FirstOrDefault(m => string.Equals(m.Id, currentModelId, StringComparison.Ordinal));
        string name = model is { Name.Length: > 0 } ? model.Name : currentModelId!;
        return name.Trim();
    }

    /// <summary>
    /// The text of an activity: "LocalPilot: Working (qwen3:8b)". <paramref name="detail"/> is the error's first line or
    /// the approval's title; it goes in the tooltip only, so the text stays short.
    /// </summary>
    public static ActivityDisplay Describe(AgentActivity activity, string? model, string? detail = null)
    {
        string state = activity switch
        {
            AgentActivity.Stopped => "Not started",
            AgentActivity.Starting => "Starting…",
            AgentActivity.Idle => "Ready",
            AgentActivity.Working => "Working…",
            AgentActivity.WaitingForApproval => "Waiting for your approval",
            _ => "Not running",
        };
        bool showModel = model is { Length: > 0 } && activity is AgentActivity.Idle or AgentActivity.Working or AgentActivity.WaitingForApproval;
        string text = "LocalPilot: " + state + (showModel ? $" ({Shorten(model!, 40)})" : string.Empty);

        string action = activity switch
        {
            AgentActivity.WaitingForApproval => "Click to review the approval in the chat.",
            AgentActivity.Error => "Click to open the chat and fix the setup.",
            _ => "Click to open the LocalPilot chat.",
        };
        string firstLine = FirstLine(detail);
        string tooltip = string.Join(Environment.NewLine, new[] { text, firstLine, action }.Where(s => s.Length > 0));

        string icon = activity switch
        {
            AgentActivity.Starting => "StatusRunning",
            AgentActivity.Idle => "StatusOK",
            AgentActivity.Working => "StatusRunning",
            AgentActivity.WaitingForApproval => "StatusPaused",
            AgentActivity.Error => "StatusError",
            _ => "StatusStopped",
        };
        return new(activity, text, tooltip, icon, activity is AgentActivity.Starting or AgentActivity.Working);
    }

    /// <summary>The Task Status Center description of a running turn ("Waiting for your approval: Run npm test").</summary>
    public static string ProgressText(AgentActivity activity, string? model, string? approvalTitle) => activity switch
    {
        AgentActivity.WaitingForApproval => "Waiting for your approval" + (FirstLine(approvalTitle) is { Length: > 0 } t ? ": " + Shorten(t, 80) : string.Empty),
        _ => "Working…" + (model is { Length: > 0 } ? $" ({Shorten(model, 40)})" : string.Empty),
    };

    /// <summary>A line for the LocalPilot Output pane when the activity changes, or null when it is not worth a line.</summary>
    public static string? TransitionLine(AgentActivity from, AgentActivity to, string? model, string? detail)
    {
        if (from == to)
        {
            return null;
        }

        return to switch
        {
            AgentActivity.Idle when from is AgentActivity.Starting => "Agent ready" + (model is { Length: > 0 } ? $" (model {model})" : string.Empty),
            AgentActivity.Idle when from is AgentActivity.Working or AgentActivity.WaitingForApproval => "Turn finished",
            AgentActivity.Working when from is AgentActivity.WaitingForApproval => "Approval answered; working",
            AgentActivity.Working => "Turn started" + (model is { Length: > 0 } ? $" (model {model})" : string.Empty),
            AgentActivity.WaitingForApproval => "Waiting for approval" + (FirstLine(detail) is { Length: > 0 } t ? $": {t}" : string.Empty),
            AgentActivity.Error => "Agent stopped" + (FirstLine(detail) is { Length: > 0 } e ? $": {e}" : string.Empty),
            AgentActivity.Starting => "Starting the agent",
            AgentActivity.Stopped => "Agent stopped",
            _ => null,
        };
    }

    /// <summary>"[14:03:07] text": a line of the LocalPilot Output pane.</summary>
    public static string Stamp(DateTime localTime, string line) => $"[{localTime:HH:mm:ss}] {line}";

    private static string FirstLine(string? text)
    {
        string t = (text ?? string.Empty).Trim();
        int nl = t.IndexOfAny(['\r', '\n']);
        return nl < 0 ? t : t.Substring(0, nl).TrimEnd();
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text.Substring(0, max - 1) + "…";
}
