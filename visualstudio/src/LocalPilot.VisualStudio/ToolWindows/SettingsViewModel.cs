using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Management;
using Microsoft.VisualStudio.Extensibility.UI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>
/// The LocalPilot Settings page: the same sections as VS Code's Settings page, each backed by the agent's
/// <c>_localpilot/…</c> management methods (the CLI's own providers, models, settings, MCP, secrets and memory
/// commands). Secret values only travel to the agent; nothing returned ever contains one.
/// </summary>
[DataContract]
internal sealed class SettingsViewModel : NotifyPropertyChangedObject
{
    private readonly LocalPilotService service;
    private string section = "dashboard";
    private string message = string.Empty;
    private bool messageIsError;
    private bool available;
    private string unavailableText = "Starting LocalPilot…";
    private bool loading;
    private string selectedPresetKey = string.Empty;
    private string addUrl = string.Empty;
    private string addKey = string.Empty;
    private string pullName = string.Empty;
    private string maxIterations = string.Empty;
    private bool dangerousAlwaysAsk = true;
    private bool memoryEnabled = true;
    private bool telemetryEnabled = true;
    private string mcpName = string.Empty;
    private string mcpTarget = string.Empty;
    private bool mcpProject;
    private string newSecretName = string.Empty;
    private string newSecretValue = string.Empty;
    private string storeText = string.Empty;
    private string dashSummary = string.Empty;
    private string dashTokens = string.Empty;
    private string dashCost = string.Empty;
    private string dashTools = string.Empty;
    private string approvalsNote = string.Empty;
    private string approvalsLockNote = string.Empty;
    private bool telemetryLocked;
    private string gallerySource = "ollama";
    private string galleryQuery = string.Empty;
    private string galleryStatus = string.Empty;
    private bool galleryHasMore;
    private int galleryPage = 1;
    private string skillsSummary = string.Empty;
    private string noteName = string.Empty;
    private string noteText = string.Empty;
    private bool noteGlobal;
    private bool syncing;
    private int loads;
    private AgentSettings? current;
    private CancellationTokenSource? jobPoll;

    public SettingsViewModel(LocalPilotService service)
    {
        this.service = service;
        foreach (var (id, title, icon) in SectionList)
        {
            string sid = id;
            this.Sections.Add(new SettingsSectionViewModel(id, title, icon, new AsyncCommand((_, ct) => this.ShowSectionAsync(sid, ct))));
        }

        this.RefreshCommand = new AsyncCommand((_, ct) => this.LoadAsync(ct));
        this.AddProviderCommand = new AsyncCommand((_, ct) => this.AddProviderAsync(ct));
        this.PullCommand = new AsyncCommand((_, ct) => this.PullAsync(this.PullName.Trim(), "ollama", ct));
        this.SearchGalleryCommand = new AsyncCommand((_, ct) => this.SearchGalleryAsync(1, ct));
        this.MoreGalleryCommand = new AsyncCommand((_, ct) => this.SearchGalleryAsync(this.galleryPage + 1, ct));
        this.SaveNoteCommand = new AsyncCommand((_, ct) => this.SaveNoteAsync(ct));
        foreach (var (key, label) in GallerySourceList)
        {
            this.GallerySources.Add(new PresetChoiceViewModel(key, label));
        }

        this.StartOllamaCommand = new AsyncCommand((_, ct) => this.RunAsync(ManageMethods.ModelsStartOllama, null, ct, reload: "models"));
        this.SaveMaxIterationsCommand = new AsyncCommand((_, ct) => this.SaveMaxIterationsAsync(ct));
        this.AddMcpCommand = new AsyncCommand((_, ct) => this.AddMcpAsync(ct));
        this.AddSecretCommand = new AsyncCommand((_, ct) => this.AddSecretAsync(ct));
        this.OpenConfigCommand = new AsyncCommand((_, ct) => service.OpenLocalPilotSettingsAsync(ct));
        this.RestartCommand = new AsyncCommand(async (_, ct) =>
        {
            await service.RestartAsync(ct);
            await this.LoadAsync(ct);
        });
        this.Sections[0].IsSelected = true;
    }

    /// <summary>Id, title and KnownMonikers image of each section, in VS Code's order.</summary>
    internal static readonly (string Id, string Title, string Icon)[] SectionList =
    [
        ("dashboard", "Dashboard", "KnownMonikers.BarChart"),
        ("providers", "Providers", "KnownMonikers.CloudServer"),
        ("models", "Models", "KnownMonikers.NeuralNetwork"),
        ("gallery", "Model gallery", "KnownMonikers.Gallery"),
        ("approvals", "Agent & approvals", "KnownMonikers.UACShield"),
        ("skills", "Skills & subagents", "KnownMonikers.Library"),
        ("mcp", "MCP servers", "KnownMonikers.ServerSettings"),
        ("secrets", "Secrets", "KnownMonikers.Lock"),
        ("memory", "Memory & history", "KnownMonikers.History"),
        ("advanced", "Advanced", "KnownMonikers.Settings"),
    ];

    /// <summary>Text size and font of Tools > Options > LocalPilot > Chat position and appearance (SettingsControl.xaml binds Appearance.*).</summary>
    [DataMember]
    public AppearanceViewModel Appearance => this.service.Appearance;

    [DataMember]
    public ObservableList<SettingsSectionViewModel> Sections { get; } = new();

    [DataMember]
    public string Section
    {
        get => this.section;
        private set => this.SetProperty(ref this.section, value);
    }

    /// <summary>The last action's outcome (what the CLI command said).</summary>
    [DataMember]
    public string Message
    {
        get => this.message;
        private set => this.SetProperty(ref this.message, value);
    }

    [DataMember]
    public bool MessageIsError
    {
        get => this.messageIsError;
        private set => this.SetProperty(ref this.messageIsError, value);
    }

    /// <summary>The agent runs and serves the management methods.</summary>
    [DataMember]
    public bool Available
    {
        get => this.available;
        private set => this.SetProperty(ref this.available, value);
    }

    [DataMember]
    public string UnavailableText
    {
        get => this.unavailableText;
        private set => this.SetProperty(ref this.unavailableText, value);
    }

    [DataMember]
    public bool Loading
    {
        get => this.loading;
        private set => this.SetProperty(ref this.loading, value);
    }

    // ---- Dashboard
    [DataMember]
    public string DashSummary
    {
        get => this.dashSummary;
        private set => this.SetProperty(ref this.dashSummary, value);
    }

    [DataMember]
    public string DashTokens
    {
        get => this.dashTokens;
        private set => this.SetProperty(ref this.dashTokens, value);
    }

    [DataMember]
    public string DashCost
    {
        get => this.dashCost;
        private set => this.SetProperty(ref this.dashCost, value);
    }

    [DataMember]
    public string DashTools
    {
        get => this.dashTools;
        private set => this.SetProperty(ref this.dashTools, value);
    }

    [DataMember]
    public ObservableList<InfoRowViewModel> DashModels { get; } = new();

    // ---- Providers
    [DataMember]
    public ObservableList<ProviderRowViewModel> Providers { get; } = new();

    [DataMember]
    public ObservableList<PresetChoiceViewModel> Presets { get; } = new();

    [DataMember]
    public string SelectedPresetKey
    {
        get => this.selectedPresetKey;
        set => this.SetProperty(ref this.selectedPresetKey, value ?? string.Empty);
    }

