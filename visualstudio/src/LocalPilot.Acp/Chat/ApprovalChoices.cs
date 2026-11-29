using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>An approval card button: label (with an access key), tooltip and whether it allows.</summary>
public sealed record ApprovalChoice(string OptionId, string Label, string Tooltip, bool IsAllow, int Order);

/// <summary>Maps ACP permission options to the card's buttons: Allow once, Allow for this chat, Deny (in that order).</summary>
public static class ApprovalChoices
{
    public static IReadOnlyList<ApprovalChoice> For(IEnumerable<PermissionOption> options) =>
        options.Select(o => o.Kind switch
            {
                "allow_once" => new ApprovalChoice(o.OptionId, "_Allow once", o.Name, true, 0),
                "allow_always" => new ApprovalChoice(o.OptionId, "Allow for this _chat", o.Name, true, 1),
                "reject_once" or "reject_always" => new ApprovalChoice(o.OptionId, "_Deny", o.Name, false, 2),
                _ => new ApprovalChoice(o.OptionId, o.Name, o.Name, o.IsAllow, 3),
            })
            .OrderBy(c => c.Order)
            .ToList();

    /// <summary>The card's footer once it is no longer waiting.</summary>
    public static string StatusText(PermissionState state, string? choice) => state switch
    {
        PermissionState.Answered => $"You chose: {choice}",
        PermissionState.Cancelled => "Not answered (stopped)",
        _ => "Waiting for your approval",
    };
}
