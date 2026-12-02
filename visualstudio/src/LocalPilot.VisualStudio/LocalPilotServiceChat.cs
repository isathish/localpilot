using System.Text;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Protocol;
using LocalPilot.VisualStudio.ToolWindows;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.Extensibility.Shell.FileDialog;

namespace LocalPilot.VisualStudio;

/// <summary>
/// The chat actions behind the parity features with VS Code's chat: steering and the message queue, worker lanes,
/// checkpoints, images, the <c>@</c> menu, the plan card's Build, retry with another model, Re-run, and the Chats
/// list's search, favourites and export.
/// </summary>
internal sealed partial class LocalPilotService
{
    /// <summary>What Build on a prepared plan sends (VS Code's Build button).</summary>
    public const string BuildPlanPrompt = "Implement the plan: run the checklist with run_todos_parallel, then verify the combined result and summarise.";

    /// <summary>A message typed while LocalPilot works: into the running turn, or after it (<paramref name="afterTurn"/>).</summary>
    public async Task SteerOrQueueAsync(string text, IReadOnlyList<JsonNode> context, string display, bool afterTurn, CancellationToken cancellationToken)
    {
        if (!await this.host.SteerOrQueueAsync(text, context, display, afterTurn, cancellationToken))
        {
            // The turn ended meanwhile: an ordinary send.
            await this.SendAsync(text, context, display, cancellationToken);
        }
    }

    /// <summary>Withdraws a queued message; <paramref name="edit"/> puts it back in the box.</summary>
    public async Task RemoveQueuedAsync(string id, bool edit, CancellationToken cancellationToken)
    {
        var m = await this.host.RemoveQueuedAsync(id, cancellationToken);
        if (m is null)
        {
            this.host.Chat.AddNotice("That message was already read by LocalPilot.");
            return;
        }

        if (edit)
        {
            this.ViewModel.RestoreDraft(m.Text);
        }
    }

    public async Task StopWorkerAsync(string childId, CancellationToken cancellationToken)
    {
        if (!await this.host.StopWorkerAsync(childId, cancellationToken))
        {
            this.host.Chat.AddNotice("That worker already finished.");
        }
    }

    public Task<IReadOnlyList<ChatTurn>> TurnsAsync(CancellationToken cancellationToken) =>
        this.IsReady && this.host.Supports(AcpMethods.SessionTurns) ? this.host.TurnsAsync(cancellationToken) : Task.FromResult<IReadOnlyList<ChatTurn>>(Array.Empty<ChatTurn>());

    /// <summary>
    /// Restore checkpoint (after a confirmation): <c>both</c> puts the files back and rewinds the conversation to before
    /// the turn, <c>workspace</c> only the files, <c>task</c> only the conversation. A rewound turn's prompt goes back in
    /// the box, as in VS Code.
    /// </summary>
    public async Task RestoreCheckpointAsync(int index, string type, string prompt, CancellationToken cancellationToken)
    {
        string what = type switch
        {
            "workspace" => "Put the files back the way they were before this message? The conversation stays.",
            "task" => "Rewind the conversation to before this message? Files stay as they are.",
            _ => "Put the files back and rewind the conversation to before this message?",
        };
        if (!await this.ConfirmAsync($"{what}\n\n\"{Composer.TitleFrom(prompt, 80)}\"", cancellationToken))
        {
            return;
        }

        var r = await this.host.RewindAsync(index, type, cancellationToken);
        if (r.Ok && type != "workspace")
        {
            this.ViewModel.RestoreDraft(r.Prompt);
        }

        this.host.Chat.AddNotice(r.Message, isError: !r.Ok);
        this.ViewModel.CheckpointRestored(r.Message);
        this.ViewModel.RefreshThreads();
    }

    public async Task PinThreadAsync(string sessionId, bool pinned, CancellationToken cancellationToken)
    {
        await this.host.PinChatAsync(sessionId, pinned, cancellationToken);
        this.ViewModel.RefreshThreads();
    }

    /// <summary>Export: the chat as Markdown, saved where the user picks and opened in the editor.</summary>
    public async Task ExportThreadAsync(string sessionId, string title, CancellationToken cancellationToken)
    {
        var (name, markdown) = await this.host.ExportChatAsync(sessionId, cancellationToken);
        string file = new string((name.Length > 0 ? name : title).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray()).Trim();
        string? target = await this.extensibility.Shell().ShowSaveAsFileDialogAsync(
            new FileDialogOptions
            {
                Title = "Export the chat",
                InitialDirectory = this.host.WorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                InitialFileName = $"{(file.Length > 0 ? file[..Math.Min(60, file.Length)] : "chat")}.md",
                Filters = new DialogFilters(new DialogFilter("Markdown", new[] { "*.md" })),
            },
            cancellationToken);
        if (string.IsNullOrEmpty(target))
        {
            return;
        }

        await File.WriteAllTextAsync(target, markdown, new UTF8Encoding(false), cancellationToken);
        await this.OpenFileAsync(target, cancellationToken);
    }

