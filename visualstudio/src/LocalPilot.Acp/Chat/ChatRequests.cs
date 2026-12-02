using System.Text.Json.Nodes;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Text;

namespace LocalPilot.Acp.Chat;

/// <summary>A context chip of the composer: a file (a link the agent reads) or a text (a selection, a query window).</summary>
public sealed record ChatAttachment(string Label, string Path, string? Text);

/// <summary>What one send carries: the prompt, its context blocks, and the shorter text the conversation shows.</summary>
public sealed record ChatRequest(string Text, IReadOnlyList<JsonNode> Context, string Display, bool IsCommand);

/// <summary>
/// Turns the composer's state into a <see cref="ChatRequest"/> the way the Visual Studio chat does (pure, unit-tested):
/// a picked slash command goes first; a command is sent as typed (the chips stay for the next message); chips become
/// content blocks; <c>#file:path</c> references become links; the current file (or query window) goes along unless it
/// is already a chip; the display lists every chip by name.
/// </summary>
public static class ChatRequests
{
    /// <summary>What a send without text (chips only) asks.</summary>
    public const string DefaultPrompt = "Explain this.";

    /// <param name="typed">The composer's text.</param>
    /// <param name="pendingCommand">A picked slash command (<c>/compact</c>) or empty.</param>
    /// <param name="attachments">The composer's chips.</param>
    /// <param name="current">The current file or query window to send along (null when none or switched off).</param>
    /// <param name="workingDirectory">Where <c>#file:</c> paths are resolved.</param>
    /// <param name="fileExists">The file system check (a test fake, or <see cref="File.Exists"/>).</param>
    /// <returns>The request, or null when there is nothing to send.</returns>
    public static ChatRequest? Build(
        string? typed,
        string? pendingCommand,
        IReadOnlyList<ChatAttachment> attachments,
        ChatAttachment? current,
        string? workingDirectory,
        Func<string, bool> fileExists)
    {
        string text = (typed ?? string.Empty).Trim();
        string command = (pendingCommand ?? string.Empty).Trim();
        if (command.Length > 0)
        {
            text = $"{command} {text}".Trim();
        }

        bool isCommand = text.StartsWith('/');
        var chips = isCommand ? new List<ChatAttachment>() : attachments.ToList();
        if (text.Length == 0 && chips.Count == 0)
        {
            return null;
        }

        var blocks = new List<JsonNode>();
        var labels = new List<string>();
        foreach (var a in chips)
        {
            blocks.Add(a.Text is null ? ContentBlocks.Link(a.Path) : ContentBlocks.Resource(a.Path, a.Text));
            labels.Add(a.Label);
        }

        if (!isCommand)
        {
            foreach (var f in PromptReferences.Files(text, workingDirectory, fileExists))
            {
                if (!chips.Any(a => a.Text is null && SamePath(a.Path, f)))
                {
                    blocks.Add(ContentBlocks.Link(f));
                    labels.Add(Path.GetFileName(f));
                }
            }

            if (current is not null && !chips.Any(a => SamePath(a.Path, current.Path))
                && (current.Text is not null || fileExists(current.Path)))
            {
                blocks.Add(current.Text is null ? ContentBlocks.Link(current.Path) : ContentBlocks.Resource(current.Path, current.Text));
                labels.Add(current.Label);
            }
        }

        string display = labels.Count == 0 ? text : $"{text}\n{string.Join("  ", labels.Select(l => $"📎 {l}"))}".Trim();
        return new ChatRequest(text.Length > 0 ? text : DefaultPrompt, blocks, display, isCommand);
    }

    /// <summary>The prompt that asks the agent to merge a code block it could not place (Apply on a fragment).</summary>
    public static string MergePrompt(string name, string path, string? language, string code)
    {
        const string Fence = "```";
        return $"Merge this code block into {name} ({path}). Change only what the block changes and keep the rest of the file as it is.\n\n{Fence}{language}\n{code.TrimEnd('\n')}\n{Fence}";
    }

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