    /// <summary>A server URL to add instead of a preset.</summary>
    [DataMember]
    public string AddUrl
    {
        get => this.addUrl;
        set => this.SetProperty(ref this.addUrl, value ?? string.Empty);
    }

    [DataMember]
    public string AddKey
    {
        get => this.addKey;
        set
        {
            if (this.SetProperty(ref this.addKey, value ?? string.Empty))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.AddKeyMask));
            }
        }
    }

    /// <summary>Bullets drawn over the key box (a WPF PasswordBox cannot be bound, and Remote UI has no code-behind).</summary>
    [DataMember]
    public string AddKeyMask => Mask(this.addKey);

    // ---- Models
    [DataMember]
    public ObservableList<ModelRowViewModel> Models { get; } = new();

    [DataMember]
    public ObservableList<JobRowViewModel> Jobs { get; } = new();

    [DataMember]
    public string PullName
    {
        get => this.pullName;
        set => this.SetProperty(ref this.pullName, value ?? string.Empty);
    }

    // ---- Model gallery
    internal static readonly (string Key, string Label)[] GallerySourceList =
    [
        ("ollama", "Ollama library"),
        ("docker", "Docker Hub (ai/)"),
        ("huggingface", "Hugging Face (GGUF)"),
    ];

    [DataMember]
    public ObservableList<PresetChoiceViewModel> GallerySources { get; } = new();

    [DataMember]
    public string GallerySource
    {
        get => this.gallerySource;
        set
        {
            if (this.SetProperty(ref this.gallerySource, string.IsNullOrEmpty(value) ? "ollama" : value) && this.Section == "gallery")
            {
                _ = this.SearchGalleryAsync(1, CancellationToken.None);
            }
        }
    }

    [DataMember]
    public string GalleryQuery
    {
        get => this.galleryQuery;
        set => this.SetProperty(ref this.galleryQuery, value ?? string.Empty);
    }

    /// <summary>"12 models", "Searching…" or why the registry did not answer.</summary>
    [DataMember]
    public string GalleryStatus
    {
        get => this.galleryStatus;
        private set => this.SetProperty(ref this.galleryStatus, value);
    }

    [DataMember]
    public bool GalleryHasMore
    {
        get => this.galleryHasMore;
        private set => this.SetProperty(ref this.galleryHasMore, value);
    }

    [DataMember]
    public ObservableList<GalleryRowViewModel> GalleryModels { get; } = new();

    // ---- Agent & approvals
    [DataMember]
    public ObservableList<ApprovalPresetViewModel> ApprovalPresetList { get; } = new();

    [DataMember]
    public ObservableList<ApprovalKindViewModel> ApprovalKinds { get; } = new();

    [DataMember]
    public string ApprovalsNote
    {
        get => this.approvalsNote;
        private set => this.SetProperty(ref this.approvalsNote, value);
    }

    /// <summary>What the organization's policy decides here (empty when nothing is managed).</summary>
    [DataMember]
    public string ApprovalsLockNote
    {
        get => this.approvalsLockNote;
        private set
        {
            if (this.SetProperty(ref this.approvalsLockNote, value))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.ApprovalsLocked));
            }
        }
    }

    [DataMember]
    public bool ApprovalsLocked => this.approvalsLockNote.Length > 0;

    [DataMember]
    public bool TelemetryLocked
    {
        get => this.telemetryLocked;
        private set => this.SetProperty(ref this.telemetryLocked, value);
    }

    [DataMember]
    public bool DangerousAlwaysAsk
    {
        get => this.dangerousAlwaysAsk;
        set
        {
            if (this.SetProperty(ref this.dangerousAlwaysAsk, value) && !this.syncing)
            {
                _ = this.SetSettingAsync("approvals.dangerousAlwaysAsk", value);
            }
        }
    }

    [DataMember]
    public string MaxIterations
    {
        get => this.maxIterations;
        set => this.SetProperty(ref this.maxIterations, value ?? string.Empty);
    }

    [DataMember]
    public bool MemoryEnabled
    {
        get => this.memoryEnabled;
        set
        {
            if (this.SetProperty(ref this.memoryEnabled, value) && !this.syncing)
            {
                _ = this.SetSettingAsync(ManageMethods.MemoryEnabledKey, value);
            }
        }
    }

    [DataMember]
    public bool TelemetryEnabled
    {
        get => this.telemetryEnabled;
        set
        {
            if (this.SetProperty(ref this.telemetryEnabled, value) && !this.syncing)
            {
                _ = this.SetSettingAsync("telemetry.enabled", value);
            }
        }
    }

    // ---- Skills & subagents
    [DataMember]
    public string SkillsSummary
    {
        get => this.skillsSummary;
        private set => this.SetProperty(ref this.skillsSummary, value);
    }

    [DataMember]
    public ObservableList<SkillRowViewModel> Skills { get; } = new();

    [DataMember]
    public ObservableList<InfoRowViewModel> Subagents { get; } = new();

    // ---- MCP
    [DataMember]
    public ObservableList<McpRowViewModel> McpServers { get; } = new();

    [DataMember]
    public string McpName
    {
        get => this.mcpName;
        set => this.SetProperty(ref this.mcpName, value ?? string.Empty);
    }

    /// <summary>A command line (<c>npx -y @scope/server</c>) or a URL.</summary>
    [DataMember]
    public string McpTarget
    {
        get => this.mcpTarget;
        set => this.SetProperty(ref this.mcpTarget, value ?? string.Empty);
    }

    /// <summary>Save in the project's .mcp.json instead of the user file.</summary>
    [DataMember]
    public bool McpProject
    {
        get => this.mcpProject;
        set => this.SetProperty(ref this.mcpProject, value);
    }

    // ---- Secrets
    [DataMember]
    public string StoreText
    {
        get => this.storeText;
        private set => this.SetProperty(ref this.storeText, value);
    }

    [DataMember]
    public ObservableList<SecretRowViewModel> Secrets { get; } = new();

    [DataMember]
    public string NewSecretName
    {
        get => this.newSecretName;
        set => this.SetProperty(ref this.newSecretName, value ?? string.Empty);
    }

    [DataMember]
    public string NewSecretValue
    {
        get => this.newSecretValue;
        set
        {
            if (this.SetProperty(ref this.newSecretValue, value ?? string.Empty))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.NewSecretMask));
            }
        }
    }

    [DataMember]
    public string NewSecretMask => Mask(this.newSecretValue);

    // ---- Memory
    [DataMember]
    public ObservableList<InfoRowViewModel> InstructionFiles { get; } = new();

    [DataMember]
    public ObservableList<MemoryRowViewModel> Notes { get; } = new();

    [DataMember]
    public string NoteName
    {
        get => this.noteName;
        set => this.SetProperty(ref this.noteName, value ?? string.Empty);
    }

    [DataMember]
    public string NoteText
    {
        get => this.noteText;
        set => this.SetProperty(ref this.noteText, value ?? string.Empty);
    }

    /// <summary>Save the note for every project (global) instead of this one.</summary>
    [DataMember]
    public bool NoteGlobal
    {
        get => this.noteGlobal;
        set => this.SetProperty(ref this.noteGlobal, value);
    }

    // ---- Advanced
    [DataMember]
    public ObservableList<InfoRowViewModel> Environment { get; } = new();

    [DataMember]
    public IAsyncCommand RefreshCommand { get; }

    [DataMember]
    public IAsyncCommand AddProviderCommand { get; }

    [DataMember]
    public IAsyncCommand PullCommand { get; }

    [DataMember]
    public IAsyncCommand StartOllamaCommand { get; }

    [DataMember]
    public IAsyncCommand SearchGalleryCommand { get; }

    [DataMember]
    public IAsyncCommand MoreGalleryCommand { get; }

    [DataMember]
    public IAsyncCommand SaveNoteCommand { get; }

    [DataMember]
    public IAsyncCommand SaveMaxIterationsCommand { get; }

    [DataMember]
    public IAsyncCommand AddMcpCommand { get; }

    [DataMember]
    public IAsyncCommand AddSecretCommand { get; }

    [DataMember]
    public IAsyncCommand OpenConfigCommand { get; }

    [DataMember]
    public IAsyncCommand RestartCommand { get; }

    internal static string Mask(string s) => new('•', Math.Min(s.Length, 40));

    /// <summary>Shows a section (from the list, or a command such as "Open settings" in the chat).</summary>
    public async Task ShowSectionAsync(string id, CancellationToken cancellationToken)
    {
        this.Section = id;
        foreach (var s in this.Sections)
        {
            s.IsSelected = s.Id == id;
        }

        await this.LoadSectionAsync(id, cancellationToken);
    }

    /// <summary>Loads everything (the panel opened or Refresh).</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (!await this.CheckAvailableAsync(cancellationToken))
        {
            return;
        }

        await this.LoadSectionAsync(this.Section, cancellationToken);
    }

    private async Task<bool> CheckAvailableAsync(CancellationToken cancellationToken)
    {
        if (!this.service.IsReady)
        {
            await this.service.StartAgentAsync(cancellationToken);
        }

        if (!this.service.IsReady)
        {
            this.Available = false;
            this.UnavailableText = "LocalPilot is not running. Restart it, or open the chat to see what is wrong.";
            return false;
        }

        if (!ManageMethods.Required.All(this.service.SupportsAgentMethod))
        {
            this.Available = false;
            this.UnavailableText = "This LocalPilot version has no settings methods. Update the extension, or edit the settings file directly.";
            return false;
        }

        this.Available = true;
        return true;
    }

    private async Task LoadSectionAsync(string id, CancellationToken cancellationToken)
    {
        if (!this.Available && !await this.CheckAvailableAsync(cancellationToken))
        {
            return;
        }

        if (SectionMethod(id) is { } needed && !this.service.SupportsAgentMethod(needed))
        {
            this.Say("This LocalPilot version does not have this section yet. Update the extension.", error: true);
            return;
        }

        this.Loading = Interlocked.Increment(ref this.loads) > 0;
        try
        {
            switch (id)
            {
                case "dashboard": await this.LoadDashboardAsync(cancellationToken); break;
                case "providers": await this.LoadProvidersAsync(cancellationToken); break;
                case "models": await this.LoadModelsAsync(cancellationToken); break;
                case "gallery": await this.LoadGalleryAsync(cancellationToken); break;
                case "approvals": await this.LoadSettingsAsync(cancellationToken); break;
                case "skills": await this.LoadSkillsAsync(cancellationToken); break;
                case "mcp": await this.LoadMcpAsync(cancellationToken); break;
                case "secrets": await this.LoadSecretsAsync(cancellationToken); break;
                case "memory": await this.LoadMemoryAsync(cancellationToken); break;
                case "advanced": await this.LoadAdvancedAsync(cancellationToken); break;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.Say(e.Message, error: true);
        }
        finally
        {
            this.Loading = Interlocked.Decrement(ref this.loads) > 0;
        }
    }

    /// <summary>The method a section needs beyond <see cref="ManageMethods.Required"/> (an older CLI may not have it).</summary>
    internal static string? SectionMethod(string id) => id switch
    {
        "gallery" => ManageMethods.ModelsGallery,
        "skills" => ManageMethods.SkillsList,
        _ => null,
    };

    /// <summary>
    /// Replaces a list's items in one step. Loads run concurrently (a section reload and the download poll), so the
    /// clear and the adds of one must not interleave with another's.
    /// </summary>
    internal static void Replace<T>(ObservableList<T> list, IEnumerable<T> items)
    {
        var all = items.ToList();
        lock (list)
        {
            list.Clear();
            list.AddRange(all);
        }
    }

    private async Task OpenPathAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            this.Say($"{path} does not exist (yet).", error: true);
            return;
        }

        await this.service.OpenFileAsync(path, cancellationToken);
    }

    private void Say(string text, bool error = false)
    {
        this.Message = text;
        this.MessageIsError = error;
    }

    private Task<JsonNode?> CallAsync(string method, JsonObject? p, CancellationToken cancellationToken) => this.service.ManageAsync(method, p, cancellationToken);

    /// <summary>Runs a management action, shows what it said and reloads the section.</summary>
    private async Task RunAsync(string method, JsonObject? p, CancellationToken cancellationToken, string? reload = null)
    {
        try
        {
            var r = ManageResult.Parse(await this.CallAsync(method, p, cancellationToken));
            this.Say(r.Message.Length > 0 ? r.Message : r.Ok ? "Done." : "That did not work.", error: !r.Ok);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.Say(e.Message, error: true);
        }

        await this.LoadSectionAsync(reload ?? this.Section, cancellationToken);
    }

    private static IEnumerable<JsonNode?> Items(JsonNode? n, string key) => n?[key] is JsonArray a ? a : Enumerable.Empty<JsonNode?>();

    private async Task LoadDashboardAsync(CancellationToken cancellationToken)
    {
        var d = Dashboard.Parse(await this.CallAsync(ManageMethods.Dashboard, new JsonObject { ["days"] = 30 }, cancellationToken));
        var c = CultureInfo.CurrentCulture;
        this.DashSummary = d.Available ? $"{d.Runs.ToString("N0", c)} runs · {d.Done} done · {d.Stopped} stopped · {d.Failed} failed (last {d.Days} days)" : "Usage is recorded when telemetry is on (Agent & approvals).";
        this.DashTokens = $"{d.PromptTokens.ToString("N0", c)} tokens in · {d.CompletionTokens.ToString("N0", c)} out · {d.ModelCalls.ToString("N0", c)} model calls{(d.TokPerSec > 0 ? $" · {d.TokPerSec:0.#} tok/s" : string.Empty)}";
        this.DashCost = d.CostText;
        this.DashTools = $"{d.ToolCalls.ToString("N0", c)} tool calls";
        Replace(this.DashModels, d.Models.Select(m => new InfoRowViewModel(m.Model, $"{m.Calls} calls · {(m.PromptTokens + m.CompletionTokens).ToString("N0", c)} tokens{(m.CostUsd is { } usd ? $" · ${usd:0.00}" : m.Remote ? " · price unknown" : " · local")}", null)));
    }

    private async Task LoadProvidersAsync(CancellationToken cancellationToken)
    {
        var list = Items(await this.CallAsync(ManageMethods.ProvidersList, new JsonObject { ["probe"] = true }, cancellationToken), "providers").Select(ProviderInfo.Parse).ToList();
        var rows = new List<ProviderRowViewModel>();
        foreach (var p in list)
        {
            string id = p.Id;
            ProviderRowViewModel? row = null;
            row = new ProviderRowViewModel(
                p,
                new AsyncCommand((_, ct) => this.RunAsync(ManageMethods.ProvidersTest, new JsonObject { ["id"] = id }, ct)),
                new AsyncCommand((_, ct) => this.RunAsync(ManageMethods.ProvidersSetEnabled, new JsonObject { ["id"] = id, ["enabled"] = !p.Enabled }, ct)),
                new AsyncCommand(async (_, ct) =>
                {
                    string key = row!.KeyInput.Trim();
                    row.KeyInput = string.Empty;
                    if (key.Length == 0)
                    {
                        this.Say("Type or paste the API key first.", error: true);
                        return;
                    }

                    await this.RunAsync(ManageMethods.ProvidersSetKey, new JsonObject { ["id"] = id, ["key"] = key }, ct);
                }),
                new AsyncCommand(async (_, ct) =>
                {
                    if (await this.service.ConfirmAsync($"Remove the API key of {p.Name}? It is deleted from the secret store.", ct))
                    {
                        await this.RunAsync(ManageMethods.ProvidersSetKey, new JsonObject { ["id"] = id, ["remove"] = true }, ct);
                    }
                }),
                new AsyncCommand(async (_, ct) =>
                {
                    if (await this.service.ConfirmAsync($"Remove the provider {p.Name}? Its stored key is deleted too.", ct))
                    {
                        await this.RunAsync(ManageMethods.ProvidersRemove, new JsonObject { ["id"] = id }, ct);
                    }
                }));
            rows.Add(row);
        }

        Replace(this.Providers, rows);
        if (this.Presets.Count == 0)
        {
            Replace(this.Presets, Items(await this.CallAsync(ManageMethods.ProvidersPresets, null, cancellationToken), "presets").Select(ProviderPresetInfo.Parse).Select(pr =>
                new PresetChoiceViewModel(pr.Key, $"{pr.Label} ({pr.Group switch { "local" => "On this machine", "cloud" => "Cloud API (your key)", _ => "Gateway" }})")));
        }
    }

    private async Task AddProviderAsync(CancellationToken cancellationToken)
    {
        string target = this.AddUrl.Trim().Length > 0 ? this.AddUrl.Trim() : this.SelectedPresetKey;
        string key = this.AddKey.Trim();
        this.AddKey = string.Empty;
        if (target.Length == 0)
        {
            this.Say("Pick a preset or enter a server URL.", error: true);
            return;
        }

        var p = new JsonObject { ["target"] = target };
        if (key.Length > 0)
        {
            p["key"] = key;
        }

        this.AddUrl = string.Empty;
        await this.RunAsync(ManageMethods.ProvidersAdd, p, cancellationToken, reload: "providers");
    }

    private async Task LoadModelsAsync(CancellationToken cancellationToken)
    {
        var list = Items(await this.CallAsync(ManageMethods.ModelsList, new JsonObject { ["refresh"] = true }, cancellationToken), "models").Select(ModelEntry.Parse).ToList();
        Replace(this.Models, list.Select(m =>
        {
            string id = m.Id;
            return new ModelRowViewModel(m, new AsyncCommand((_, ct) => this.RunAsync(ManageMethods.ModelsSetDefault, new JsonObject { ["id"] = id }, ct, reload: "models")));
        }));
        await this.LoadJobsAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<ModelJobInfo>> LoadJobsAsync(CancellationToken cancellationToken)
    {
        // Newest first (the model manager's order): the downloads of this session.
        var jobs = Items(await this.CallAsync(ManageMethods.ModelsJobs, null, cancellationToken), "jobs").Select(ModelJobInfo.Parse).Where(j => j.Kind == "pull").ToList();
        Replace(this.Jobs, jobs.Take(6).Select(j =>
        {
            string jid = j.Id;
            return new JobRowViewModel(j, new AsyncCommand((_, ct) => this.RunAsync(ManageMethods.ModelsCancel, new JsonObject { ["jobId"] = jid }, ct, reload: "models")));
        }));
        return jobs;
    }

    /// <summary>
    /// Download: the CLI's model manager runs it in the background; the job list shows its progress, polled once a
    /// second until that job ends (a new download, the page closing or VS shutting down stops the poll).
    /// </summary>
    private async Task PullAsync(string name, string target, CancellationToken cancellationToken)
    {
        if (name.Length == 0)
        {
            this.Say("Type a model name, for example qwen3:8b.", error: true);
            return;
        }

        string? jobId;
        try
        {
            var r = await this.CallAsync(ManageMethods.ModelsPull, new JsonObject { ["model"] = name, ["target"] = target }, cancellationToken);
            jobId = PullStarted.JobId(r);
            if (target == "ollama" && name == this.PullName.Trim())
            {
                this.PullName = string.Empty;
            }

            this.Say($"Downloading {name}…");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.Say(e.Message, error: true);
            return;
        }

        var poll = new CancellationTokenSource();
        if (Interlocked.Exchange(ref this.jobPoll, poll) is { } previous)
        {
            await previous.CancelAsync();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 7200 && !poll.IsCancellationRequested; i++)
                {
                    await Task.Delay(1000, poll.Token);
                    var jobs = await this.LoadJobsAsync(poll.Token);
                    var job = jobId is null ? jobs.FirstOrDefault(j => j.Model == name) : jobs.FirstOrDefault(j => j.Id == jobId);
                    if (job is null || !job.IsRunning)
                    {
                        if (this.Section == "models")
                        {
                            await this.LoadModelsAsync(poll.Token);
                        }

                        this.Say(DownloadOutcome(name, job), error: job?.Status == "error");
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // A new download started (it polls every job) or the page closed.
            }
            catch (Exception e)
            {
                this.Say(e.Message, error: true);
            }
        });
    }

    /// <summary>What a finished download says: ready, stopped or why it failed.</summary>
    internal static string DownloadOutcome(string name, ModelJobInfo? job) => job?.Status switch
    {
        "error" => $"{name}: {job.Error ?? job.Detail}",
        "cancelled" => $"{name}: download stopped.",
        _ => $"{name} is ready.",
    };

    private Task LoadGalleryAsync(CancellationToken cancellationToken) =>
        this.GalleryModels.Count == 0 ? this.SearchGalleryAsync(1, cancellationToken) : this.LoadJobsAsync(cancellationToken);

    /// <summary>Searches the chosen registry (page 1 replaces the results, later pages add to them).</summary>
    private async Task SearchGalleryAsync(int page, CancellationToken cancellationToken)
    {
        string source = this.GallerySource;
        this.GalleryStatus = "Searching…";
        try
        {
            var n = await this.CallAsync(ManageMethods.ModelsGallery, new JsonObject { ["source"] = source, ["q"] = this.GalleryQuery.Trim(), ["page"] = page }, cancellationToken);
            if (source != this.GallerySource)
            {
                return; // the source changed while this search ran; its own search shows the results
            }

            var result = GalleryPage.Parse(n);
            var rows = result.Models.Select(m => this.GalleryRow(source, m)).ToList();
            if (page == 1)
            {
                Replace(this.GalleryModels, rows);
            }
            else
            {
                lock (this.GalleryModels)
                {
                    this.GalleryModels.AddRange(rows);
                }
            }

            this.galleryPage = page;
            this.GalleryHasMore = result.HasMore;
            this.GalleryStatus = result.Error ?? (this.GalleryModels.Count == 0 ? "No models match." : $"{this.GalleryModels.Count} model{(this.GalleryModels.Count == 1 ? string.Empty : "s")}{(this.GalleryHasMore ? ", more below" : string.Empty)}.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.GalleryStatus = e.Message;
        }
    }

    private GalleryRowViewModel GalleryRow(string source, GalleryModel m)
    {
        GalleryRowViewModel? row = null;
        row = new GalleryRowViewModel(m, new AsyncCommand(async (_, ct) =>
        {
            if (row!.TagsShown)
            {
                row.TagsShown = false;
                return;
            }

            row.TagsShown = true;
            row.TagsText = "Loading versions…";
            try
            {
                var n = await this.CallAsync(ManageMethods.ModelsGalleryTags, new JsonObject { ["source"] = source, ["name"] = m.Name }, ct);
                var list = GalleryTagList.Parse(n);
                var tags = list.Tags;
                Replace(row.Tags, tags.Select(t => new GalleryTagRowViewModel(t, t.Installs.Select(i =>
                    new GalleryInstallViewModel($"Download for {i.RuntimeLabel}", $"Download {i.Ref} with {i.RuntimeLabel}", new AsyncCommand((_, ct2) => this.PullAsync(i.Ref, i.Target, ct2)))))));
                row.TagsText = list.Error ?? (tags.Count == 0 ? (m.Cloud ? "Cloud only: nothing to download." : "No downloadable versions.") : string.Empty);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                row.TagsText = e.Message;
            }
        }));
        return row;
    }

    private async Task LoadSettingsAsync(CancellationToken cancellationToken) => this.ApplySettings(AgentSettings.Parse(await this.CallAsync(ManageMethods.SettingsGet, null, cancellationToken)));

    private void ApplySettings(AgentSettings s)
    {
        this.current = s;
        this.syncing = true;
        try
        {
            this.DangerousAlwaysAsk = s.DangerousAlwaysAsk;
            this.MemoryEnabled = s.MemoryEnabled;
            this.TelemetryEnabled = s.TelemetryEnabled;
            this.MaxIterations = s.MaxIterations.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            this.syncing = false;
        }

        string? preset = ApprovalPresets.Match(s.Approvals);
        Replace(this.ApprovalPresetList, ApprovalPresets.All.Select(p =>
        {
            string pid = p.Id;
            string title = p.Title;
            return new ApprovalPresetViewModel(p.Title, p.Description, p.Id == preset, new AsyncCommand(async (_, ct) =>
            {
                // Only what differs, and never a level the organization locks or refuses (as VS Code applies a preset).
                bool ok = true;
                foreach (var (k, v) in ApprovalPresets.Changes(pid, this.current ?? s))
                {
                    ok &= await this.SetSettingAsync($"approvals.{k}", v, reload: false);
                }

                await this.LoadSectionAsync("approvals", ct);
                if (ok)
                {
                    this.Say($"Approvals: {title}.");
                }
            }));
        }));

        Replace(this.ApprovalKinds, ApprovalKindList.Select(a =>
        {
            string key = $"approvals.{a.Kind}";
            return new ApprovalKindViewModel(a.Label, a.Detail, s.Approvals[a.Kind], a.Kind == "terminal", s.LockReason(key), v => s.Refuses(key, v), v => this.SetSettingAsync(key, v));
        }));

        this.TelemetryLocked = s.LockReason("telemetry.enabled") is not null;
        this.ApprovalsLockNote = s.Locked.Count + s.DisabledOptions.Count == 0
            ? string.Empty
            : "Your organization's policy decides some of these: " + string.Join("; ", s.Locked.Select(kv => $"{kv.Key}: {kv.Value}").Concat(s.DisabledOptions.Select(kv => $"{kv.Key} cannot be {string.Join(" or ", kv.Value)}")));
        this.ApprovalsNote = "These levels are saved in your LocalPilot settings, shared with the CLI and VS Code. Inside Visual Studio every action still asks you (Allow / Block apply as Ask, Block stays refused), so nothing runs without the approval card.";
    }

    internal static readonly (string Kind, string Label, string Detail)[] ApprovalKindList =
    [
        ("terminal", "Terminal commands", "Builds, tests and other commands the agent runs"),
        ("write", "File edits", "Creating and changing files"),
        ("delete", "Deletes", "Removing files and folders"),
        ("network", "Network", "Web search and fetching pages"),
        ("mcp", "MCP tools", "Tools of your MCP servers"),
    ];

    /// <summary>Saves one setting; on failure shows why and puts the saved values back on the page.</summary>
    private async Task<bool> SetSettingAsync(string key, object value, bool reload = true)
    {
        try
        {
            var node = value switch { bool b => JsonValue.Create(b), int i => JsonValue.Create(i), _ => (JsonNode?)JsonValue.Create(value.ToString()) };
            var s = AgentSettings.Parse(await this.CallAsync(ManageMethods.SettingsSet, new JsonObject { ["key"] = key, ["value"] = node }, CancellationToken.None));
            this.Say($"Saved to {s.ConfigFile}.");
            if (reload)
            {
                this.ApplySettings(s);
            }

            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.Say(e.Message, error: true);
            try
            {
                await this.LoadSettingsAsync(CancellationToken.None);
            }
            catch (Exception again) when (again is not OperationCanceledException)
            {
                // The first error is the one to show.
            }

            return false;
        }
    }

    private async Task SaveMaxIterationsAsync(CancellationToken cancellationToken)
    {
        if (AgentSettings.ParseMaxIterations(this.MaxIterations) is not { } n)
        {
            this.Say($"Max steps is a whole number from {AgentSettings.MinIterations} to {AgentSettings.MaxIterationsLimit}.", error: true);
            return;
        }

        await this.SetSettingAsync("maxIterations", n);
    }

    private async Task LoadSkillsAsync(CancellationToken cancellationToken)
    {
        var overview = SkillsOverview.Parse(await this.CallAsync(ManageMethods.SkillsList, null, cancellationToken));
        var skills = overview.Skills;
        var agents = overview.Agents;
        this.SkillsSummary = overview.Summary;
        Replace(this.Skills, skills.Select(x =>
        {
            string name = x.Name;
            string? path = x.Path;
            return new SkillRowViewModel(
                x,
                new AsyncCommand((_, ct) => this.RunAsync(ManageMethods.SkillsSetEnabled, new JsonObject { ["name"] = name, ["enabled"] = x.Disabled }, ct, reload: "skills")),
                path is null ? null : new AsyncCommand((_, ct) => this.OpenPathAsync(path, ct)),
                x.Removable ? new AsyncCommand(async (_, ct) =>
                {
                    if (await this.service.ConfirmAsync($"Delete the skill {name}? Its folder is removed from disk.", ct))
                    {
                        await this.RunAsync(ManageMethods.SkillsRemove, new JsonObject { ["name"] = name }, ct, reload: "skills");
                    }
                }) : null);
        }));
        Replace(this.Subagents, agents.Select(a => new InfoRowViewModel(a.Name, $"{a.SourceLabel} · {a.Description}", null)));
    }

    private async Task LoadMcpAsync(CancellationToken cancellationToken)
    {
        var p = new JsonObject();
        if (this.service.WorkingDirectory is { } cwd)
        {
            p["cwd"] = cwd;
        }

        var n = await this.CallAsync(ManageMethods.McpList, p, cancellationToken);
        var list = Items(n, "servers").Select(McpServerInfo.Parse).ToList();
        if (McpProblems.Parse(n) is { Count: > 0 } problems)
        {
            this.Say($"Invalid MCP configuration: {string.Join(" · ", problems)}", error: true);
        }

        bool canSignIn = this.service.SupportsAgentMethod(ManageMethods.McpAuth);
        var rows = new List<McpRowViewModel>();
        foreach (var s in list)
        {
            string name = s.Name;
            rows.Add(new McpRowViewModel(
                s,
                canSignIn && s.Remote && s.Enabled ? new AsyncCommand(async (_, ct) =>
                {
                    this.Say($"Signing in to {name}: finish in your browser…");
                    await this.RunAsync(ManageMethods.McpAuth, this.WithCwd(new JsonObject { ["name"] = name }), ct);
                }) : null,
                new AsyncCommand((_, ct) => this.RunAsync(ManageMethods.McpSetEnabled, this.WithCwd(new JsonObject { ["name"] = name, ["enabled"] = !s.Enabled }), ct)),
                new AsyncCommand(async (_, ct) =>
                {
                    if (await this.service.ConfirmAsync($"Remove the MCP server {name} from {s.File ?? s.Source}?", ct))
                    {
                        await this.RunAsync(ManageMethods.McpRemove, this.WithCwd(new JsonObject { ["name"] = name, ["scope"] = s.Source == "project" ? "project" : "user" }), ct);
                    }
                })));
        }

        Replace(this.McpServers, rows);
    }

    private JsonObject WithCwd(JsonObject p)
    {
        if (this.service.WorkingDirectory is { } cwd)
        {
            p["cwd"] = cwd;
        }

        return p;
    }

    private async Task AddMcpAsync(CancellationToken cancellationToken)
    {
        string name = this.McpName.Trim();
        string target = this.McpTarget.Trim();
        if (name.Length == 0 || target.Length == 0)
        {
            this.Say("Enter a name and a command line or URL.", error: true);
            return;
        }

        await this.RunAsync(ManageMethods.McpAdd, this.WithCwd(new JsonObject { ["name"] = name, ["target"] = target, ["scope"] = this.McpProject ? "project" : "user" }), cancellationToken, reload: "mcp");
        if (!this.MessageIsError)
        {
            this.McpName = string.Empty;
            this.McpTarget = string.Empty;
        }
    }

    private async Task LoadSecretsAsync(CancellationToken cancellationToken)
    {
        var n = await this.CallAsync(ManageMethods.SecretsList, null, cancellationToken);
        bool locked = n?["locked"] is JsonValue v && v.TryGetValue(out bool b) && b;
        this.StoreText = locked
            ? $"The secret store is locked: {n?["error"]}"
            : $"{n?["count"]} secret(s) in {n?["file"]} · {n?["cipher"]}, unlocked by {n?["unlockedBy"]}. Values are never shown.";
        var rows = new List<SecretRowViewModel>();
        foreach (var s in Items(n, "secrets").Select(SecretInfo.Parse))
        {
            string name = s.Name;
            SecretRowViewModel? row = null;
            row = new SecretRowViewModel(
                s,
                new AsyncCommand(async (_, ct) =>
                {
                    string value = row!.ReplaceInput.Trim();
                    row.ReplaceInput = string.Empty;
                    if (value.Length == 0)
                    {
                        this.Say("Type or paste the new value first.", error: true);
                        return;
                    }

                    await this.RunAsync(ManageMethods.SecretsSet, new JsonObject { ["name"] = name, ["value"] = value }, ct, reload: "secrets");
                }),
                new AsyncCommand(async (_, ct) =>
                {
                    string users = s.UsedBy.Count > 0 ? $" It is used by {string.Join(", ", s.UsedBy)}." : string.Empty;
                    if (await this.service.ConfirmAsync($"Delete the secret {name}?{users}", ct))
                    {
                        await this.RunAsync(ManageMethods.SecretsDelete, new JsonObject { ["name"] = name }, ct, reload: "secrets");
                    }
                }));
            rows.Add(row);
        }

        Replace(this.Secrets, rows);
    }

    private async Task AddSecretAsync(CancellationToken cancellationToken)
    {
        string name = this.NewSecretName.Trim();
        string value = this.NewSecretValue.Trim();
        this.NewSecretValue = string.Empty;
        if (name.Length == 0 || value.Length == 0)
        {
            this.Say("Enter a name and a value.", error: true);
            return;
        }

        this.NewSecretName = string.Empty;
        await this.RunAsync(ManageMethods.SecretsSet, new JsonObject { ["name"] = name, ["value"] = value }, cancellationToken, reload: "secrets");
    }

    private async Task LoadMemoryAsync(CancellationToken cancellationToken)
    {
        var n = await this.CallAsync(ManageMethods.MemoryList, null, cancellationToken);
        Replace(this.InstructionFiles, Items(n, "instructionFiles").Select(InstructionFileInfo.Parse).Select(f =>
        {
            string? path = f.Path;
            return new InfoRowViewModel(f.Label, f.Scope, path is null ? null : new AsyncCommand((_, ct) => this.OpenPathAsync(path, ct)));
        }));
        Replace(this.Notes, Items(n, "notes").Select(MemoryNoteInfo.Parse).Select(note =>
        {
            string name = note.Name;
            string scope = note.Scope;
            string? path = note.Path;
            return new MemoryRowViewModel(
                note,
                path is null ? null : new AsyncCommand((_, ct) => this.OpenPathAsync(path, ct)),
                new AsyncCommand(async (_, ct) =>
                {
                    if (await this.service.ConfirmAsync($"Delete the memory note {name}?", ct))
                    {
                        await this.RunAsync(ManageMethods.MemoryDelete, new JsonObject { ["name"] = name, ["scope"] = scope }, ct, reload: "memory");
                    }
                }));
        }));
    }

    /// <summary>Writes a note (a new one, or replaces the one with that name); then it opens in the editor for more edits.</summary>
    private async Task SaveNoteAsync(CancellationToken cancellationToken)
    {
        string name = this.NoteName.Trim();
        if (name.Length == 0 || this.NoteText.Trim().Length == 0)
        {
            this.Say("Enter a name and the note's text.", error: true);
            return;
        }

        if (!this.service.SupportsAgentMethod(ManageMethods.MemorySave))
        {
            this.Say("This LocalPilot version cannot write notes yet. Update the extension.", error: true);
            return;
        }

        try
        {
            var r = await this.CallAsync(ManageMethods.MemorySave, new JsonObject { ["name"] = name, ["content"] = this.NoteText, ["scope"] = this.NoteGlobal ? "global" : "project" }, cancellationToken);
            this.Say(ManageResult.Parse(r).Message);
            this.NoteName = string.Empty;
            this.NoteText = string.Empty;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.Say(e.Message, error: true);
            return;
        }

        await this.LoadSectionAsync("memory", cancellationToken);
    }

    private async Task LoadAdvancedAsync(CancellationToken cancellationToken)
    {
        var env = AgentEnvironment.Parse(await this.CallAsync(ManageMethods.Info, null, cancellationToken));
        var rows = new List<InfoRowViewModel>
        {
            new("LocalPilot", env.Version, null),
            new("Node.js", $"{env.Node} (set its path in Tools > Options > LocalPilot)", null),
            new("Agent", env.Cli, null),
            new("Settings file", env.ConfigFile, new AsyncCommand((_, ct) => this.service.OpenLocalPilotSettingsAsync(ct))),
            new("MCP servers file", env.McpUserFile, new AsyncCommand((_, ct) => this.OpenPathAsync(env.McpUserFile, ct))),
            new("Log file", env.LogFile, new AsyncCommand((_, ct) => this.OpenPathAsync(env.LogFile, ct))),
            new("Secret store", env.SecretsFile, null),
        };
        if (env.Managed)
        {
            rows.Add(new InfoRowViewModel("Organization policy", "Some settings are set by your organization and cannot be changed here.", null));
        }

        Replace(this.Environment, rows);
    }
}

[DataContract]
internal sealed class SettingsSectionViewModel : NotifyPropertyChangedObject
{
    private bool isSelected;

    public SettingsSectionViewModel(string id, string title, string icon, IAsyncCommand select)
    {
        this.Id = id;
        this.Title = title;
        this.Icon = icon;
        this.SelectCommand = select;
    }

    public string Id { get; }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string Icon { get; }

    [DataMember]
    public bool IsSelected
    {
        get => this.isSelected;
        set => this.SetProperty(ref this.isSelected, value);
    }

    [DataMember]
    public IAsyncCommand SelectCommand { get; }
}

/// <summary>A label and value row, optionally with an Open action.</summary>
[DataContract]
internal sealed class InfoRowViewModel
{
    public InfoRowViewModel(string label, string value, IAsyncCommand? open)
    {
        this.Label = label;
        this.Value = value;
        this.OpenCommand = open;
        this.CanOpen = open is not null;
    }

    [DataMember]
    public string Label { get; }

    [DataMember]
    public string Value { get; }

    [DataMember]
    public bool CanOpen { get; }

    [DataMember]
    public IAsyncCommand? OpenCommand { get; }
}

[DataContract]
internal sealed class ProviderRowViewModel : NotifyPropertyChangedObject
{
    private string keyInput = string.Empty;

    public ProviderRowViewModel(ProviderInfo p, IAsyncCommand test, IAsyncCommand toggle, IAsyncCommand setKey, IAsyncCommand removeKey, IAsyncCommand remove)
    {
        this.Name = p.Name;
        this.Detail = $"{p.Id} · {p.Type} · {p.BaseUrl}{(p.Cloud ? " · cloud" : string.Empty)}";
        this.Status = p.StatusText;
        this.KeyText = p.KeyText;
        this.Icon = !p.Enabled ? "KnownMonikers.StatusNotStarted" : p.Reachable == true && (p.KeySource == "none" || p.KeyOk) ? "KnownMonikers.StatusOK" : "KnownMonikers.StatusError";
        this.Enabled = p.Enabled;
        this.ToggleLabel = p.Enabled ? "Disable" : "Enable";
        this.CanChange = !p.Managed;
        this.HasKey = p.KeySource == "keychain";
        this.TestCommand = test;
        this.ToggleCommand = toggle;
        this.SetKeyCommand = setKey;
        this.RemoveKeyCommand = removeKey;
        this.RemoveCommand = remove;
        this.AutomationName = $"{this.Name}: {this.Status}";
    }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public string Status { get; }

    [DataMember]
    public string KeyText { get; }

    [DataMember]
    public string Icon { get; }

    [DataMember]
    public bool Enabled { get; }

    [DataMember]
    public string ToggleLabel { get; }

    /// <summary>Not an organization provider (those cannot be disabled or removed).</summary>
    [DataMember]
    public bool CanChange { get; }

    [DataMember]
    public bool HasKey { get; }

    [DataMember]
    public string AutomationName { get; }

    /// <summary>A new key being typed (sent once to the agent's secret store, then cleared).</summary>
    [DataMember]
    public string KeyInput
    {
        get => this.keyInput;
        set
        {
            if (this.SetProperty(ref this.keyInput, value ?? string.Empty))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.KeyMask));
            }
        }
    }

    [DataMember]
    public string KeyMask => SettingsViewModel.Mask(this.keyInput);

    [DataMember]
    public IAsyncCommand TestCommand { get; }

    [DataMember]
    public IAsyncCommand ToggleCommand { get; }

    [DataMember]
    public IAsyncCommand SetKeyCommand { get; }

    [DataMember]
    public IAsyncCommand RemoveKeyCommand { get; }

    [DataMember]
    public IAsyncCommand RemoveCommand { get; }
}

