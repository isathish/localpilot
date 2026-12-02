using System.Diagnostics;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Workspace;
using LocalPilot.VisualStudio.Editor;
using LocalPilot.VisualStudio.Native;
using LocalPilot.VisualStudio.ToolWindows;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Documents;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.Extensibility.Shell.FileDialog;
using Microsoft.VisualStudio.ProjectSystem.Query;
using Microsoft.VisualStudio.RpcContracts.ProgressReporting;
using Microsoft.VisualStudio.Threading;

namespace LocalPilot.VisualStudio;

/// <summary>
/// The extension's one agent: starts the bundled CLI (<c>node &lt;extension&gt;/cli/dist/cli.js --acp</c>) in the
/// solution's folder (or <c>%USERPROFILE%\LocalPilot</c> with no solution) on first use, owns the chat view model, and
/// carries out what the tool window and the commands ask for (send, stop, new chat, saved chats, restart, approvals,
/// review, code-block actions, settings).
/// </summary>
internal sealed partial class LocalPilotService : System.IAsyncDisposable
{
    public const string DocsUrl = "https://isathish.github.io/localpilot/docs/visual-studio/";
    public const string SettingsDocsUrl = "https://isathish.github.io/localpilot/docs/terminal-and-cli/#settings";
    public const string OllamaDownloadUrl = "https://ollama.com/download";

    private readonly VisualStudioExtensibility extensibility;
    private readonly TraceSource trace;
    private readonly AgentHost host;
    private readonly NonConcurrentSynchronizationContext ui = new(sticky: false);
    private readonly Lazy<ChatViewModel> viewModel;
    private readonly CancellationTokenSource disposed = new();
    private OutputChannel? log;
    private bool modeApplied;
    private WorkspaceChoice? folder;
    private string? offeredFolder;
    private readonly SemaphoreSlim folderGate = new(1, 1);
    private readonly SemaphoreSlim logGate = new(1, 1);
    private readonly DateTime loadedAt = DateTime.UtcNow;
    private SettingsViewModel? settingsViewModel;
    private int watching;
    private int updateChecked;

