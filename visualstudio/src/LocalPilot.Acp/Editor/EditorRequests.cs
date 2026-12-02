using System.Text.Json.Nodes;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Editor;

/// <summary>What <c>_localpilot/complete</c> answered: the text to insert at the cursor (empty: nothing to add).</summary>
public sealed record CompletionResult(string Text, string? Model)
{
    public static CompletionResult Parse(JsonNode? result) => new(Json.Str(result?["text"]) ?? string.Empty, Json.Str(result?["model"]));
}

/// <summary>What <c>_localpilot/commitMessage</c> answered.</summary>
public sealed record CommitMessageResult(string Message, bool Staged, bool Empty)
{
    public static CommitMessageResult Parse(JsonNode? result)
    {
        string message = Json.Str(result?["message"]) ?? string.Empty;
        return new(message, Json.Bool(result?["staged"]) ?? false, (Json.Bool(result?["empty"]) ?? false) || message.Trim().Length == 0);
    }
}

/// <summary>
/// The editor features the CLI serves over ACP (src/cli/acpEditor.ts): a completion at the cursor, an in-place edit and a
/// commit message. Each needs an agent that advertises the method (<see cref="AgentHost.Supports"/>); an older CLI gets
/// a <see cref="NotSupportedException"/> that says to update.
/// </summary>
public static class EditorRequests
{
    /// <summary><c>_localpilot/complete</c>: fills in the middle (the CLI cuts the windows to 120 lines before, 40 after).</summary>
    public static async Task<CompletionResult> CompleteAsync(this AgentHost host, CompletionContext at, string? path, string? language, CancellationToken cancellationToken = default)
    {
        Require(host, AcpMethods.Complete, "Complete Here");
        var p = new JsonObject { ["prefix"] = at.Prefix, ["suffix"] = at.Suffix };
        Optional(p, "path", path);
        Optional(p, "language", language);
        return CompletionResult.Parse(await host.CallExtensionAsync(AcpMethods.Complete, p, cancellationToken).ConfigureAwait(false));
    }

    /// <summary><c>_localpilot/edit</c>: the replacement for <see cref="EditRegion.Target"/> (whole lines), as told.</summary>
    public static async Task<string> EditAsync(this AgentHost host, EditRegion region, string instruction, string? path, string? language, CancellationToken cancellationToken = default)
    {
        Require(host, AcpMethods.Edit, "Edit with LocalPilot");
        var p = new JsonObject
        {
            ["target"] = region.Target,
            ["before"] = region.Before,
            ["after"] = region.After,
            ["instruction"] = instruction,
            ["editor"] = "Visual Studio",
        };
        Optional(p, "path", path);
        Optional(p, "language", language);
        var result = await host.CallExtensionAsync(AcpMethods.Edit, p, cancellationToken).ConfigureAwait(false);
        return Json.Str(result?["code"]) ?? throw new InvalidOperationException("LocalPilot returned no code.");
    }

    /// <summary><c>_localpilot/commitMessage</c>: a message for the repository at <paramref name="folder"/> (staged changes, else all).</summary>
    public static async Task<CommitMessageResult> CommitMessageAsync(this AgentHost host, string folder, string? notes, CancellationToken cancellationToken = default)
    {
        Require(host, AcpMethods.CommitMessage, "Generate Commit Message");
        var p = new JsonObject { ["cwd"] = folder };
        Optional(p, "notes", notes);
        return CommitMessageResult.Parse(await host.CallExtensionAsync(AcpMethods.CommitMessage, p, cancellationToken).ConfigureAwait(false));
    }

    private static void Require(AgentHost host, string method, string feature)
    {
        if (!host.Supports(method))
        {
            throw new NotSupportedException($"This LocalPilot version has no {feature}. Update LocalPilot (or the bundled CLI) and restart it.");
        }
    }

    private static void Optional(JsonObject p, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            p[name] = value;
        }
    }
}