[DataContract]
internal sealed class PresetChoiceViewModel
{
    public PresetChoiceViewModel(string key, string label)
    {
        this.Key = key;
        this.Label = label;
    }

    [DataMember]
    public string Key { get; }

    [DataMember]
    public string Label { get; }
}

[DataContract]
internal sealed class ModelRowViewModel
{
    public ModelRowViewModel(ModelEntry m, IAsyncCommand setDefault)
    {
        this.Name = m.Name;
        this.Id = m.Id;
        this.Detail = $"{m.ProviderId}{(m.Remote ? " · cloud" : " · local")}";
        this.IsDefault = m.IsDefault;
        this.SetDefaultCommand = setDefault;
    }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Id { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public bool IsDefault { get; }

    [DataMember]
    public IAsyncCommand SetDefaultCommand { get; }
}

[DataContract]
internal sealed class JobRowViewModel
{
    public JobRowViewModel(ModelJobInfo j, IAsyncCommand cancel)
    {
        this.Model = j.Model;
        this.Detail = j.Error ?? j.Detail;
        this.Percent = Math.Max(0, j.Percent);
        this.IsIndeterminate = j.Percent < 0 && j.IsRunning;
        this.IsRunning = j.IsRunning;
        this.Failed = j.Status == "error";
        this.CancelCommand = cancel;
    }

