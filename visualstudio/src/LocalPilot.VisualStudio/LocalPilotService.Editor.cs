using System.Text.Json.Nodes;
using LocalPilot.Acp.Editor;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Protocol;
using LocalPilot.VisualStudio.Editor;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.RpcContracts.ProgressReporting;

namespace LocalPilot.VisualStudio;

/// <summary>
/// The editor features (src/cli/acpEditor.ts does the model work): Complete Here, Edit with LocalPilot, the code actions
/// of the context menu and the CodeLens, Generate Commit Message, and what the change highlights and the review bar need.
/// </summary>
internal sealed partial class LocalPilotService
{
    /// <summary>The files the agent changed that are still to review (Keep / Undo / Diff), with change events.</summary>
    public TrackingFileSystem Changes => this.host.Files;

    public Task<bool> HighlightChangesAsync(CancellationToken cancellationToken) => this.ReadSettingAsync(LocalPilotSettings.HighlightChanges, true, cancellationToken);

    public Task<bool> ShowReviewBarAsync(CancellationToken cancellationToken) => this.ReadSettingAsync(LocalPilotSettings.ShowReviewBar, true, cancellationToken);

    public Task<bool> ShowCodeLensAsync(CancellationToken cancellationToken) => this.ReadSettingAsync(LocalPilotSettings.ShowCodeLens, true, cancellationToken);

