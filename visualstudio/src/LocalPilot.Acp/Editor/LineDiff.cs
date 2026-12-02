namespace LocalPilot.Acp.Editor;

/// <summary>
/// Which lines of a file are new or changed since an earlier version (VS Code's added/modified line highlights for the
/// agent's edits, src/agent/changeTracker.ts). Lines are compared without their line breaks (\n or \r\n). The common
/// head and tail are skipped first; the rest is a longest-common-subsequence match, and when that would be too large
/// (a rewrite of a big file) every line in between counts as changed.
/// </summary>
public static class LineDiff
{
    /// <summary>The largest middle part (lines before × lines after) matched line by line.</summary>
    public const int MaxCells = 1_000_000;

    /// <summary>Zero-based numbers of the lines of <paramref name="after"/> that are not in <paramref name="before"/>, ascending.</summary>
    public static IReadOnlyList<int> ChangedLines(string? before, string after)
    {
        var b = Lines(after);
        if (before is null)
        {
            // A new file: every line is new (but an empty file has nothing to show).
            return after.Length == 0 ? Array.Empty<int>() : Enumerable.Range(0, b.Length).ToArray();
        }

        var a = Lines(before);
        int head = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head])
        {
            head++;
        }

        int tail = 0;
        while (tail < a.Length - head && tail < b.Length - head && a[a.Length - 1 - tail] == b[b.Length - 1 - tail])
        {
            tail++;
        }

        int m = a.Length - head - tail;
        int n = b.Length - head - tail;
        var changed = new List<int>();
        if (n == 0)
        {
            return changed;
        }

        if (m == 0 || (long)m * n > MaxCells)
        {
            for (int j = 0; j < n; j++)
            {
                changed.Add(head + j);
            }

            return changed;
        }

        // lcs[i, j]: the longest common subsequence of a[head+i..] and b[head+j..] (middle parts).
        var lcs = new int[m + 1, n + 1];
        for (int i = m - 1; i >= 0; i--)
        {
            for (int j = n - 1; j >= 0; j--)
            {
                lcs[i, j] = a[head + i] == b[head + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        int x = 0;
        int y = 0;
        while (y < n)
        {
            if (x < m && a[head + x] == b[head + y])
            {
                x++;
                y++;
            }
            else if (x < m && lcs[x + 1, y] >= lcs[x, y + 1])
            {
                x++;
            }
            else
            {
                changed.Add(head + y);
                y++;
            }
        }

        return changed;
    }

    /// <summary>The text's lines without line breaks (a final line break ends the last line; it does not start another).</summary>
    internal static string[] Lines(string text)
    {
        if (text.Length == 0)
        {
            return Array.Empty<string>();
        }

        var lines = text.Split('\n');
        int count = text.EndsWith("\n", StringComparison.Ordinal) ? lines.Length - 1 : lines.Length;
        var result = new string[count];
        for (int i = 0; i < count; i++)
        {
            string l = lines[i];
            result[i] = l.Length > 0 && l[l.Length - 1] == '\r' ? l.Substring(0, l.Length - 1) : l;
        }

        return result;
    }
}