    public LocalPilotService(VisualStudioExtensibility extensibility, TraceSource trace)
    {
        this.extensibility = extensibility;
        this.trace = trace;
        var files = new VsFileSystem(extensibility, ct => this.ReadSettingAsync(LocalPilotSettings.OpenEditedFiles, true, ct));
        this.host = new AgentHost(this.LaunchAsync, files, typeof(LocalPilotService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
        this.host.Log += line => _ = this.LogAsync(line);
        this.Activity = new AgentActivityMonitor(this.host, this.LogAsync);
        this.host.StatusChanged += () =>
        {
            this.trace.TraceInformation($"LocalPilot: {this.host.Status} {this.host.StatusDetail}");
            if (this.host.Status == AgentStatus.Ready)
            {
                this.modeApplied = false;
            }
        };
        // An approval card waits for the user: bring the chat forward (without taking focus) so a hidden or
        // collapsed window does not leave the agent waiting unseen.
        this.host.Chat.ItemAdded += item =>
        {
            if (item is PermissionItem)
            {
                // Raised under the chat's lock: queue the work, do not start it here.
                _ = Task.Run(this.RevealForApprovalAsync);
            }
        };
        string threads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalPilot", "visualstudio-chats.json");
        this.Threads = new ChatThreads(threads);
        this.Threads.Changed += () => this.ViewModel.RefreshThreads();
        this.Editors.CurrentFileChanged += path => this.ViewModel.SetCurrentFile(path);
        this.viewModel = new Lazy<ChatViewModel>(() =>
        {
            var vm = new ChatViewModel(this, this.ui);
            vm.Attach(this.host);
            vm.SetCurrentFile(this.Editors.CurrentFile);
            return vm;
        });

        // Chat position and appearance (LocalPilotService.Layout.cs).
        this.InitializeLayout();
    }

    public ChatViewModel ViewModel => this.viewModel.Value;

    /// <summary>What the agent is doing, for the native surfaces (toolbar status, Task Status Center, Output).</summary>
    public AgentActivityMonitor Activity { get; }

    /// <summary>The LocalPilot Settings page's data context.</summary>
    public SettingsViewModel Settings => this.settingsViewModel ??= new SettingsViewModel(this);

    public SynchronizationContext UiContext => this.ui;

    /// <summary>The editor the user last worked in (current file, Insert at cursor).</summary>
    public EditorState Editors { get; } = new();

    /// <summary>The chats started from Visual Studio (ACP has no session list).</summary>
    public ChatThreads Threads { get; }

    public string? WorkingDirectory => this.host.WorkingDirectory;

    public bool IsReady => this.host.Status == AgentStatus.Ready;

    /// <summary>The slash commands the agent advertised for the current chat.</summary>
    public IReadOnlyList<SlashCommand> SlashCommands => this.host.Chat.Commands;

    public string? CurrentSessionId => this.host.Chat.SessionId;

    /// <summary>
    /// Set when the user (a command, the shortcut, a context menu) asked for the chat, so the startup opt-out never hides
    /// a window the user just opened.
    /// </summary>
    public bool ShowRequested { get; private set; }

    /// <summary>
    /// Whether a first show is the one Visual Studio does at startup (the visibility constraint or the saved layout),
    /// which "Show the chat when Visual Studio starts" may undo. A first show long after the extension loaded is the
    /// user clicking the LocalPilot tab, which must never be hidden again.
    /// </summary>
    public bool IsStartupShow => DateTime.UtcNow - this.loadedAt < TimeSpan.FromSeconds(60);

    /// <summary>Shows (and focuses) the chat because the user asked for it.</summary>
    public Task ShowChatAsync(bool activate, CancellationToken cancellationToken)
    {
        this.ShowRequested = true;
        return this.ShowChatWindowAsync(activate, cancellationToken);
    }

    private async Task RevealForApprovalAsync()
    {
        try
        {
            await this.ShowChatAsync(activate: false, this.disposed.Token);
        }
        catch (Exception e)
        {
            await this.LogAsync($"Could not show the chat for an approval: {e.Message}");
        }
    }

    /// <summary>Whether the chat may stay open at startup ("Show the chat when Visual Studio starts").</summary>
    public Task<bool> ShowOnStartupAsync(CancellationToken cancellationToken) => this.ReadSettingAsync(LocalPilotSettings.ShowOnStartup, true, cancellationToken);

    /// <summary>Opens the LocalPilot Settings page, optionally on one section ("providers", "models"…).</summary>
    public async Task OpenSettingsPanelAsync(string? section, CancellationToken cancellationToken)
    {
        await this.extensibility.Shell().ShowToolWindowAsync<SettingsToolWindow>(activate: true, cancellationToken);
        if (section is not null)
        {
            await this.Settings.ShowSectionAsync(section, cancellationToken);
        }
    }

    /// <summary>Starts the agent when it is not running (the Settings page needs it for every section).</summary>
    public async Task StartAgentAsync(CancellationToken cancellationToken)
    {
        await this.WithProgressAsync("Starting LocalPilot", ct => this.host.StartAsync(ct), cancellationToken);
        await this.ApplyDefaultModeAsync(cancellationToken);
    }

    public bool SupportsAgentMethod(string method) => this.host.Supports(method);

    /// <summary>Calls one of the agent's settings and management methods.</summary>
    public Task<JsonNode?> ManageAsync(string method, JsonObject? parameters, CancellationToken cancellationToken) =>
        this.host.CallExtensionAsync(method, parameters, cancellationToken);

    public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken) =>
        this.extensibility.Shell().ShowPromptAsync(question, PromptOptions.OKCancel with { Title = "LocalPilot" }, cancellationToken);

    /// <summary>The tool window is shown: start the agent in the background (the window shows the progress).</summary>
    public void EnsureStarted() => _ = Task.Run(async () =>
    {
        try
        {
            // Only a stopped agent starts here: a failed one waits for Retry / Restart in the setup bar, so switching
            // to the tab does not relaunch it again and again.
            if (this.host.Status is AgentStatus.Stopped)
            {
                await this.WithProgressAsync("Starting LocalPilot", ct => this.host.StartAsync(ct), CancellationToken.None);
            }

            await this.ApplyDefaultModeAsync(CancellationToken.None);
            await this.CheckFolderAsync(CancellationToken.None);
            this.AnnounceUpdate();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.LogAsync($"Start failed: {e}");
        }
    });

    public async Task SendAsync(string text, IReadOnlyList<JsonNode> context, string display, CancellationToken cancellationToken)
    {
        if (this.host.Chat.IsBusy)
        {
            // A message for the running turn (read at its next step) or the next one; an older agent: say so.
            if (!await this.host.SteerOrQueueAsync(text, context, display, afterTurn: false, cancellationToken) || !this.host.Supports(AcpMethods.SessionSteer))
            {
                this.host.Chat.AddNotice("LocalPilot is still working on the previous message. It sends yours when it finishes.");
            }

            return;
        }

        if (!this.IsReady)
        {
            await this.WithProgressAsync("Starting LocalPilot", ct => this.host.StartAsync(ct), cancellationToken);
        }

        await this.CheckFolderAsync(cancellationToken);
        await this.ApplyDefaultModeAsync(cancellationToken);
        if (this.host.Chat.SessionId is { } sid && this.host.WorkingDirectory is { } cwd)
        {
            this.Threads.Touch(sid, cwd, text, DateTimeOffset.Now);
        }

        // The turn shows in the Task Status Center like a build; cancelling it there is Stop.
        await this.WithProgressAsync(
            "LocalPilot is working",
            async ct =>
            {
                using var stop = ct.Register(() => _ = this.host.StopTurnAsync());
                // Then the messages queued while it ran, one turn each.
                await this.host.SendAndDrainAsync(text, context, display, CancellationToken.None);
            },
            cancellationToken,
            cancellable: true,
            trackTurn: true);
    }

    public Task StopAsync() => this.host.StopTurnAsync();

    /// <summary>New chat: a new session (and a new agent if the working folder changed).</summary>
    public async Task NewChatAsync(CancellationToken cancellationToken)
    {
        // One folder decision at a time: the solution watch, a send and this button must not each restart the agent.
        await this.folderGate.WaitAsync(cancellationToken);
        try
        {
            await this.NewChatLockedAsync(cancellationToken);
        }
        finally
        {
            this.folderGate.Release();
        }
    }

    private async Task NewChatLockedAsync(CancellationToken cancellationToken)
    {
        var next = await this.ChooseFolderAsync(cancellationToken);
        if (this.host.Status != AgentStatus.Ready || !WorkspaceFolder.SameFolder(next.Path, this.host.WorkingDirectory))
        {
            await this.WithProgressAsync("Starting LocalPilot", ct => this.host.RestartAsync(ct), cancellationToken);
        }
        else
        {
            await this.host.NewChatAsync(cancellationToken);
        }

        this.modeApplied = false;
        await this.ApplyDefaultModeAsync(cancellationToken);
        this.ViewModel.RefreshThreads();
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        await this.WithProgressAsync("Restarting LocalPilot", ct => this.host.RestartAsync(ct), cancellationToken);
        this.modeApplied = false;
        await this.ApplyDefaultModeAsync(cancellationToken);
    }

    /// <summary>Opens a saved chat (session/load replays it).</summary>
    public async Task OpenThreadAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (sessionId == this.host.Chat.SessionId)
        {
            return;
        }

        try
        {
            await this.host.LoadChatAsync(sessionId, cancellationToken);
            this.Threads.Touch(sessionId, this.host.WorkingDirectory ?? string.Empty, string.Empty, DateTimeOffset.Now);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The agent no longer has it (deleted, other data folder): drop it from the list and say so.
            this.Threads.Remove(sessionId);
            await this.host.NewChatAsync(cancellationToken);
            this.host.Chat.AddNotice($"That chat could not be opened: {e.Message}", isError: true);
        }

        this.modeApplied = true;
        this.ViewModel.RefreshThreads();
    }