    /// <summary>The Chats list for a search: titles, plus the agent's search of the messages when it has one.</summary>
    private async Task<IReadOnlyList<ChatThread>> FilterThreadsAsync(IReadOnlyList<ChatThread> all, string filter, CancellationToken cancellationToken)
    {
        if (filter.Length < 2 || !this.host.Supports(AcpMethods.SessionSearch))
        {
            return ChatSearch.ByTitle(all, filter);
        }

        try
        {
            return ChatSearch.Merge(all, filter, await this.host.SearchChatsAsync(filter, cancellationToken));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.LogAsync($"Searching chats failed: {e.Message}");
            return ChatSearch.ByTitle(all, filter);
        }
    }

    public async Task<IReadOnlyList<MentionItem>> MentionsAsync(string query, CancellationToken cancellationToken) =>
        this.IsReady ? await this.host.MentionsAsync(query, cancellationToken) : Array.Empty<MentionItem>();

    /// <summary>"Add images": PNG, JPEG, GIF or WebP files, sent with the next message.</summary>
    public async Task PickImagesAsync(CancellationToken cancellationToken)
    {
        var picked = await this.extensibility.Shell().ShowOpenMultipleFilesDialogAsync(
            new FileDialogOptions
            {
                Title = "Add images to the LocalPilot chat",
                InitialDirectory = this.host.WorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Filters = new DialogFilters(new DialogFilter("Images", ImageAttachments.Patterns)),
            },
            cancellationToken);
        foreach (string path in picked ?? Array.Empty<string>())
        {
            string name = Path.GetFileName(path);
            string? mime = ImageAttachments.MimeFor(path);
            long size = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (ImageAttachments.Problem(name, mime, size) is { } problem)
            {
                this.host.Chat.AddNotice(problem, isError: true);
                continue;
            }

            byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            this.ViewModel.AddImage(name, mime!, Convert.ToBase64String(bytes));
        }
    }

    /// <summary>"Paste image" (Ctrl+Shift+V in the box): the image on the clipboard (a screenshot), as PNG.</summary>
    public Task PasteImageAsync(CancellationToken cancellationToken)
    {
        byte[]? png = ClipboardImage.TryReadPng();
        if (png is null)
        {
            this.host.Chat.AddNotice("There is no image on the clipboard. Copy a screenshot or an image first (Win+Shift+S takes one).");
            return Task.CompletedTask;
        }

        if (ImageAttachments.Problem("The clipboard image", "image/png", png.Length) is { } problem)
        {
            this.host.Chat.AddNotice(problem, isError: true);
            return Task.CompletedTask;
        }

        this.ViewModel.AddImage($"Pasted image {DateTime.Now:HH:mm:ss}", "image/png", Convert.ToBase64String(png));
        return Task.CompletedTask;
    }

    /// <summary>Build on a prepared plan: Agent mode, then the plan runs as its checklist.</summary>
    public async Task BuildPlanAsync(int itemId, CancellationToken cancellationToken)
    {
        if (this.host.Chat.IsBusy)
        {
            this.host.Chat.AddNotice("LocalPilot is still working. Build the plan when it finishes, or press Stop.");
            return;
        }

        this.host.Chat.MarkBuilt(itemId);
        await this.host.SetModeAsync("agent", cancellationToken);
        this.ViewModel.Resync();
        await this.SendAsync(BuildPlanPrompt, Array.Empty<JsonNode>(), "Build the plan", cancellationToken);
    }

    /// <summary>"Retry with": switches the chat to another model, then sends the last message again.</summary>
    public async Task RetryWithModelAsync(string modelId, CancellationToken cancellationToken)
    {
        await this.SetModelAsync(modelId);
        if (this.host.Chat.CurrentModelId != modelId)
        {
            return;
        }

        await this.ViewModel.RetryLastAsync(cancellationToken);
    }

    /// <summary>Re-run on a command card: asks the agent to run it again (your approval settings apply).</summary>
    public Task RerunCommandAsync(string command, CancellationToken cancellationToken)
    {
        string text = $"Run this command again and report the result:\n\n```\n{command}\n```";
        string display = $"Re-run: {command}";
        return this.host.Chat.IsBusy
            ? this.SteerOrQueueAsync(text, Array.Empty<JsonNode>(), display, afterTurn: false, cancellationToken)
            : this.SendAsync(text, Array.Empty<JsonNode>(), display, cancellationToken);
    }
}