/// <summary>The text around the cursor that a completion request sends.</summary>
public sealed record CompletionContext(string Prefix, string Suffix)
{
    /// <summary>VS Code's ghost-text window: 120 lines before the cursor (from a line start) and 40 lines after it.</summary>
    public static CompletionContext At(string text, int caret)
    {
        caret = Math.Max(0, Math.Min(caret, text.Length));

        // The start of the line 120 lines above the cursor's line (or of the text).
        int start = 0;
        for (int count = 0, pos = caret; ; count++)
        {
            int nl = pos > 0 ? text.LastIndexOf('\n', pos - 1) : -1;
            if (nl < 0)
            {
                break;
            }

            if (count == 120)
            {
                start = nl + 1;
                break;
            }

            pos = nl;
        }

        // The end of the line 40 lines below the cursor's line (before its line break), or of the text.
        int end = text.Length;
        for (int count = 0, pos = caret; ; count++)
        {
            int nl = pos < text.Length ? text.IndexOf('\n', pos) : -1;
            if (nl < 0)
            {
                break;
            }

            if (count == 40)
            {
                end = nl > caret && text[nl - 1] == '\r' ? nl - 1 : nl;
                break;
            }

            pos = nl + 1;
        }

        return new(text.Substring(start, caret - start), text.Substring(caret, end - caret));
    }
}

/// <summary>
/// The code an in-place edit rewrites, by VS Code's rules (src/ui/inlineEdit.ts): the selection's whole lines (a
/// selection that ends at the start of a line leaves that line out), or 15 lines on each side of the cursor when nothing
/// is selected; and up to 40 lines before and after it for context. Offsets are into the text it was cut from.
/// </summary>
public sealed record EditRegion(int Start, int End, int FirstLine, int LastLine, string Target, string Before, string After)
{
    public static EditRegion For(string text, int selectionStart, int selectionEnd)
    {
        var lines = LineStarts(text);
        int a = Math.Max(0, Math.Min(selectionStart, selectionEnd));
        int b = Math.Min(text.Length, Math.Max(selectionStart, selectionEnd));
        int first = LineOf(lines, a);
        int last = LineOf(lines, b);
        if (b > a)
        {
            if (last > first && lines[last] == b)
            {
                last--;
            }
        }
        else
        {
            first = Math.Max(0, first - 15);
            last = Math.Min(lines.Count - 1, last + 15);
        }

        int start = lines[first];
        int end = LineEnd(text, lines, last);
        int beforeStart = lines[Math.Max(0, first - 40)];
        int afterEnd = LineEnd(text, lines, Math.Min(lines.Count - 1, last + 40));
        return new(start, end, first + 1, last + 1, text.Substring(start, end - start), text.Substring(beforeStart, start - beforeStart), text.Substring(end, afterEnd - end));
    }

    /// <summary>
    /// The document's text with <see cref="Target"/> replaced by <paramref name="code"/>. <paramref name="current"/> is
    /// the text now: when the user changed it since the region was cut, the target is found again (once, by its text);
    /// null when it is gone or ambiguous, so nothing is applied.
    /// </summary>
    public string? Apply(string original, string current, string code)
    {
        int at;
        if (current == original)
        {
            at = this.Start;
        }
        else
        {
            at = current.IndexOf(this.Target, StringComparison.Ordinal);
            if (at < 0 || this.Target.Length == 0 || current.IndexOf(this.Target, at + 1, StringComparison.Ordinal) >= 0)
            {
                return null;
            }
        }

        string body = code;
        // The document's line ends are \r\n (a Windows file): the model's \n become \r\n too.
        if (current.Contains("\r\n") && !code.Contains("\r\n"))
        {
            body = code.Replace("\n", "\r\n");
        }

        return current.Substring(0, at) + body + current.Substring(at + this.Target.Length);
    }

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return starts;
    }

    private static int LineOf(List<int> starts, int offset)
    {
        int i = starts.BinarySearch(offset);
        return i >= 0 ? i : ~i - 1;
    }

    /// <summary>The end of a line, before its line break (\n or \r\n).</summary>
    private static int LineEnd(string text, List<int> starts, int line)
    {
        if (line + 1 >= starts.Count)
        {
            return text.Length;
        }

        int end = starts[line + 1] - 1;
        return end > starts[line] && text[end - 1] == '\r' ? end - 1 : end;
    }
}
