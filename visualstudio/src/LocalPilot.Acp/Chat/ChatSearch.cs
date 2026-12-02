using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>The Chats list's search box (pure, unit-tested).</summary>
public static class ChatSearch
{
    /// <summary>The chats whose title contains <paramref name="filter"/> (all of them for an empty filter).</summary>
    public static IReadOnlyList<ChatThread> ByTitle(IReadOnlyList<ChatThread> chats, string? filter)
    {
        string f = (filter ?? string.Empty).Trim();
        return f.Length == 0 ? chats : chats.Where(c => c.Title.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
    }

    /// <summary>
    /// Title matches and the agent's message matches together: each chat once, with the matching line of its messages
    /// when the agent found one, in the list's order.
    /// </summary>
    public static IReadOnlyList<ChatThread> Merge(IReadOnlyList<ChatThread> chats, string? filter, IReadOnlyList<ChatSearchHit> hits)
    {
        var byId = hits.GroupBy(h => h.SessionId).ToDictionary(g => g.Key, g => g.First());
        var titled = new HashSet<string>(ByTitle(chats, filter).Select(c => c.SessionId));
        return chats
            .Where(c => titled.Contains(c.SessionId) || byId.ContainsKey(c.SessionId))
            .Select(c => byId.TryGetValue(c.SessionId, out var h) && h.Snippet.Length > 0 ? c with { Snippet = h.Snippet } : c)
            .ToList();
    }
}