    /// <summary>
    /// The Chats list: the agent's saved chats for the folder when it serves <c>_localpilot/session/list</c> (managed:
    /// rename and delete work), else the chats this window started.
    /// </summary>
    public async Task<(IReadOnlyList<ChatThread> Threads, bool Managed)> ListThreadsAsync(string filter, CancellationToken cancellationToken)
    {
        string? cwd = this.host.WorkingDirectory;
        if (this.IsReady && this.host.Supports(AcpMethods.SessionList) && cwd is not null)
        {
            try
            {
                var chats = await this.host.ListChatsAsync(cancellationToken);
                var all = chats.Where(c => c.MessageCount > 0 || c.SessionId == this.CurrentSessionId).Select(c => new ChatThread(c.SessionId, c.Title, cwd, c.UpdatedAt) { Pinned = c.Pinned }).ToList();
                return (await this.FilterThreadsAsync(all, filter, cancellationToken), true);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await this.LogAsync($"Listing chats failed, using the local list: {e.Message}");
            }
        }

        return (ChatSearch.ByTitle(this.Threads.For(cwd), filter), false);
    }

    public async Task RenameThreadAsync(string sessionId, string title, CancellationToken cancellationToken)
    {
        string? name = await this.extensibility.Shell().ShowPromptAsync("Rename this chat:", new InputPromptOptions { DefaultText = title, Title = "LocalPilot" }, cancellationToken);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == title)
        {
            return;
        }

        try
        {
            await this.host.RenameChatAsync(sessionId, name.Trim(), cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.extensibility.Shell().ShowPromptAsync($"Could not rename the chat: {e.Message}", PromptOptions.OK, cancellationToken);
        }

        this.ViewModel.RefreshThreads();
    }

    public async Task DeleteThreadAsync(string sessionId, string title, CancellationToken cancellationToken)
    {
        bool sure = await this.extensibility.Shell().ShowPromptAsync($"Delete the chat \"{title}\"? Its messages are removed for Visual Studio, VS Code and the CLI.", PromptOptions.OKCancel with { Title = "LocalPilot" }, cancellationToken);
        if (!sure)
        {
            return;
        }

        try
        {
            await this.host.DeleteChatAsync(sessionId, cancellationToken);
            this.Threads.Remove(sessionId);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.extensibility.Shell().ShowPromptAsync($"Could not delete the chat: {e.Message}", PromptOptions.OK, cancellationToken);
        }

        this.ViewModel.RefreshThreads();
    }