    [DataMember]
    public string Model { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public int Percent { get; }

    [DataMember]
    public bool IsIndeterminate { get; }

    [DataMember]
    public bool IsRunning { get; }

    [DataMember]
    public bool Failed { get; }

    [DataMember]
    public IAsyncCommand CancelCommand { get; }
}

[DataContract]
internal sealed class ApprovalPresetViewModel
{
    public ApprovalPresetViewModel(string title, string description, bool isCurrent, IAsyncCommand apply)
    {
        this.Title = title;
        this.Description = description;
        this.IsCurrent = isCurrent;
        this.ApplyCommand = apply;
    }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string Description { get; }

    [DataMember]
    public bool IsCurrent { get; }

    [DataMember]
    public IAsyncCommand ApplyCommand { get; }
}

/// <summary>One approval kind with its level picker (Ask / Allow / Block, plus Safe for terminal commands).</summary>
[DataContract]
internal sealed class ApprovalKindViewModel : NotifyPropertyChangedObject
{
    private readonly Func<string, Task<bool>> save;
    private string level;

    public ApprovalKindViewModel(string label, string detail, string level, bool terminal, string? lockReason, Func<string, bool> refused, Func<string, Task<bool>> save)
    {
        this.Label = label;
        this.Detail = detail;
        this.level = level;
        this.save = save;
        this.CanChange = lockReason is null;
        this.LockReason = lockReason;
        foreach (var (key, text) in LevelChoices(terminal))
        {
            // A level the organization refuses is not offered (the current value stays listed, so it shows).
            if (!refused(key) || key == level)
            {
                this.Levels.Add(new PresetChoiceViewModel(key, text));
            }
        }
    }

