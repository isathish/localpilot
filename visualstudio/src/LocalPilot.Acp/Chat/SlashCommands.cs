using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>The composer's slash-command list (pure, unit-tested).</summary>
public static class SlashCommands
{
    /// <summary>
    /// The commands to offer for what is typed: only while the prompt is a single <c>/word</c> being typed (no space
    /// yet). Names starting with the typed text come first, then names or descriptions containing it.
    /// </summary>
    public static IReadOnlyList<SlashCommand> Filter(IReadOnlyList<SlashCommand> commands, string? prompt, int max = 12)
    {
        string p = prompt ?? string.Empty;
        if (p.Length == 0 || p[0] != '/' || p.Any(char.IsWhiteSpace))
        {
            return Array.Empty<SlashCommand>();
        }

        string q = p[1..];
        var starts = commands.Where(c => c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase));
        var contains = commands.Where(c => !c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase)
            && (c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || c.Description.Contains(q, StringComparison.OrdinalIgnoreCase)));
        return starts.Concat(contains).Take(max).ToList();
    }

    /// <summary>
    /// The list to show for <paramref name="prompt"/>: <see cref="Filter"/>, except while the prompt is still the text the
    /// user closed the list on (Esc), so Esc closes it until the user types again.
    /// </summary>
    public static IReadOnlyList<SlashCommand> Visible(IReadOnlyList<SlashCommand> commands, string? prompt, string? dismissedFor) =>
        dismissedFor is not null && string.Equals(prompt ?? string.Empty, dismissedFor, StringComparison.Ordinal)
            ? Array.Empty<SlashCommand>()
            : Filter(commands, prompt);

    /// <summary>The composer text after picking <paramref name="command"/>: <c>/name </c>, ready for its input.</summary>
    public static string Insert(SlashCommand command) => $"/{command.Name} ";

    /// <summary>Moves a list selection with Up/Down, wrapping around.</summary>
    public static int Move(int index, int delta, int count) => count == 0 ? -1 : (((index < 0 ? (delta > 0 ? -1 : 0) : index) + delta) % count + count) % count;
}
