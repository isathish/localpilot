using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>The composer's <c>@</c> menu: which token is being typed and what picking an entry does (pure, unit-tested).</summary>
public static class Mentions
{
    /// <summary>
    /// The <c>@word</c> being typed at the end of the prompt: where it starts and what follows the <c>@</c>; null when the
    /// prompt does not end in one (an <c>@</c> inside a word, an e-mail address, or a space typed after it).
    /// </summary>
    public static (int Start, string Query)? Typing(string? prompt)
    {
        string p = prompt ?? string.Empty;
        int at = p.LastIndexOf('@');
        if (at < 0 || (at > 0 && !char.IsWhiteSpace(p[at - 1])))
        {
            return null;
        }

        string q = p.Substring(at + 1);
        return q.Any(char.IsWhiteSpace) || q.Contains('@') ? null : (at, q);
    }

    /// <summary>
    /// The prompt after picking <paramref name="item"/> for the token at <paramref name="start"/>: context the agent
    /// reads (<c>@codebase</c>, a URL) stays in the text as <c>@ref </c>; a file or folder leaves the text (it becomes an
    /// attachment chip, sent as a link) and <c>Attach</c> is true.
    /// </summary>
    public static (string Prompt, bool Attach) Pick(string prompt, int start, MentionItem item)
    {
        string before = prompt.Substring(0, Math.Min(start, prompt.Length));
        return item.Kind is "file" or "folder"
            ? (before.TrimEnd() + (before.TrimEnd().Length > 0 ? " " : string.Empty), true)
            : ($"{before}@{item.Ref} ", false);
    }
}