    internal static IEnumerable<(string Key, string Text)> LevelChoices(bool terminal)
    {
        yield return ("ask", "Ask");
        if (terminal)
        {
            yield return ("safe", "Allow safe commands");
        }

        yield return ("always", "Allow");
        yield return ("never", "Block");
    }

    [DataMember]
    public string Label { get; }

    [DataMember]
    public string Detail { get; }

    /// <summary>Not locked by the organization's policy.</summary>
    [DataMember]
    public bool CanChange { get; }

    /// <summary>Why the organization locks it (the picker's tooltip), or null.</summary>
    [DataMember]
    public string? LockReason { get; }

    [DataMember]
    public ObservableList<PresetChoiceViewModel> Levels { get; } = new();

    [DataMember]
    public string Level
    {
        get => this.level;
        set
        {
            if (this.CanChange && this.SetProperty(ref this.level, value) && !string.IsNullOrEmpty(value))
            {
                _ = this.save(value);
            }
        }
    }
}

[DataContract]
internal sealed class McpRowViewModel
{
    public McpRowViewModel(McpServerInfo s, IAsyncCommand? signIn, IAsyncCommand toggle, IAsyncCommand remove)
    {
        this.SignInCommand = signIn;
        this.CanSignIn = signIn is not null;
        this.Name = s.Name;
        this.Detail = $"{s.Transport} · {s.Target}";
        this.Source = s.Source switch { "user" => "Your servers file", "project" => "This project (.mcp.json)", "managed" => "Organization policy", "settings" => "VS Code setting", "plugin" => "Plugin", _ => s.Source };
        this.Enabled = s.Enabled;
        this.ToggleLabel = s.Enabled ? "Disable" : "Enable";
        this.Editable = s.Editable;
        this.Icon = s.Enabled ? "KnownMonikers.StatusOK" : "KnownMonikers.StatusNotStarted";
        this.ToggleCommand = toggle;
        this.RemoveCommand = remove;
    }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public string Source { get; }