    /// <summary>
    /// Apply (code block): the agent's planner (the VS Code chat's planCodeApply) decides create / replace / merge;
    /// the proposed text is shown in Visual Studio's diff viewer and written after a confirmation, through the tracking
    /// file system, so the file joins Changes to review with Diff, Keep and Undo. With no file named, the user picks
    /// the active document or a file.
    /// </summary>
    public async Task ApplyCodeAsync(string code, string? path, string? language, CancellationToken cancellationToken)
    {
        string? root = this.host.WorkingDirectory;
        string? full = path is null ? null : Path.IsPathRooted(path) ? path : root is null ? null : Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
        if (full is null)
        {
            full = await this.PickApplyTargetAsync(cancellationToken);
            if (full is null)
            {
                return;
            }
        }

        string name = Path.GetFileName(full);
        string? current = null;
        if (File.Exists(full))
        {
            current = await this.host.Files.ReadTextFileAsync(full, cancellationToken);
        }

        var plan = await this.host.PlanCodeAsync(current, code, cancellationToken);
        if (plan.Kind == "same")
        {
            this.host.Chat.AddNotice($"{name} already matches this code block.");
            return;
        }

        if (plan.Kind == "partial")
        {
            var choice = await this.extensibility.Shell().ShowPromptAsync(
                $"This code block looks like part of {name}, and LocalPilot cannot tell where it goes.",
                new PromptOptions<PartialApply>
                {
                    Choices = { { new ChoiceDescription("Ask LocalPilot to merge it"), PartialApply.AskAgent }, { new ChoiceDescription($"Replace all of {name}"), PartialApply.Replace } },
                    DismissedReturns = PartialApply.Cancel,
                    Title = "LocalPilot",
                },
                cancellationToken);
            if (choice == PartialApply.AskAgent)
            {
                string fence = "```";
                await this.SendAsync($"Merge this code block into {name} ({full}). Change only what the block changes and keep the rest of the file as it is.\n\n{fence}{language}\n{code.TrimEnd('\n')}\n{fence}", Array.Empty<JsonNode>(), $"Merge the code block into {name}", cancellationToken);
                return;
            }

            if (choice != PartialApply.Replace)
            {
                return;
            }

            plan = new CodePlan("replace", code.EndsWith('\n') ? code : code + "\n", 0, 0);
        }

        string text = plan.Text ?? code;
        // The answer's path may be absolute or climb out of the folder (`../../x`): the question then names the whole
        // path, so a file outside the working folder is never written under a familiar-looking name.
        string rootPrefix = root is null ? string.Empty : Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool inside = root is not null && Path.GetFullPath(full).StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
        string target = inside ? name : $"{Path.GetFullPath(full)} (outside {root ?? "the working folder"})";
        string question = plan.Kind switch
        {
            "create" => $"Create {target} from this code block?",
            "merge" => $"Replace lines {plan.From + 1}-{plan.To + 1} of {target} with this code block?",
            _ => $"Replace the contents of {target} with this code block?",
        };
        if (current is not null)
        {
            try
            {
                DiffLauncher.OpenProposed(full, current, text);
            }
            catch (Exception e)
            {
                await this.LogAsync($"Apply preview failed: {e.Message}");
            }
        }

        if (!await this.extensibility.Shell().ShowPromptAsync(question + " It is listed in Changes to review, where Undo puts the file back.", PromptOptions.OKCancel with { Title = "LocalPilot" }, cancellationToken))
        {
            return;
        }

        try
        {
            await this.host.Files.WriteTextFileAsync(full, text, cancellationToken);
            this.host.Chat.AddNotice($"Applied the code block to {name}: review it in Changes to review.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.host.Chat.AddNotice($"Could not write {name}: {e.Message}", isError: true);
        }
    }

    /// <summary>Apply without a named file: the active document, or a file the user picks.</summary>
    private async Task<string?> PickApplyTargetAsync(CancellationToken cancellationToken)
    {
        string? active = this.Editors.CurrentFile;
        var options = new PromptOptions<int> { DismissedReturns = 0, Title = "LocalPilot" };
        if (active is not null)
        {
            options.Choices.Add(new ChoiceDescription($"Apply to {Path.GetFileName(active)} (the active file)"), 1);
        }

        options.Choices.Add(new ChoiceDescription("Choose a file..."), 2);
        int pick = await this.extensibility.Shell().ShowPromptAsync("This code block does not name a file. Where should it go?", options, cancellationToken);
        if (pick == 2)
        {
            return await this.extensibility.Shell().ShowOpenFileDialogAsync(new FileDialogOptions { Title = "Apply the code block to", InitialDirectory = this.host.WorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) }, cancellationToken);
        }

        return pick == 1 ? active : null;
    }