    /// <summary>
    /// Complete Here: the completion model fills in the middle at the caret (the same request as VS Code's ghost text),
    /// and the text is inserted there as one undo step. Visual Studio has no inline-suggestion API for extensions, so
    /// this is a command instead of ghost text.
    /// </summary>
    public async Task CompleteHereAsync(ITextViewSnapshot view, CancellationToken cancellationToken)
    {
        var doc = view.Document;
        int caret = view.Selection.InsertionPosition;
        string? path = PathOf(view);
        var at = CompletionContext.At(doc.Text.CopyToString(), caret);
        CompletionResult? result = null;
        if (!await this.TryEditorRequestAsync(
            "Complete Here",
            "LocalPilot is completing",
            async ct => result = await this.host.CompleteAsync(at, path, Languages.FromPath(path), ct),
            cancellationToken))
        {
            return;
        }

        if (result is null || result.Text.Length == 0)
        {
            await this.NotifyAsync("LocalPilot has nothing to add at the cursor.");
            return;
        }

        string text = result.Text;
        if (doc.Text.CopyToString().Contains("\r\n", StringComparison.Ordinal))
        {
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        // The edit is made on the snapshot the request was cut from: if the user typed meanwhile, Visual Studio refuses it.
        try
        {
            var response = await this.extensibility.Editor().EditAsync(batch => doc.AsEditable(batch).Insert(caret, text), cancellationToken);
            if (!response.Succeeded)
            {
                await this.NotifyAsync("The text changed while LocalPilot was completing, so nothing was inserted. Run Complete Here again.");
                return;
            }
        }
        catch (InvalidOperationException)
        {
            await this.NotifyAsync("The text changed while LocalPilot was completing, so nothing was inserted. Run Complete Here again.");
            return;
        }

        await this.LogAsync($"Complete Here: {text.Length} characters from {result.Model ?? "the completion model"}.");
    }

    /// <summary>
    /// Edit with LocalPilot (VS Code's Ctrl+Alt+K): the user says what to change, the model rewrites the selected lines
    /// (or 15 lines around the caret, or a CodeLens element), the change opens in the diff viewer, and on OK it is written
    /// through the editor (one undo step) and listed in Changes to review, where Undo puts the file back.
    /// </summary>
    public async Task EditCodeAsync(ITextDocumentSnapshot doc, string? path, int start, int end, CancellationToken cancellationToken)
    {
        if (path is null || !File.Exists(path))
        {
            await this.TellAsync("Edit with LocalPilot works on a file on disk. Save the document first.", cancellationToken);
            return;
        }

        string original = doc.Text.CopyToString();
        var region = EditRegion.For(original, start, end);
        string name = Path.GetFileName(path);
        string lines = region.FirstLine == region.LastLine ? $"line {region.FirstLine}" : $"lines {region.FirstLine}-{region.LastLine}";
        string? instruction = await this.extensibility.Shell().ShowPromptAsync(
            $"Edit {lines} of {name}. Describe the change, for example: add error handling, convert to async/await, write a docstring.",
            new InputPromptOptions { Title = "Edit with LocalPilot" },
            cancellationToken);
        if (string.IsNullOrWhiteSpace(instruction))
        {
            return;
        }

        string? code = null;
        if (!await this.TryEditorRequestAsync(
            "Edit with LocalPilot",
            "LocalPilot is editing",
            async ct => code = await this.host.EditAsync(region, instruction.Trim(), path, Languages.FromPath(path), ct),
            cancellationToken) || code is null)
        {
            return;
        }

        string current = await this.host.Files.ReadTextFileAsync(path, cancellationToken);
        string? updated = region.Apply(original, current, code);
        if (updated is null)
        {
            await this.TellAsync($"{lines} of {name} changed while LocalPilot was editing, so nothing was applied.", cancellationToken);
            return;
        }

        if (updated == current)
        {
            await this.TellAsync($"LocalPilot left {lines} of {name} as they are.", cancellationToken);
            return;
        }

        if (await this.ReadSettingAsync(LocalPilotSettings.PreviewEdits, true, cancellationToken))
        {
            try
            {
                DiffLauncher.OpenProposed(path, current, updated);
            }
            catch (Exception e)
            {
                await this.LogAsync($"Edit preview failed: {e.Message}");
            }
        }

        if (!await this.extensibility.Shell().ShowPromptAsync(
            $"Apply LocalPilot's edit to {lines} of {name}? ({instruction.Trim()}) It is listed in Changes to review, where Undo puts the file back.",
            PromptOptions.OKCancel with { Title = "Edit with LocalPilot" },
            cancellationToken))
        {
            return;
        }

        try
        {
            await this.host.Files.WriteTextFileAsync(path, updated, cancellationToken);
            this.host.Chat.AddNotice($"Edited {lines} of {name} ({instruction.Trim()}): review it in Changes to review.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.TellAsync($"Could not write {name}: {e.Message}", CancellationToken.None);
        }
    }

    /// <summary>
    /// Explain / Fix / Refactor / Tests / Docs on code (the editor's LocalPilot menu and the CodeLens): VS Code's prompt
    /// with the code embedded, sent in the current chat. The actions that change files need Agent mode, so a chat in Ask
    /// or Plan mode switches to Agent first (and says so).
    /// </summary>
    public async Task RunEditorActionAsync(EditorAction action, string path, string? code, int firstLine, int lastLine, CancellationToken cancellationToken)
    {
        string name = Path.GetFileName(path);
        string language = Languages.FromPath(path);
        if (EditorActions.Changes(action))
        {
            await this.StartAgentAsync(cancellationToken);
            if (this.host.Chat.CurrentModeId is "ask" or "plan")
            {
                await this.SetModeAsync("agent");
                this.host.Chat.AddNotice($"Switched to Agent mode: {EditorActions.Title(action, name).Split(':')[0]} changes files.");
            }
        }

        JsonNode context = code is null
            ? ContentBlocks.Link(path)
            : ContentBlocks.Resource(path, $"// {name}, lines {firstLine}-{lastLine}\n{code}");
        string prompt = EditorActions.Prompt(action, language);
        if (!EditorActions.Changes(action))
        {
            prompt += " Do not change anything.";
        }

        string where = code is null ? name : $"{name}, lines {firstLine}-{lastLine}";
        await this.AskAsync($"{prompt}\n\n(The code: {where}.)", new[] { context }, EditorActions.Title(action, where), cancellationToken);
    }

    /// <summary>
    /// Generate Commit Message: one model call over the solution's repository's staged changes (else all of them), with
    /// the project's commit conventions, like VS Code's Source Control button. Visual Studio's Git Changes window has no
    /// API for extensions, so the message goes on the clipboard (paste it into the commit box) and is shown.
    /// </summary>
    public async Task GenerateCommitMessageAsync(CancellationToken cancellationToken)
    {
        string folder = this.host.WorkingDirectory ?? (await this.ChooseFolderAsync(cancellationToken)).Path;
        CommitMessageResult? result = null;
        if (!await this.TryEditorRequestAsync(
            "Generate Commit Message",
            "LocalPilot is writing a commit message",
            async ct => result = await this.host.CommitMessageAsync(folder, null, ct),
            cancellationToken) || result is null)
        {
            return;
        }

        if (result.Empty)
        {
            await this.extensibility.Shell().ShowPromptAsync($"There are no changes to describe in {folder}.", PromptOptions.OK with { Title = "LocalPilot" }, cancellationToken);
            return;
        }

        string where = result.Staged ? "the staged changes" : "all changes (nothing is staged)";
        try
        {
            await Editor.Clipboard.SetTextAsync(result.Message);
            await this.extensibility.Shell().ShowPromptAsync(
                $"Commit message for {where}, copied to the clipboard: paste it into Git Changes (View > Git Changes, Ctrl+0, Ctrl+G).\n\n{result.Message}",
                PromptOptions.OK with { Title = "LocalPilot" },
                cancellationToken);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            await this.extensibility.Shell().ShowPromptAsync($"Commit message for {where} (it could not be copied: {e.Message}):\n\n{result.Message}", PromptOptions.OK with { Title = "LocalPilot" }, cancellationToken);
        }
    }

    /// <summary>The pending change to a file and the lines of <paramref name="text"/> it added or changed (none when there is no change).</summary>
    public (ChangedFile? Change, IReadOnlyList<int> Lines) ChangedLinesOf(string? path, string text)
    {
        var change = path is null ? null : this.host.Files.Find(path);
        return change is null ? (null, Array.Empty<int>()) : (change, LineDiff.ChangedLines(change.Before, text));
    }

    internal static string? PathOf(ITextViewSnapshot view) => view.FilePath ?? (view.Document.Uri is { IsFile: true } u ? u.LocalPath : null);

    /// <summary>
    /// Starts the agent when needed and runs one editor request with a cancellable Task Status Center entry. False when it
    /// failed (the user is told why) or was cancelled.
    /// </summary>
    private async Task<bool> TryEditorRequestAsync(string feature, string title, Func<CancellationToken, Task> request, CancellationToken cancellationToken)
    {
        try
        {
            await this.StartAgentAsync(cancellationToken);
            await this.WithProgressAsync(title, request, cancellationToken, cancellable: true);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception e)
        {
            await this.LogAsync($"{feature} failed: {e}");
            await this.extensibility.Shell().ShowPromptAsync($"{feature} failed: {e.Message}", PromptOptions.OK with { Title = "LocalPilot" }, CancellationToken.None);
            return false;
        }
    }

    private async Task TellAsync(string message, CancellationToken cancellationToken)
    {
        await this.LogAsync(message);
        await this.extensibility.Shell().ShowPromptAsync(message, PromptOptions.OK with { Title = "LocalPilot" }, cancellationToken);
    }

    /// <summary>A short note in the Task Status Center (no dialog to dismiss), also written to the LocalPilot output pane.</summary>
    private async Task NotifyAsync(string message)
    {
        await this.LogAsync(message);
        try
        {
            using var progress = await this.extensibility.Shell().StartProgressReportingAsync("LocalPilot", new ProgressReporterOptions(false), CancellationToken.None);
            progress.Report(new ProgressStatus(100, message));
            await Task.Delay(TimeSpan.FromSeconds(5));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.trace.TraceInformation($"LocalPilot: {message} ({e.Message})");
        }
    }
}
