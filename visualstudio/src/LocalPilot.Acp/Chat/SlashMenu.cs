using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>
/// The composer's slash-command list and picked command, without any UI (unit-tested; the SSMS chat binds to it, and
/// it follows the Visual Studio chat's behavior): typing a lone <c>/word</c> opens the list, Up and Down move the
/// highlight (wrapping), Enter or Tab picks it, which turns the command into a chip and empties the text box for its
/// input, and Esc closes the list until the text changes, or, with the list closed, removes the picked command.
/// Not thread-safe: use it from one thread (the UI's).
/// </summary>
public sealed class SlashMenu
{
    private readonly List<SlashCommand> matches = new();
    private string? dismissedFor;

    /// <summary>The commands listed for the current text, best match first.</summary>
    public IReadOnlyList<SlashCommand> Matches => this.matches;

    /// <summary>The highlighted entry of <see cref="Matches"/>, or -1.</summary>
    public int Index { get; private set; } = -1;

    /// <summary>The picked command (shown as a chip), or null.</summary>
    public SlashCommand? Pending { get; private set; }

    public bool IsOpen => this.matches.Count > 0;

    /// <summary><c>/name</c> of the picked command, or empty.</summary>
    public string PendingText => this.Pending is null ? string.Empty : $"/{this.Pending.Name}";

    /// <summary>The picked command's input hint, or empty.</summary>
    public string PendingHint => this.Pending?.Hint ?? string.Empty;

    /// <summary>Esc has something to do: close the list, or remove the picked command.</summary>
    public bool CanClose => this.IsOpen || this.Pending is not null;

    /// <summary>Refilters for the composer's text. Returns whether the list changed (its entries, not the highlight).</summary>
    public bool Update(IReadOnlyList<SlashCommand> commands, string? prompt)
    {
        string text = prompt ?? string.Empty;
        if (this.dismissedFor is not null && this.dismissedFor != text)
        {
            // Typing again after Esc brings the list back.
            this.dismissedFor = null;
        }

        var next = this.Pending is not null ? Array.Empty<SlashCommand>() : SlashCommands.Visible(commands, text, this.dismissedFor);
        if (next.Select(m => m.Name).SequenceEqual(this.matches.Select(m => m.Name)))
        {
            return false;
        }

        this.matches.Clear();
        this.matches.AddRange(next);
        this.Index = this.matches.Count > 0 ? 0 : -1;
        return true;
    }

    /// <summary>Up (-1) or Down (+1).</summary>
    public void Move(int delta) => this.Index = SlashCommands.Move(this.Index, delta, this.matches.Count);

    /// <summary>
    /// Picks <paramref name="command"/> (the highlighted one when null): it becomes the pending chip and the list closes.
    /// Returns false when there was nothing to pick. The composer's text should then be emptied.
    /// </summary>
    public bool Pick(SlashCommand? command = null)
    {
        command ??= this.Index >= 0 && this.Index < this.matches.Count ? this.matches[this.Index] : null;
        if (command is null)
        {
            return false;
        }

        this.Pending = command;
        this.matches.Clear();
        this.Index = -1;
        return true;
    }

    /// <summary>Esc: closes the list until the text changes, or, with no list, removes the picked command.</summary>
    public void Close(IReadOnlyList<SlashCommand> commands, string? prompt)
    {
        if (this.IsOpen)
        {
            this.dismissedFor = prompt ?? string.Empty;
        }
        else
        {
            this.Pending = null;
        }

        this.Update(commands, prompt);
    }

    /// <summary>Removes the picked command (sent, or its chip's close button).</summary>
    public void ClearPending(IReadOnlyList<SlashCommand> commands, string? prompt)
    {
        this.Pending = null;
        this.Update(commands, prompt);
    }

    /// <summary>
    /// Whether Enter should pick the highlighted command rather than send: the list is open, and the text is not already
    /// a complete command that takes no input (<c>/cost</c> runs at once).
    /// </summary>
    public bool EnterPicks(string? typed)
    {
        string t = (typed ?? string.Empty).Trim();
        bool exactNoInput = this.matches.Any(m => string.Equals($"/{m.Name}", t, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(m.Hint));
        return !exactNoInput && this.IsOpen && this.Index >= 0;
    }

    /// <summary>The composer's hint: the picked command's, or <paramref name="fallback"/> (from <see cref="Composer"/>).</summary>
    public string Placeholder(string fallback, bool busy) =>
        this.Pending is null || busy
            ? fallback
            : this.PendingHint.Length > 0
                ? $"{this.PendingText} {this.PendingHint}. Enter runs it, Esc removes it."
                : $"{this.PendingText}: press Enter to run it, Esc to remove it.";
}
