using System.Diagnostics;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using LocalPilot.VisualStudio.Editor;
using LocalPilot.VisualStudio.ToolWindows;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Documents;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.ProjectSystem.Query;
using Microsoft.VisualStudio.Threading;

namespace LocalPilot.VisualStudio;

/// <summary>
/// The extension's one agent: starts the bundled CLI (<c>node &lt;extension&gt;/cli/dist/cli.js --acp</c>) in the
/// solution's folder on first use, owns the chat view model, and carries out what the tool window and the commands ask
/// for (send, stop, new chat, restart, approvals, diffs, settings).
/// </summary>
internal sealed class LocalPilotService : System.IAsyncDisposable
{
    public const string DocsUrl = "https://isathish.github.io/localpilot/docs/visual-studio/";
    public const string SettingsDocsUrl = "https://isathish.github.io/localpilot/docs/terminal-and-cli/#settings";

    private readonly VisualStudioExtensibility extensibility;
    private readonly TraceSource trace;
    private readonly AgentHost host;
    private readonly NonConcurrentSynchronizationContext ui = new(sticky: false);
    private readonly Lazy<ChatViewModel> viewModel;
    private OutputChannel? log;
    private bool modeApplied;

    public LocalPilotService(VisualStudioExtensibility extensibility, TraceSource trace)
    {
        this.extensibility = extensibility;
        this.trace = trace;
        var files = new VsFileSystem(extensibility, ct => this.ReadSettingAsync(LocalPilotSettings.OpenEditedFiles, true, ct));
        this.host = new AgentHost(this.LaunchAsync, files, typeof(LocalPilotService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
        this.host.Log += line => _ = this.LogAsync(line);
        this.host.StatusChanged += () =>
        {
            this.trace.TraceInformation($"LocalPilot: {this.host.Status} {this.host.StatusDetail}");
            if (this.host.Status == AgentStatus.Ready)
            {
                this.modeApplied = false;
            }
        };
        this.viewModel = new Lazy<ChatViewModel>(() =>
        {
            var vm = new ChatViewModel(this, this.ui);
            vm.Attach(this.host);
            return vm;
        });
    }

    public ChatViewModel ViewModel => this.viewModel.Value;

    public SynchronizationContext UiContext => this.ui;

    /// <summary>The tool window opened: start the agent in the background (the window shows the progress).</summary>
    public void EnsureStarted() => _ = Task.Run(async () =>
    {
        await this.host.StartAsync(CancellationToken.None);
        await this.ApplyDefaultModeAsync(CancellationToken.None);
    });

    public async Task SendAsync(string text, IReadOnlyList<JsonNode> context, string display, CancellationToken cancellationToken)
    {
        if (this.host.Chat.IsBusy)
        {
            this.host.Chat.AddNotice("LocalPilot is still working on the previous message. Press Stop first.");
            return;
        }

        await this.host.StartAsync(cancellationToken);
        await this.ApplyDefaultModeAsync(cancellationToken);
        await this.host.SendAsync(text, context, display, CancellationToken.None);
    }

    public Task StopAsync() => this.host.StopTurnAsync();

    /// <summary>New chat: a new session (and a new agent if the solution changed).</summary>
    public async Task NewChatAsync(CancellationToken cancellationToken)
    {
        string folder = await this.SolutionFolderAsync(cancellationToken);
        if (this.host.Status != AgentStatus.Ready || !string.Equals(folder, this.host.WorkingDirectory, StringComparison.OrdinalIgnoreCase))
        {
            await this.host.RestartAsync(cancellationToken);
        }
        else
        {
            await this.host.NewChatAsync(cancellationToken);
        }

        this.modeApplied = false;
        await this.ApplyDefaultModeAsync(cancellationToken);
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        await this.host.RestartAsync(cancellationToken);
        this.modeApplied = false;
        await this.ApplyDefaultModeAsync(cancellationToken);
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
    }

    public void Respond(int permissionItemId, string optionId) => this.host.Chat.Respond(permissionItemId, optionId);

    /// <summary>Attaches context to the composer (the user types the question) and shows the chat.</summary>
    public async Task AttachAsync(string label, string path, string? text, CancellationToken cancellationToken)
    {
        this.ViewModel.AddAttachment(label, path, text);
        await this.extensibility.Shell().ShowToolWindowAsync<ChatToolWindow>(activate: true, cancellationToken);
    }

    /// <summary>Shows the chat and sends a prompt right away (Explain this file, Fix errors).</summary>
    public async Task AskAsync(string text, IReadOnlyList<JsonNode> context, string display, CancellationToken cancellationToken)
    {
        await this.extensibility.Shell().ShowToolWindowAsync<ChatToolWindow>(activate: true, cancellationToken);
        _ = Task.Run(() => this.SendAsync(text, context, display, CancellationToken.None));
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

    public async Task OpenFileAsync(string path, CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            await this.extensibility.Documents().OpenDocumentAsync(new Uri(path), cancellationToken);
        }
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

    /// <summary>How to start the agent: Node.js (setting or detected), the bundled CLI, the solution folder.</summary>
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

        string folder = await this.SolutionFolderAsync(cancellationToken);
        await this.LogAsync($"Starting node {node.Version} ({node.Path}) {cli} --acp {extraArgs} in {folder}");
        return AgentLaunch.ForCli(node.Path, cli, folder, extraArgs);
    }

    /// <summary>The open solution's folder; else the active document's folder; else the user's profile.</summary>
    private async Task<string> SolutionFolderAsync(CancellationToken cancellationToken)
    {
        try
        {
            var solutions = await this.extensibility.Workspaces().QuerySolutionAsync(s => s.With(x => x.Directory), cancellationToken);
            string? dir = solutions.FirstOrDefault()?.Directory;
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                return Path.GetFullPath(dir);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.trace.TraceInformation($"LocalPilot: no solution folder ({e.Message})");
        }

        var docs = await this.extensibility.Documents().GetOpenDocumentsAsync(cancellationToken);
        string? docDir = docs.Select(d => d.Moniker).Where(u => u.IsFile).Select(u => Path.GetDirectoryName(u.LocalPath)).FirstOrDefault(d => d is not null && Directory.Exists(d));
        return docDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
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
        try
        {
            this.log ??= await this.extensibility.Views().Output.CreateOutputChannelAsync("LocalPilot", CancellationToken.None);
            await this.log.WriteLineAsync(line);
        }
        catch (Exception e)
        {
            this.trace.TraceInformation($"LocalPilot: {line} ({e.Message})");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await this.host.DisposeAsync();
        this.log?.Dispose();
    }
}