    [DataMember]
    public bool Enabled { get; }

    [DataMember]
    public string ToggleLabel { get; }

    [DataMember]
    public bool Editable { get; }

    [DataMember]
    public string Icon { get; }

    [DataMember]
    public IAsyncCommand ToggleCommand { get; }

    [DataMember]
    public IAsyncCommand RemoveCommand { get; }

    /// <summary>A remote server: sign in (OAuth in the browser).</summary>
    [DataMember]
    public bool CanSignIn { get; }

    [DataMember]
    public IAsyncCommand? SignInCommand { get; }
}

[DataContract]
internal sealed class SecretRowViewModel : NotifyPropertyChangedObject
{
    private string replaceInput = string.Empty;

    public SecretRowViewModel(SecretInfo s, IAsyncCommand replace, IAsyncCommand delete)
    {
        this.Name = s.Name;
        this.UsedBy = s.UsedBy.Count > 0 ? $"Used by {string.Join(", ", s.UsedBy)}" : "Not used";
        this.Changed = $"Changed {s.Updated.LocalDateTime.ToString("g", CultureInfo.CurrentCulture)}{(s.LastUsed is { } u ? $" · used {u.LocalDateTime.ToString("g", CultureInfo.CurrentCulture)}" : string.Empty)}";
        this.ReplaceCommand = replace;
        this.DeleteCommand = delete;
    }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string UsedBy { get; }