    private enum PartialApply
    {
        Cancel,
        AskAgent,
        Replace,
    }

    public async Task SetModeAsync(string modeId)
    {
        try
        {
            await this.host.SetModeAsync(modeId);
        }
        catch (Exception e)
        {
            this.host.Chat.AddNotice($"Could not switch to {modeId}: {e.Message}", isError: true);
        }
        finally
        {
            // The picker shows what the session has: the new mode, or the old one when the switch failed or no
            // session was running to take it.
            this.ViewModel.Resync();
        }
    }

    public async Task SetModelAsync(string modelId)
    {
        try
        {
            await this.host.SetModelAsync(modelId);
        }
        catch (Exception e)
        {
            this.host.Chat.AddNotice($"Could not switch to {modelId}: {e.Message}", isError: true);
        }
        finally
        {
            this.ViewModel.Resync();
        }
    }

    /// <summary>A chat action failed: an error row says so (and the log has the details).</summary>
    public void ReportFailure(string action, Exception e)
    {
        this.Trace($"{action} failed: {e}");
        // A send that failed before its turn ran can be retried (Retry re-sends it); other actions are just reported.
        this.host.Chat.AddNotice($"{action} failed: {e.Message}", isError: true, canRetry: action is "Send" or "Retry");
    }

    /// <summary>A line for the LocalPilot output pane.</summary>
    public void Trace(string line) => _ = this.LogAsync(line);

    public void Respond(int permissionItemId, string optionId) => this.host.Chat.Respond(permissionItemId, optionId);

    /// <summary>Attaches context to the composer (the user types the question) and shows the chat.</summary>
    public async Task AttachAsync(string label, string path, string? text, CancellationToken cancellationToken, bool activate = true)
    {
        this.ViewModel.AddAttachment(label, path, text);
        await this.ShowChatAsync(activate, cancellationToken);
    }

    /// <summary>Shows the chat and sends a prompt right away (Explain this file, Fix errors).</summary>
    public async Task AskAsync(string text, IReadOnlyList<JsonNode> context, string display, CancellationToken cancellationToken)
    {
        await this.ShowChatAsync(true, cancellationToken);
        _ = Task.Run(async () =>
        {
            try
            {
                await this.SendAsync(text, context, display, CancellationToken.None);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                this.ReportFailure(display, e);
            }
        });
    }