    [DataMember]
    public string Changed { get; }

    [DataMember]
    public string ReplaceInput
    {
        get => this.replaceInput;
        set
        {
            if (this.SetProperty(ref this.replaceInput, value ?? string.Empty))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.ReplaceMask));
            }
        }
    }

    [DataMember]
    public string ReplaceMask => SettingsViewModel.Mask(this.replaceInput);

    [DataMember]
    public IAsyncCommand ReplaceCommand { get; }

    [DataMember]
    public IAsyncCommand DeleteCommand { get; }
}

[DataContract]
internal sealed class MemoryRowViewModel
{
    public MemoryRowViewModel(MemoryNoteInfo n, IAsyncCommand? open, IAsyncCommand delete)
    {
        this.Name = n.Name;
        this.Detail = $"{(n.Scope == "global" ? "Every project" : "This project")} · {n.Summary}";
        this.OpenCommand = open;
        this.CanOpen = open is not null;
        this.DeleteCommand = delete;
    }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public bool CanOpen { get; }

    [DataMember]
    public IAsyncCommand? OpenCommand { get; }

    [DataMember]
    public IAsyncCommand DeleteCommand { get; }
}

/// <summary>A gallery model; its versions load when the row is expanded.</summary>
[DataContract]
internal sealed class GalleryRowViewModel : NotifyPropertyChangedObject
{
    private bool tagsShown;
    private string tagsText = string.Empty;

    public GalleryRowViewModel(GalleryModel m, IAsyncCommand showTags)
    {
        this.Name = m.Name;
        this.Description = m.Description;
        this.Facts = m.Facts;
        this.ShowTagsCommand = showTags;
    }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Description { get; }

    [DataMember]
    public string Facts { get; }

    [DataMember]
    public bool TagsShown
    {
        get => this.tagsShown;
        set
        {
            if (this.SetProperty(ref this.tagsShown, value))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.ToggleLabel));
            }
        }
    }

    [DataMember]
    public string ToggleLabel => this.tagsShown ? "Hide versions" : "Versions";

    /// <summary>"Loading versions…", an error, or empty when the versions are listed.</summary>
    [DataMember]
    public string TagsText
    {
        get => this.tagsText;
        set => this.SetProperty(ref this.tagsText, value);
    }

    [DataMember]
    public ObservableList<GalleryTagRowViewModel> Tags { get; } = new();

    [DataMember]
    public IAsyncCommand ShowTagsCommand { get; }
}

[DataContract]
internal sealed class GalleryTagRowViewModel
{
    public GalleryTagRowViewModel(GalleryTag t, IEnumerable<GalleryInstallViewModel> installs)
    {
        this.Tag = t.Tag;
        this.Facts = t.Facts;
        this.Installs.AddRange(installs);
    }

    [DataMember]
    public string Tag { get; }

    [DataMember]
    public string Facts { get; }

    [DataMember]
    public ObservableList<GalleryInstallViewModel> Installs { get; } = new();
}

[DataContract]
internal sealed class GalleryInstallViewModel
{
    public GalleryInstallViewModel(string label, string automationName, IAsyncCommand download)
    {
        this.Label = label;
        this.AutomationName = automationName;
        this.DownloadCommand = download;
    }

    [DataMember]
    public string Label { get; }

    [DataMember]
    public string AutomationName { get; }

    [DataMember]
    public IAsyncCommand DownloadCommand { get; }
}

[DataContract]
internal sealed class SkillRowViewModel
{
    public SkillRowViewModel(SkillInfo s, IAsyncCommand toggle, IAsyncCommand? open, IAsyncCommand? remove)
    {
        this.Name = s.Name;
        this.Description = s.Description;
        this.Detail = $"{s.SourceLabel}{(s.Disabled ? " · disabled" : string.Empty)}{(s.AlwaysEnabled ? " · always on (organization)" : string.Empty)}";
        this.Icon = s.Disabled ? "KnownMonikers.StatusNotStarted" : "KnownMonikers.StatusOK";
        this.ToggleLabel = s.Disabled ? "Enable" : "Disable";
        this.CanToggle = s.Disabled || !s.AlwaysEnabled;
        this.ToggleCommand = toggle;
        this.OpenCommand = open;
        this.CanOpen = open is not null;
        this.RemoveCommand = remove;
        this.CanRemove = remove is not null;
    }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Description { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public string Icon { get; }

    [DataMember]
    public string ToggleLabel { get; }

    [DataMember]
    public bool CanToggle { get; }

    [DataMember]
    public IAsyncCommand ToggleCommand { get; }

    [DataMember]
    public bool CanOpen { get; }

    [DataMember]
    public IAsyncCommand? OpenCommand { get; }

    [DataMember]
    public bool CanRemove { get; }

    [DataMember]
    public IAsyncCommand? RemoveCommand { get; }
}