    /// <summary>"Attach file…": the file picker, starting in the working folder.</summary>
    public async Task PickFilesAsync(CancellationToken cancellationToken)
    {
        var picked = await this.extensibility.Shell().ShowOpenMultipleFilesDialogAsync(
            new FileDialogOptions { Title = "Add files to the LocalPilot chat", InitialDirectory = this.host.WorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) },
            cancellationToken);
        foreach (string path in picked ?? Array.Empty<string>())
        {
            this.ViewModel.AddAttachment(Path.GetFileName(path), path, null);
        }
    }

    public async Task OpenDiffAsync(string path)
    {
        var change = this.host.Files.Changes.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase));
        if (change is null)
        {
            return;
        }

        try
        {
            DiffLauncher.Open(change);
        }
        catch (Exception e)
        {
            await this.extensibility.Shell().ShowPromptAsync($"Could not open the diff: {e.Message}", PromptOptions.OK, CancellationToken.None);
        }
    }

    /// <summary>Keep: the change stays, the file leaves the review list.</summary>
    public Task KeepAsync(string path)
    {
        this.host.Files.Forget(path);
        return Task.CompletedTask;
    }

    /// <summary>Undo: the file goes back to its text before the agent's first write (one editor undo step).</summary>
    public async Task UndoAsync(string path, CancellationToken cancellationToken)
    {
        if (this.host.Chat.IsBusy)
        {
            this.host.Chat.AddNotice("Stop LocalPilot before undoing its changes, so it does not write the file again.");
            return;
        }

        try
        {
            // False: the file already left the review list (kept, or undone by an earlier click), so nothing was written.
            if (await this.host.Files.RevertAsync(path, cancellationToken))
            {
                this.host.Chat.AddNotice($"Undid LocalPilot's changes to {Path.GetFileName(path)}.");
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.host.Chat.AddNotice($"Could not undo {Path.GetFileName(path)}: {e.Message}", isError: true);
        }
    }

    public Task KeepAllAsync(CancellationToken cancellationToken)
    {
        foreach (var c in this.host.Files.Changes)
        {
            this.host.Files.Forget(c.Path);
        }

        return Task.CompletedTask;
    }

    public async Task UndoAllAsync(CancellationToken cancellationToken)
    {
        var changes = this.host.Files.Changes;
        if (changes.Count == 0)
        {
            return;
        }

        bool sure = await this.extensibility.Shell().ShowPromptAsync(
            $"Undo LocalPilot's changes to {changes.Count} file(s)? Each file goes back to its text from before LocalPilot changed it.",
            PromptOptions.OKCancel with { Title = "LocalPilot" },
            cancellationToken);
        if (!sure)
        {
            return;
        }

        foreach (var c in changes)
        {
            await this.UndoAsync(c.Path, cancellationToken);
        }
    }

    /// <summary>Copy (code block): the text goes on the clipboard.</summary>
    public async Task CopyAsync(string text)
    {
        try
        {
            await Editor.Clipboard.SetTextAsync(text);
        }
        catch (Exception e)
        {
            this.host.Chat.AddNotice($"Could not copy: {e.Message}", isError: true);
        }
    }

    /// <summary>Insert at cursor (code block): replaces the selection in the editor the user last worked in.</summary>
    public async Task InsertAtCursorAsync(string text, CancellationToken cancellationToken)
    {
        var view = this.Editors.Last;
        if (view is null)
        {
            this.host.Chat.AddNotice("Click in an editor first: Insert at cursor puts the code where the cursor is.");
            return;
        }

        try
        {
            await this.extensibility.Editor().EditAsync(batch => view.Document.AsEditable(batch).Replace(view.Selection.Extent, text), cancellationToken);
            await this.extensibility.Documents().OpenDocumentAsync(view.Uri, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The view moved on (the user typed, or the snapshot is no longer cached): ask for a fresh cursor.
            this.trace.TraceInformation($"LocalPilot: insert failed ({e.Message})");
            this.host.Chat.AddNotice("The editor changed since the cursor was last seen. Click where the code should go and try again.");
        }
    }

    public async Task OpenFileAsync(string path, CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            await this.extensibility.Documents().OpenDocumentAsync(new Uri(path), cancellationToken);
        }
    }

    /// <summary>Opens the working folder in File Explorer.</summary>
    public Task OpenWorkingFolderAsync(CancellationToken cancellationToken)
    {
        string? dir = this.host.WorkingDirectory;
        if (dir is not null && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })?.Dispose();
        }

        return Task.CompletedTask;
    }

    /// <summary>Opens the first file a tool call names (read_file, edit_file…).</summary>
    public async Task OpenToolLocationAsync(int itemId, CancellationToken cancellationToken)
    {
        var call = this.host.Chat.Items.OfType<ToolCallItem>().FirstOrDefault(c => c.Id == itemId);
        string? loc = call?.Locations.FirstOrDefault();
        if (loc is null)
        {
            return;
        }

        string full = Path.IsPathRooted(loc) ? loc : Path.Combine(this.host.WorkingDirectory ?? string.Empty, loc);
        await this.OpenFileAsync(full, cancellationToken);
    }

    /// <summary>
    /// "Start Ollama": runs <c>ollama serve</c> when Ollama is installed (it keeps running in the background), waits for
    /// it to answer, then restarts LocalPilot so the models are listed; else opens Ollama's download page.
    /// </summary>
    public async Task StartOllamaAsync(CancellationToken cancellationToken)
    {
        if (this.IsReady && this.host.Supports(LocalPilot.Acp.Management.ManageMethods.ModelsStartOllama))
        {
            // The CLI's model manager starts (or installs-and-starts) Ollama the way VS Code does.
            JsonNode? r = null;
            await this.WithProgressAsync("Starting Ollama", async ct => r = await this.host.CallExtensionAsync(LocalPilot.Acp.Management.ManageMethods.ModelsStartOllama, null, ct), cancellationToken);
            var outcome = LocalPilot.Acp.Management.ManageResult.Parse(r);
            if (!outcome.Ok)
            {
                this.host.Chat.AddNotice($"Could not start Ollama: {outcome.Message}", isError: true);
                await OpenUrlAsync(OllamaDownloadUrl);
                return;
            }

            await this.RestartAsync(cancellationToken);
            return;
        }

        string? exe = FindOnPath("ollama.exe") ?? FindOnPath("ollama")
            ?? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe") }.FirstOrDefault(File.Exists);
        if (exe is null)
        {
            await OpenUrlAsync(OllamaDownloadUrl);
            return;
        }

        await this.WithProgressAsync(
            "Starting Ollama",
            async ct =>
            {
                Process.Start(new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true })?.Dispose();
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                for (int i = 0; i < 20 && !ct.IsCancellationRequested; i++)
                {
                    try
                    {
                        using var r = await http.GetAsync("http://localhost:11434/api/version", ct);
                        if (r.IsSuccessStatusCode)
                        {
                            break;
                        }
                    }
                    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
                    {
                        // Not up yet.
                    }

                    await Task.Delay(500, ct);
                }
            },
            cancellationToken);
        await this.RestartAsync(cancellationToken);
    }

    /// <summary>The user accepted the offer to move the chat to the open solution's folder.</summary>
    public Task SwitchToSolutionFolderAsync(CancellationToken cancellationToken) => this.NewChatAsync(cancellationToken);

    /// <summary>
    /// The solution may have changed: an empty chat moves to the new folder at once, a chat with a conversation gets an
    /// offer (see <see cref="WorkspaceFolder.Decide"/>).
    /// </summary>
    public async Task CheckFolderAsync(CancellationToken cancellationToken)
    {
        if (this.host.Status != AgentStatus.Ready)
        {
            return;
        }

        await this.folderGate.WaitAsync(cancellationToken);
        try
        {
            // Decided under the gate, from the state after any switch that was running: a second caller sees the
            // new folder and does nothing, instead of replacing the chat the first one just started.
            if (this.host.Status != AgentStatus.Ready)
            {
                return;
            }

            var next = await this.ChooseFolderAsync(cancellationToken);
            switch (WorkspaceFolder.Decide(this.host.WorkingDirectory, next, this.host.Chat.Items.Count > 0 || this.host.Chat.IsBusy))
            {
                case FolderSwitch.SwitchNow:
                    await this.NewChatLockedAsync(cancellationToken);
                    break;
                case FolderSwitch.Offer when !WorkspaceFolder.SameFolder(this.offeredFolder, next.Path):
                    // Offered once per folder: dismissing the bar is an answer.
                    this.offeredFolder = next.Path;
                    this.ViewModel.OfferFolderSwitch(next.Path);
                    break;
            }
        }
        finally
        {
            this.folderGate.Release();
        }
    }

    /// <summary>
    /// "Open LocalPilot settings": providers, models and approvals are LocalPilot's own settings in
    /// ~/.localpilot/config.json (shared with the CLI and VS Code); opens that file in the editor, with a commented
    /// template when it does not exist yet.
    /// </summary>
    public async Task OpenLocalPilotSettingsAsync(CancellationToken cancellationToken)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".localpilot");
        string file = Path.Combine(dir, "config.json");
        if (!File.Exists(file))
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(
                file,
                "// LocalPilot settings, shared by Visual Studio, the `localpilot` CLI and VS Code.\n" +
                $"// Keys and examples: {SettingsDocsUrl}\n" +
                "// After editing, press Restart in the LocalPilot window.\n" +
                "{\n" +
                "  // \"providers\": [{ \"id\": \"ollama\", \"type\": \"openai\", \"baseUrl\": \"http://localhost:11434/v1\" }],\n" +
                "  // \"defaultModel\": \"ollama/qwen3:8b\"\n" +
                "}\n",
                cancellationToken);
        }

        await this.extensibility.Documents().OpenDocumentAsync(new Uri(file), cancellationToken);
    }

    public static Task OpenUrlAsync(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>How to start the agent: Node.js (setting or detected), the bundled CLI, the working folder.</summary>
    private async Task<AgentLaunch> LaunchAsync(CancellationToken cancellationToken)
    {
        string configured = await this.ReadSettingAsync(LocalPilotSettings.NodePath, string.Empty, cancellationToken);
        string extraArgs = await this.ReadSettingAsync(LocalPilotSettings.ExtraArgs, string.Empty, cancellationToken);
        var (node, problem) = NodeLocator.Find(configured);
        if (node is null)
        {
            throw new InvalidOperationException(problem!.Message + (problem.Tried.Count > 0 ? $"{Environment.NewLine}Tried: {string.Join(", ", problem.Tried)}" : string.Empty));
        }

        string extensionDir = Path.GetDirectoryName(typeof(LocalPilotService).Assembly.Location)!;
        string cli = Path.Combine(extensionDir, "cli", "dist", "cli.js");
        if (!File.Exists(cli))
        {
            throw new InvalidOperationException($"The bundled LocalPilot CLI is missing ({cli}). Reinstall the extension.");
        }

        var choice = await this.ChooseFolderAsync(cancellationToken);
        Directory.CreateDirectory(choice.Path);
        this.folder = choice;
        this.ViewModel.SetFolder(choice);
        this.WatchForSolution();

        await this.LogAsync($"Starting node {node.Version} ({node.Path}) {cli} --acp {extraArgs} in {choice.Path}{(choice.IsFallback ? " (no solution open)" : string.Empty)}");
        return AgentLaunch.ForCli(node.Path, cli, choice.Path, extraArgs);
    }

    /// <summary>The open solution's (or folder's) directory, else <c>%USERPROFILE%\LocalPilot</c>.</summary>
    private async Task<WorkspaceChoice> ChooseFolderAsync(CancellationToken cancellationToken)
    {
        string? dir = null;
        try
        {
            var solutions = await this.extensibility.Workspaces().QuerySolutionAsync(s => s.With(x => x.Directory), cancellationToken);
            dir = solutions.FirstOrDefault()?.Directory;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.trace.TraceInformation($"LocalPilot: no solution folder ({e.Message})");
        }

        return WorkspaceFolder.Choose(dir, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Directory.Exists);
    }

    /// <summary>
    /// Looks at the open solution every few seconds (VisualStudio.Extensibility has no solution-opened event for
    /// out-of-process extensions), so an empty chat follows the solution the user opens or switches to, and a chat with a
    /// conversation offers to.
    /// </summary>
    private void WatchForSolution()
    {
        if (Interlocked.Exchange(ref this.watching, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (!this.disposed.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), this.disposed.Token);
                    try
                    {
                        await this.CheckFolderAsync(this.disposed.Token);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        // One failed look (a restart that did not come up) must not end the watch.
                        await this.LogAsync($"Solution check failed: {e.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
            catch (Exception e)
            {
                await this.LogAsync($"Solution watch stopped: {e.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref this.watching, 0);
            }
        });
    }

    private async Task ApplyDefaultModeAsync(CancellationToken cancellationToken)
    {
        if (this.modeApplied || this.host.Status != AgentStatus.Ready)
        {
            return;
        }

        this.modeApplied = true;
        string mode = await this.ReadSettingAsync(LocalPilotSettings.DefaultMode, "agent", cancellationToken);
        if (this.host.Chat.Modes.Any(m => m.Id == mode))
        {
            await this.SetModeAsync(mode);
        }
    }

    /// <summary>Runs work with a Task Status Center entry (the standard progress UI); cancelling it cancels the work.</summary>
    private async Task WithProgressAsync(string title, Func<CancellationToken, Task> work, CancellationToken cancellationToken, bool cancellable = false, bool trackTurn = false)
    {
        ProgressReporter? progress = null;
        try
        {
            progress = await this.extensibility.Shell().StartProgressReportingAsync(title, new ProgressReporterOptions(cancellable), cancellationToken);
            progress.Report(new ProgressStatus(null, title + "…"));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.trace.TraceInformation($"LocalPilot: no progress reporting ({e.Message})");
        }

        try
        {
            // A turn's entry follows it: "Waiting for your approval: Run npm test" while an approval card is open.
            using var tracked = trackTurn ? this.Activity.TrackTurn(progress) : null;
            using var linked = progress is null
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, progress.CancellationToken);
            await work(linked.Token);
        }
        finally
        {
            progress?.Dispose();
        }
    }

    private static string? FindOnPath(string exe)
    {
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string full = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry.
            }
        }

        return null;
    }

    private async Task<T> ReadSettingAsync<T>(Microsoft.VisualStudio.Extensibility.Settings.Setting<T> setting, T fallback, CancellationToken cancellationToken)
        where T : notnull
    {
        try
        {
            var value = await this.extensibility.Settings().ReadEffectiveValueAsync(setting, cancellationToken);
            return value.ValueOrDefault(fallback);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.trace.TraceInformation($"LocalPilot: could not read a setting ({e.Message})");
            return fallback;
        }
    }

    private async Task LogAsync(string line)
    {
        // One writer at a time: concurrent first lines would each create an output channel, and lines keep their order.
        await this.logGate.WaitAsync();
        try
        {
            this.log ??= await this.extensibility.Views().Output.CreateOutputChannelAsync("LocalPilot", CancellationToken.None);
            await this.log.WriteLineAsync(AgentActivities.Stamp(DateTime.Now, line));
        }
        catch (Exception e)
        {
            this.trace.TraceInformation($"LocalPilot: {line} ({e.Message})");
        }
        finally
        {
            this.logGate.Release();
        }
    }

    /// <summary>
    /// Once after an update, a notice in the chat says so and points to the release notes (no telemetry: the last
    /// version is kept in %LOCALAPPDATA%\LocalPilot\visualstudio-version.txt).
    /// </summary>
    private void AnnounceUpdate()
    {
        if (Interlocked.Exchange(ref this.updateChecked, 1) == 1)
        {
            return;
        }

        string version = typeof(LocalPilotService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        string state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalPilot", "visualstudio-version.txt");
        if (WhatsNew.CheckAndRecord(state, version))
        {
            this.host.Chat.AddNotice($"{WhatsNew.Notice(version)} See Extensions > What's New in LocalPilot.");
            _ = this.LogAsync(WhatsNew.Notice(version) + " Release notes: " + WhatsNew.ReleaseNotesUrl);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // The token source is not disposed: the solution watch may still be reading its token as it winds down.
        await this.disposed.CancelAsync();
        await this.host.DisposeAsync();
        this.log?.Dispose();
        this.appearanceSubscription?.Dispose();
    }
}
