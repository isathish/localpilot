using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using System.Windows.Input;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Management;
using LocalPilot.Ssms.Chat;
using Microsoft.VisualStudio.Threading;

namespace LocalPilot.Ssms.Settings;

/// <summary>
/// The LocalPilot Settings page in SSMS: the sections of VS Code's and Visual Studio's Settings page, each backed by the
/// agent's <c>_localpilot/…</c> management methods (the CLI's own providers, models, settings, MCP, secrets and memory
/// commands), parsed by LocalPilot.Acp.Management. It uses the chat's agent (one process). Secret values only travel to
/// the agent; nothing returned ever contains one. Everything here runs on the UI thread.
/// </summary>
public sealed class SettingsPaneViewModel : Observable
{
    private readonly JoinableTaskFactory jtf;
    private readonly ChatPaneViewModel chat;
    private readonly IChatHostServices services;
    private string section = "dashboard";
    private string message = string.Empty;
    private bool messageIsError;
    private bool available;
    private string unavailableText = "Starting LocalPilot…";
    private int loads;
    private string selectedPresetKey = string.Empty;
    private string addUrl = string.Empty;
    private string pullName = string.Empty;
    private string maxIterations = string.Empty;
    private bool dangerousAlwaysAsk = true;
    private bool memoryEnabled = true;
    private bool telemetryEnabled = true;
    private bool telemetryLocked;
    private string mcpName = string.Empty;
    private string mcpTarget = string.Empty;
    private bool mcpProject;
    private string newSecretName = string.Empty;
    private string storeText = string.Empty;
    private string dashSummary = string.Empty;
    private string dashTokens = string.Empty;
    private string dashCost = string.Empty;
    private string dashTools = string.Empty;
    private string approvalsLockNote = string.Empty;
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
    private AgentSettings? current;
    private CancellationTokenSource? jobPoll;

    public SettingsPaneViewModel(JoinableTaskFactory jtf, ChatPaneViewModel chat, IChatHostServices services)
    {
        this.jtf = jtf;
        this.chat = chat;
        this.services = services;
        foreach (var s in SettingsText.Sections)
        {
            this.Sections.Add(new SectionViewModel(s));
        }

        foreach (var (key, label) in SettingsText.GallerySources)
        {
            this.GallerySources.Add(new ChoiceItem(key, label));
        }

        this.Sections[0].IsSelected = true;
        this.RefreshCommand = this.Command(() => this.LoadAsync());
        this.RestartCommand = this.Command(async () =>
        {
            await this.chat.RestartAsync();
            await this.jtf.SwitchToMainThreadAsync();
            await this.LoadAsync();
        });
        this.AddProviderCommand = this.Command<PasswordBox>(this.AddProviderAsync);
        this.PullCommand = this.Command(() => this.PullAsync(this.PullName.Trim(), "ollama"));
        this.StartOllamaCommand = this.Command(() => this.RunAsync(ManageMethods.ModelsStartOllama, null, reload: "models"));
        this.SearchGalleryCommand = this.Command(() => this.SearchGalleryAsync(1));
        this.MoreGalleryCommand = this.Command(() => this.SearchGalleryAsync(this.galleryPage + 1));
        this.SaveMaxIterationsCommand = this.Command(this.SaveMaxIterationsAsync);
        this.AddMcpCommand = this.Command(this.AddMcpAsync);
        this.AddSecretCommand = this.Command<PasswordBox>(this.AddSecretAsync);
        this.SaveNoteCommand = this.Command(this.SaveNoteAsync);
        this.OpenConfigCommand = this.Command(this.OpenConfigAsync);
        this.OpenOptionsCommand = new RelayCommand(_ => this.OptionsRequested?.Invoke());
    }

    /// <summary>"Tools > Options > LocalPilot" (the package opens the options page).</summary>
    public event Action? OptionsRequested;

    public ObservableCollection<SectionViewModel> Sections { get; } = new();

    public string Section
    {
        get => this.section;
        private set
        {
            if (this.Set(ref this.section, value))
            {
                this.Raise(nameof(this.SectionTitle));
            }
        }
    }

    public string SectionTitle => SettingsText.Sections.FirstOrDefault(s => s.Id == this.section)?.Title ?? string.Empty;

    /// <summary>The section list's selection (a ListBox): selecting one loads it.</summary>
    public SectionViewModel? SelectedSection
    {
        get => this.Sections.FirstOrDefault(s => s.IsSelected);
        set
        {
            if (value is not null && value.Id != this.Section)
            {
                this.ShowSection(value.Id);
            }
        }
    }

    /// <summary>The last action's outcome (what the CLI command said).</summary>
    public string Message
    {
        get => this.message;
        private set
        {
            if (this.Set(ref this.message, value))
            {
                this.Raise(nameof(this.HasMessage));
            }
        }
    }

    public bool HasMessage => this.message.Length > 0;

    public bool MessageIsError { get => this.messageIsError; private set => this.Set(ref this.messageIsError, value); }

    /// <summary>The agent runs and serves the settings methods.</summary>
    public bool Available { get => this.available; private set => this.Set(ref this.available, value); }

    public string UnavailableText { get => this.unavailableText; private set => this.Set(ref this.unavailableText, value); }

    public bool Loading => this.loads > 0;

    // Dashboard.
    public string DashSummary { get => this.dashSummary; private set => this.Set(ref this.dashSummary, value); }

    public string DashTokens { get => this.dashTokens; private set => this.Set(ref this.dashTokens, value); }

    public string DashCost { get => this.dashCost; private set => this.Set(ref this.dashCost, value); }

    public string DashTools { get => this.dashTools; private set => this.Set(ref this.dashTools, value); }

    public ObservableCollection<InfoRowViewModel> DashModels { get; } = new();

    // Providers.
    public ObservableCollection<ProviderRowViewModel> Providers { get; } = new();

    public ObservableCollection<ChoiceItem> Presets { get; } = new();

    public string SelectedPresetKey { get => this.selectedPresetKey; set => this.Set(ref this.selectedPresetKey, value ?? string.Empty); }

    public string AddUrl { get => this.addUrl; set => this.Set(ref this.addUrl, value ?? string.Empty); }

    // Models.
    public ObservableCollection<ModelRowViewModel> Models { get; } = new();

    public ObservableCollection<JobRowViewModel> Jobs { get; } = new();

    public string PullName { get => this.pullName; set => this.Set(ref this.pullName, value ?? string.Empty); }

    // Model gallery.
    public ObservableCollection<ChoiceItem> GallerySources { get; } = new();

    public string GallerySource
    {
        get => this.gallerySource;
        set
        {
            if (this.Set(ref this.gallerySource, string.IsNullOrEmpty(value) ? "ollama" : value) && this.Section == "gallery")
            {
                this.Run(() => this.SearchGalleryAsync(1));
            }
        }
    }

    public string GalleryQuery { get => this.galleryQuery; set => this.Set(ref this.galleryQuery, value ?? string.Empty); }

    public string GalleryStatus { get => this.galleryStatus; private set => this.Set(ref this.galleryStatus, value); }

    public bool GalleryHasMore { get => this.galleryHasMore; private set => this.Set(ref this.galleryHasMore, value); }

    public ObservableCollection<GalleryRowViewModel> GalleryModels { get; } = new();

    // Agent & approvals.
    public ObservableCollection<ApprovalPresetViewModel> ApprovalPresetList { get; } = new();

    public ObservableCollection<ApprovalKindViewModel> ApprovalKinds { get; } = new();

    public string ApprovalsLockNote
    {
        get => this.approvalsLockNote;
        private set
        {
            if (this.Set(ref this.approvalsLockNote, value))
            {
                this.Raise(nameof(this.HasLockNote));
            }
        }
    }

    public bool HasLockNote => this.approvalsLockNote.Length > 0;

    public string MaxIterations { get => this.maxIterations; set => this.Set(ref this.maxIterations, value ?? string.Empty); }

    public bool DangerousAlwaysAsk
    {
        get => this.dangerousAlwaysAsk;
        set
        {
            if (this.Set(ref this.dangerousAlwaysAsk, value) && !this.syncing)
            {
                this.Run(() => this.SetSettingAsync("approvals.dangerousAlwaysAsk", value));
            }
        }
    }

    public bool MemoryEnabled
    {
        get => this.memoryEnabled;
        set
        {
            if (this.Set(ref this.memoryEnabled, value) && !this.syncing)
            {
                this.Run(() => this.SetSettingAsync(ManageMethods.MemoryEnabledKey, value));
            }
        }
    }

    public bool TelemetryEnabled
    {
        get => this.telemetryEnabled;
        set
        {
            if (this.Set(ref this.telemetryEnabled, value) && !this.syncing)
            {
                this.Run(() => this.SetSettingAsync("telemetry.enabled", value));
            }
        }
    }

    public bool TelemetryLocked
    {
        get => this.telemetryLocked;
        private set
        {
            if (this.Set(ref this.telemetryLocked, value))
            {
                this.Raise(nameof(this.TelemetryChangeable));
            }
        }
    }

    public bool TelemetryChangeable => !this.telemetryLocked;

    // Skills & subagents.
    public string SkillsSummary { get => this.skillsSummary; private set => this.Set(ref this.skillsSummary, value); }

    public ObservableCollection<SkillRowViewModel> Skills { get; } = new();

    public ObservableCollection<InfoRowViewModel> Subagents { get; } = new();

    // MCP servers.
    public ObservableCollection<McpRowViewModel> McpServers { get; } = new();

    public string McpName { get => this.mcpName; set => this.Set(ref this.mcpName, value ?? string.Empty); }

    public string McpTarget { get => this.mcpTarget; set => this.Set(ref this.mcpTarget, value ?? string.Empty); }

    public bool McpProject { get => this.mcpProject; set => this.Set(ref this.mcpProject, value); }

    // Secrets.
    public string StoreText { get => this.storeText; private set => this.Set(ref this.storeText, value); }

    public ObservableCollection<SecretRowViewModel> Secrets { get; } = new();

    public string NewSecretName { get => this.newSecretName; set => this.Set(ref this.newSecretName, value ?? string.Empty); }

    // Memory & history.
    public ObservableCollection<InfoRowViewModel> InstructionFiles { get; } = new();

    public ObservableCollection<MemoryRowViewModel> Notes { get; } = new();

    public string NoteName { get => this.noteName; set => this.Set(ref this.noteName, value ?? string.Empty); }

    public string NoteText { get => this.noteText; set => this.Set(ref this.noteText, value ?? string.Empty); }

    public bool NoteGlobal { get => this.noteGlobal; set => this.Set(ref this.noteGlobal, value); }

    // Advanced.
    public ObservableCollection<InfoRowViewModel> Environment { get; } = new();

    public ICommand RefreshCommand { get; }

    public ICommand RestartCommand { get; }

    public ICommand AddProviderCommand { get; }

    public ICommand PullCommand { get; }

    public ICommand StartOllamaCommand { get; }

    public ICommand SearchGalleryCommand { get; }

    public ICommand MoreGalleryCommand { get; }

    public ICommand SaveMaxIterationsCommand { get; }

    public ICommand AddMcpCommand { get; }

    public ICommand AddSecretCommand { get; }

    public ICommand SaveNoteCommand { get; }

    public ICommand OpenConfigCommand { get; }

    public ICommand OpenOptionsCommand { get; }

    private AgentHost Host => this.chat.Host;

    /// <summary>Shows a section (from the list, or the chat's "Open settings").</summary>
    public void ShowSection(string id)
    {
        if (SettingsText.Sections.All(s => s.Id != id))
        {
            return;
        }

        this.Section = id;
        foreach (var s in this.Sections)
        {
            s.IsSelected = s.Id == id;
        }

        this.Raise(nameof(this.SelectedSection));
        this.Message = string.Empty;
        this.Run(() => this.LoadSectionAsync(id));
    }

    /// <summary>The page opened (or Refresh): starts the agent if needed and loads the current section.</summary>
    public void Load() => this.Run(() => this.LoadAsync());

    /// <summary>The page became visible: loads it unless it already shows a section (or is loading one).</summary>
    public void LoadIfNeeded()
    {
        if (!this.Available && this.loads == 0)
        {
            this.Load();
        }
    }

    private async Task LoadAsync()
    {
        if (await this.CheckAvailableAsync())
        {
            await this.LoadSectionAsync(this.Section);
        }
    }

    private async Task<bool> CheckAvailableAsync()
    {
        if (this.Host.Status != AgentStatus.Ready)
        {
            this.UnavailableText = "Starting LocalPilot…";
            try
            {
                await this.chat.StartAgentAsync();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                this.services.Log($"Settings: start failed: {e.Message}");
            }

            await this.jtf.SwitchToMainThreadAsync();
        }

        if (this.Host.Status != AgentStatus.Ready)
        {
            this.Available = false;
            this.UnavailableText = "LocalPilot is not running. Restart it, or open the chat to see what is wrong.";
            return false;
        }

        if (!ManageMethods.Required.All(this.Host.Supports))
        {
            this.Available = false;
            this.UnavailableText = "This LocalPilot version has no settings methods. Update the extension, or edit the settings file directly.";
            return false;
        }

        this.Available = true;
        return true;
    }

    private async Task LoadSectionAsync(string id)
    {
        if (!this.Available && !await this.CheckAvailableAsync())
        {
            return;
        }

        if (SettingsText.SectionMethod(id) is { } needed && !this.Host.Supports(needed))
        {
            this.Say("This LocalPilot version does not have this section yet. Update the extension.", error: true);
            return;
        }

        this.loads++;
        this.Raise(nameof(this.Loading));
        try
        {
            switch (id)
            {
                case "dashboard": await this.LoadDashboardAsync(); break;
                case "providers": await this.LoadProvidersAsync(); break;
                case "models": await this.LoadModelsAsync(); break;
                case "gallery": await this.LoadGalleryAsync(); break;
                case "approvals": await this.LoadSettingsAsync(); break;
                case "skills": await this.LoadSkillsAsync(); break;
                case "mcp": await this.LoadMcpAsync(); break;
                case "secrets": await this.LoadSecretsAsync(); break;
                case "memory": await this.LoadMemoryAsync(); break;
                case "advanced": await this.LoadAdvancedAsync(); break;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.Say(e.Message, error: true);
        }
        finally
        {
            this.loads--;
            this.Raise(nameof(this.Loading));
        }
    }

    private void Say(string text, bool error = false)
    {
        this.Message = text;
        this.MessageIsError = error;
    }

    /// <summary>Calls a management method; the caller continues on the UI thread, whether the call succeeded or threw.</summary>
    private async Task<JsonNode?> CallAsync(string method, JsonObject? p)
    {
        try
        {
            return await this.Host.CallExtensionAsync(method, p).ConfigureAwait(false);
        }
        finally
        {
            await this.jtf.SwitchToMainThreadAsync();
        }
    }

    /// <summary>Runs a management action, shows what it said and reloads the section.</summary>
    private async Task RunAsync(string method, JsonObject? p, string? reload = null)
    {
        try
        {
            var r = ManageResult.Parse(await this.CallAsync(method, p));
            this.Say(r.Message.Length > 0 ? r.Message : r.Ok ? "Done." : "That did not work.", error: !r.Ok);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.jtf.SwitchToMainThreadAsync();
            this.Say(e.Message, error: true);
        }

        await this.LoadSectionAsync(reload ?? this.Section);
    }

    private static IEnumerable<JsonNode?> Items(JsonNode? n, string key) => n?[key] is JsonArray a ? a : Enumerable.Empty<JsonNode?>();

    private static void Replace<T>(ObservableCollection<T> list, IEnumerable<T> items)
    {
        list.Clear();
        foreach (var x in items)
        {
            list.Add(x);
        }
    }

    private async Task LoadDashboardAsync()
    {
        var d = Dashboard.Parse(await this.CallAsync(ManageMethods.Dashboard, new JsonObject { ["days"] = 30 }));
        var c = CultureInfo.CurrentCulture;
        this.DashSummary = SettingsText.DashboardSummary(d, c);
        this.DashTokens = SettingsText.DashboardTokens(d, c);
        this.DashCost = d.CostText;
        this.DashTools = SettingsText.DashboardTools(d, c);
        Replace(this.DashModels, d.Models.Select(m => new InfoRowViewModel(m.Model, SettingsText.DashboardModel(m, c), null)));
    }

    private async Task LoadProvidersAsync()
    {
        var list = Items(await this.CallAsync(ManageMethods.ProvidersList, new JsonObject { ["probe"] = true }), "providers").Select(ProviderInfo.Parse).ToList();
        Replace(this.Providers, list.Select(p =>
        {
            string id = p.Id;
            return new ProviderRowViewModel(
                p,
                this.Command(() => this.RunAsync(ManageMethods.ProvidersTest, new JsonObject { ["id"] = id })),
                this.Command(() => this.RunAsync(ManageMethods.ProvidersSetEnabled, new JsonObject { ["id"] = id, ["enabled"] = !p.Enabled })),
                this.Command<PasswordBox>(async box =>
                {
                    string key = (box?.Password ?? string.Empty).Trim();
                    box?.Clear();
                    if (key.Length == 0)
                    {
                        this.Say("Type or paste the API key first.", error: true);
                        return;
                    }

                    await this.RunAsync(ManageMethods.ProvidersSetKey, new JsonObject { ["id"] = id, ["key"] = key });
                }),
                this.Command(async () =>
                {
                    if (this.services.Confirm($"Remove the API key of {p.Name}? It is deleted from the secret store."))
                    {
                        await this.RunAsync(ManageMethods.ProvidersSetKey, new JsonObject { ["id"] = id, ["remove"] = true });
                    }
                }),
                this.Command(async () =>
                {
                    if (this.services.Confirm($"Remove the provider {p.Name}? Its stored key is deleted too."))
                    {
                        await this.RunAsync(ManageMethods.ProvidersRemove, new JsonObject { ["id"] = id });
                    }
                }));
        }).ToList());

        if (this.Presets.Count == 0 && this.Host.Supports(ManageMethods.ProvidersPresets))
        {
            Replace(this.Presets, Items(await this.CallAsync(ManageMethods.ProvidersPresets, null), "presets").Select(ProviderPresetInfo.Parse).Select(pr => new ChoiceItem(pr.Key, SettingsText.PresetLabel(pr))).ToList());
        }
    }

    private async Task AddProviderAsync(PasswordBox? keyBox)
    {
        string target = this.AddUrl.Trim().Length > 0 ? this.AddUrl.Trim() : this.SelectedPresetKey;
        string key = (keyBox?.Password ?? string.Empty).Trim();
        keyBox?.Clear();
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
        await this.RunAsync(ManageMethods.ProvidersAdd, p, reload: "providers");
    }

    private async Task LoadModelsAsync()
    {
        var list = Items(await this.CallAsync(ManageMethods.ModelsList, new JsonObject { ["refresh"] = true }), "models").Select(ModelEntry.Parse).ToList();
        Replace(this.Models, list.Select(m =>
        {
            string id = m.Id;
            return new ModelRowViewModel(m, this.Command(() => this.RunAsync(ManageMethods.ModelsSetDefault, new JsonObject { ["id"] = id }, reload: "models")));
        }).ToList());
        await this.LoadJobsAsync();
    }

    private async Task<IReadOnlyList<ModelJobInfo>> LoadJobsAsync()
    {
        if (!this.Host.Supports(ManageMethods.ModelsJobs))
        {
            return Array.Empty<ModelJobInfo>();
        }

        // Newest first (the model manager's order): the downloads of this session.
        var jobs = Items(await this.CallAsync(ManageMethods.ModelsJobs, null), "jobs").Select(ModelJobInfo.Parse).Where(j => j.Kind == "pull").ToList();
        Replace(this.Jobs, jobs.Take(6).Select(j =>
        {
            string jid = j.Id;
            return new JobRowViewModel(j, this.Command(() => this.RunAsync(ManageMethods.ModelsCancel, new JsonObject { ["jobId"] = jid }, reload: "models")));
        }).ToList());
        return jobs;
    }

    /// <summary>
    /// Download: the CLI's model manager runs it in the background; the job list shows its progress, polled once a second
    /// until that job ends (a new download stops the previous poll, which the new one covers).
    /// </summary>
    private async Task PullAsync(string name, string target)
    {
        if (name.Length == 0)
        {
            this.Say("Type a model name, for example qwen3:8b.", error: true);
            return;
        }

        string? jobId;
        try
        {
            jobId = PullStarted.JobId(await this.CallAsync(ManageMethods.ModelsPull, new JsonObject { ["model"] = name, ["target"] = target }));
            if (target == "ollama" && name == this.PullName.Trim())
            {
                this.PullName = string.Empty;
            }

            this.Say($"Downloading {name}…");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.jtf.SwitchToMainThreadAsync();
            this.Say(e.Message, error: true);
            return;
        }

        var poll = new CancellationTokenSource();
        Interlocked.Exchange(ref this.jobPoll, poll)?.Cancel();
        try
        {
            for (int i = 0; i < 7200 && !poll.IsCancellationRequested; i++)
            {
                await Task.Delay(1000, poll.Token);
                await this.jtf.SwitchToMainThreadAsync(poll.Token);
                var jobs = await this.LoadJobsAsync();
                var job = jobId is null ? jobs.FirstOrDefault(j => j.Model == name) : jobs.FirstOrDefault(j => j.Id == jobId);
                if (job is null || !job.IsRunning)
                {
                    if (this.Section == "models")
                    {
                        await this.LoadModelsAsync();
                    }

                    this.Say(SettingsText.DownloadOutcome(name, job), error: job?.Status == "error");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // A new download started (its poll covers every job).
        }
    }

    private Task LoadGalleryAsync() => this.GalleryModels.Count == 0 ? this.SearchGalleryAsync(1) : this.LoadJobsAsync();

    /// <summary>Searches the chosen registry (page 1 replaces the results, later pages add to them).</summary>
    private async Task SearchGalleryAsync(int page)
    {
        string source = this.GallerySource;
        this.GalleryStatus = "Searching…";
        try
        {
            var result = GalleryPage.Parse(await this.CallAsync(ManageMethods.ModelsGallery, new JsonObject { ["source"] = source, ["q"] = this.GalleryQuery.Trim(), ["page"] = page }));
            if (source != this.GallerySource)
            {
                return; // the source changed while this search ran; its own search shows the results
            }

            if (page == 1)
            {
                this.GalleryModels.Clear();
            }

            foreach (var m in result.Models)
            {
                this.GalleryModels.Add(this.GalleryRow(source, m));
            }

            this.galleryPage = page;
            this.GalleryHasMore = result.HasMore;
            int n = this.GalleryModels.Count;
            this.GalleryStatus = result.Error ?? (n == 0 ? "No models match." : $"{n} model{(n == 1 ? string.Empty : "s")}{(this.GalleryHasMore ? ", more below" : string.Empty)}.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.jtf.SwitchToMainThreadAsync();
            this.GalleryStatus = e.Message;
        }
    }

    private GalleryRowViewModel GalleryRow(string source, GalleryModel m)
    {
        var row = new GalleryRowViewModel(m);
        row.ShowTagsCommand = this.Command(async () =>
        {
            if (row.TagsShown)
            {
                row.TagsShown = false;
                return;
            }

            row.TagsShown = true;
            row.TagsText = "Loading versions…";
            try
            {
                var list = GalleryTagList.Parse(await this.CallAsync(ManageMethods.ModelsGalleryTags, new JsonObject { ["source"] = source, ["name"] = m.Name }));
                Replace(row.Tags, list.Tags.Select(t => new GalleryTagRowViewModel(t, t.Installs.Select(i =>
                    new GalleryInstallViewModel($"Download for {i.RuntimeLabel}", $"Download {i.Ref} with {i.RuntimeLabel}", this.Command(() => this.PullAsync(i.Ref, i.Target)))))).ToList());
                row.TagsText = list.Error ?? (list.Tags.Count == 0 ? (m.Cloud ? "Cloud only: nothing to download." : "No downloadable versions.") : string.Empty);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await this.jtf.SwitchToMainThreadAsync();
                row.TagsText = e.Message;
            }
        });
        return row;
    }

    private async Task LoadSettingsAsync() => this.ApplySettings(AgentSettings.Parse(await this.CallAsync(ManageMethods.SettingsGet, null)));

    private void ApplySettings(AgentSettings s)
    {
        this.current = s;
        this.syncing = true;
        try
        {
            this.DangerousAlwaysAsk = s.DangerousAlwaysAsk;
            this.MemoryEnabled = s.MemoryEnabled;
            this.TelemetryEnabled = s.TelemetryEnabled;
            this.MaxIterations = s.MaxIterations.ToString(CultureInfo.CurrentCulture);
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
            return new ApprovalPresetViewModel(p.Title, p.Description, p.Id == preset, this.Command(async () =>
            {
                // Only what differs, and never a level the organization locks or refuses (as VS Code applies a preset).
                bool ok = true;
                foreach (var (k, v) in ApprovalPresets.Changes(pid, this.current ?? s))
                {
                    ok &= await this.SetSettingAsync($"approvals.{k}", v, reload: false);
                }

                await this.LoadSectionAsync("approvals");
                if (ok)
                {
                    this.Say($"Approvals: {title}.");
                }
            }));
        }).ToList());

        Replace(this.ApprovalKinds, SettingsText.ApprovalKinds.Select(a =>
        {
            string key = $"approvals.{a.Kind}";
            return new ApprovalKindViewModel(a, s.Approvals[a.Kind], s.LockReason(key), v => s.Refuses(key, v), v => this.RunGuardedAsync(async () => { await this.SetSettingAsync(key, v); }));
        }).ToList());

        this.TelemetryLocked = s.LockReason("telemetry.enabled") is not null;
        this.ApprovalsLockNote = SettingsText.LockNote(s);
    }

    /// <summary>Saves one setting; on failure shows why and puts the saved values back on the page.</summary>
    private async Task<bool> SetSettingAsync(string key, object value, bool reload = true)
    {
        try
        {
            var s = AgentSettings.Parse(await this.CallAsync(ManageMethods.SettingsSet, new JsonObject { ["key"] = key, ["value"] = SettingsText.SettingValue(value) }));
            this.Say($"Saved to {s.ConfigFile}.");
            if (reload)
            {
                this.ApplySettings(s);
            }

            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.jtf.SwitchToMainThreadAsync();
            this.Say(e.Message, error: true);
            try
            {
                await this.LoadSettingsAsync();
            }
            catch (Exception again) when (again is not OperationCanceledException)
            {
                // The first error is the one to show.
            }

            return false;
        }
    }

    private async Task SaveMaxIterationsAsync()
    {
        if (AgentSettings.ParseMaxIterations(this.MaxIterations) is not { } n)
        {
            this.Say($"Max steps is a whole number from {AgentSettings.MinIterations} to {AgentSettings.MaxIterationsLimit}.", error: true);
            return;
        }

        await this.SetSettingAsync("maxIterations", n);
    }

    private async Task LoadSkillsAsync()
    {
        var overview = SkillsOverview.Parse(await this.CallAsync(ManageMethods.SkillsList, null));
        this.SkillsSummary = overview.Summary;
        Replace(this.Skills, overview.Skills.Select(x =>
        {
            string name = x.Name;
            string? path = x.Path;
            return new SkillRowViewModel(
                x,
                this.Command(() => this.RunAsync(ManageMethods.SkillsSetEnabled, new JsonObject { ["name"] = name, ["enabled"] = x.Disabled }, reload: "skills")),
                path is null ? null : new RelayCommand(_ => this.OpenPath(path)),
                x.Removable ? this.Command(async () =>
                {
                    if (this.services.Confirm($"Delete the skill {name}? Its folder is removed from disk."))
                    {
                        await this.RunAsync(ManageMethods.SkillsRemove, new JsonObject { ["name"] = name }, reload: "skills");
                    }
                }) : null);
        }).ToList());
        Replace(this.Subagents, overview.Agents.Select(a => new InfoRowViewModel(a.Name, $"{a.SourceLabel} · {a.Description}", null)).ToList());
    }

    private JsonObject WithCwd(JsonObject p)
    {
        if (this.Host.WorkingDirectory is { } cwd)
        {
            p["cwd"] = cwd;
        }

        return p;
    }

    private async Task LoadMcpAsync()
    {
        var n = await this.CallAsync(ManageMethods.McpList, this.WithCwd(new JsonObject()));
        if (McpProblems.Parse(n) is { Count: > 0 } problems)
        {
            this.Say($"Invalid MCP configuration: {string.Join(" · ", problems)}", error: true);
        }

        bool canSignIn = this.Host.Supports(ManageMethods.McpAuth);
        Replace(this.McpServers, Items(n, "servers").Select(McpServerInfo.Parse).Select(s =>
        {
            string name = s.Name;
            return new McpRowViewModel(
                s,
                canSignIn && s.Remote && s.Enabled ? this.Command(async () =>
                {
                    this.Say($"Signing in to {name}: finish in your browser…");
                    await this.RunAsync(ManageMethods.McpAuth, this.WithCwd(new JsonObject { ["name"] = name }));
                }) : null,
                this.Command(() => this.RunAsync(ManageMethods.McpSetEnabled, this.WithCwd(new JsonObject { ["name"] = name, ["enabled"] = !s.Enabled }))),
                this.Command(async () =>
                {
                    if (this.services.Confirm($"Remove the MCP server {name} from {s.File ?? s.Source}?"))
                    {
                        await this.RunAsync(ManageMethods.McpRemove, this.WithCwd(new JsonObject { ["name"] = name, ["scope"] = s.Source == "project" ? "project" : "user" }));
                    }
                }));
        }).ToList());
    }

    private async Task AddMcpAsync()
    {
        string name = this.McpName.Trim();
        string target = this.McpTarget.Trim();
        if (name.Length == 0 || target.Length == 0)
        {
            this.Say("Enter a name and a command line or URL.", error: true);
            return;
        }

        await this.RunAsync(ManageMethods.McpAdd, this.WithCwd(new JsonObject { ["name"] = name, ["target"] = target, ["scope"] = this.McpProject ? "project" : "user" }), reload: "mcp");
        if (!this.MessageIsError)
        {
            this.McpName = string.Empty;
            this.McpTarget = string.Empty;
        }
    }

    private async Task LoadSecretsAsync()
    {
        var n = await this.CallAsync(ManageMethods.SecretsList, null);
        this.StoreText = SettingsText.SecretStore(n);
        Replace(this.Secrets, Items(n, "secrets").Select(SecretInfo.Parse).Select(s =>
        {
            string name = s.Name;
            return new SecretRowViewModel(
                s,
                this.Command<PasswordBox>(async box =>
                {
                    string value = (box?.Password ?? string.Empty).Trim();
                    box?.Clear();
                    if (value.Length == 0)
                    {
                        this.Say("Type or paste the new value first.", error: true);
                        return;
                    }

                    await this.RunAsync(ManageMethods.SecretsSet, new JsonObject { ["name"] = name, ["value"] = value }, reload: "secrets");
                }),
                this.Command(async () =>
                {
                    string users = s.UsedBy.Count > 0 ? $" It is used by {string.Join(", ", s.UsedBy)}." : string.Empty;
                    if (this.services.Confirm($"Delete the secret {name}?{users}"))
                    {
                        await this.RunAsync(ManageMethods.SecretsDelete, new JsonObject { ["name"] = name }, reload: "secrets");
                    }
                }));
        }).ToList());
    }

    private async Task AddSecretAsync(PasswordBox? valueBox)
    {
        string name = this.NewSecretName.Trim();
        string value = (valueBox?.Password ?? string.Empty).Trim();
        valueBox?.Clear();
        if (name.Length == 0 || value.Length == 0)
        {
            this.Say("Enter a name and a value.", error: true);
            return;
        }

        this.NewSecretName = string.Empty;
        await this.RunAsync(ManageMethods.SecretsSet, new JsonObject { ["name"] = name, ["value"] = value }, reload: "secrets");
    }

    private async Task LoadMemoryAsync()
    {
        var n = await this.CallAsync(ManageMethods.MemoryList, null);
        Replace(this.InstructionFiles, Items(n, "instructionFiles").Select(InstructionFileInfo.Parse).Select(f =>
        {
            string? path = f.Path;
            return new InfoRowViewModel(f.Label, f.Scope, path is null ? null : new RelayCommand(_ => this.OpenPath(path)));
        }).ToList());
        Replace(this.Notes, Items(n, "notes").Select(MemoryNoteInfo.Parse).Select(note =>
        {
            string name = note.Name;
            string scope = note.Scope;
            string? path = note.Path;
            return new MemoryRowViewModel(
                note,
                path is null ? null : new RelayCommand(_ => this.OpenPath(path)),
                this.Command(async () =>
                {
                    if (this.services.Confirm($"Delete the memory note {name}?"))
                    {
                        await this.RunAsync(ManageMethods.MemoryDelete, new JsonObject { ["name"] = name, ["scope"] = scope }, reload: "memory");
                    }
                }));
        }).ToList());
    }

    /// <summary>Writes a note (a new one, or replaces the one with that name).</summary>
    private async Task SaveNoteAsync()
    {
        string name = this.NoteName.Trim();
        if (name.Length == 0 || this.NoteText.Trim().Length == 0)
        {
            this.Say("Enter a name and the note's text.", error: true);
            return;
        }

        if (!this.Host.Supports(ManageMethods.MemorySave))
        {
            this.Say("This LocalPilot version cannot write notes yet. Update the extension.", error: true);
            return;
        }

        try
        {
            var r = await this.CallAsync(ManageMethods.MemorySave, new JsonObject { ["name"] = name, ["content"] = this.NoteText, ["scope"] = this.NoteGlobal ? "global" : "project" });
            this.Say(ManageResult.Parse(r).Message);
            this.NoteName = string.Empty;
            this.NoteText = string.Empty;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.jtf.SwitchToMainThreadAsync();
            this.Say(e.Message, error: true);
            return;
        }

        await this.LoadSectionAsync("memory");
    }

    private async Task LoadAdvancedAsync()
    {
        var env = AgentEnvironment.Parse(await this.CallAsync(ManageMethods.Info, null));
        var rows = new List<InfoRowViewModel>
        {
            new("LocalPilot", env.Version, null),
            new("Node.js", $"{env.Node} (set its path in Tools > Options > LocalPilot)", this.OpenOptionsCommand),
            new("Agent", env.Cli, null),
            new("Settings file", env.ConfigFile, new RelayCommand(_ => this.OpenPath(env.ConfigFile))),
            new("MCP servers file", env.McpUserFile, new RelayCommand(_ => this.OpenPath(env.McpUserFile))),
            new("Log file", env.LogFile, new RelayCommand(_ => this.OpenPath(env.LogFile))),
            new("Secret store", env.SecretsFile, null),
        };
        if (env.Managed)
        {
            rows.Add(new InfoRowViewModel("Organization policy", "Some settings are set by your organization and cannot be changed here.", null));
        }

        Replace(this.Environment, rows);
    }

    /// <summary>Opens LocalPilot's settings file (~/.localpilot/config.json), with a commented template when it does not exist.</summary>
    private async Task OpenConfigAsync()
    {
        string file = this.Host.Status == AgentStatus.Ready && this.Host.Supports(ManageMethods.Info)
            ? AgentEnvironment.Parse(await this.CallAsync(ManageMethods.Info, null)).ConfigFile
            : string.Empty;
        if (file.Length == 0)
        {
            file = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".localpilot", "config.json");
        }

        if (!File.Exists(file))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(
                file,
                "// LocalPilot settings, shared by SSMS, Visual Studio, the `localpilot` CLI and VS Code.\n" +
                "// Keys and examples: https://isathish.github.io/localpilot/docs/terminal-and-cli/#settings\n" +
                "// After editing, press Restart in the LocalPilot window.\n" +
                "{\n" +
                "  // \"providers\": [{ \"id\": \"ollama\", \"type\": \"openai\", \"baseUrl\": \"http://localhost:11434/v1\" }],\n" +
                "  // \"defaultModel\": \"ollama/qwen3:8b\"\n" +
                "}\n");
        }

        this.services.OpenFile(file);
    }

    private void OpenPath(string path)
    {
        if (!File.Exists(path))
        {
            this.Say($"{path} does not exist (yet).", error: true);
            return;
        }

        this.services.OpenFile(path);
    }

    private ICommand Command(Func<Task> run) => new RelayCommand(_ => this.Run(run));

    private ICommand Command<T>(Func<T?, Task> run)
        where T : class => new RelayCommand(p => this.Run(() => run(p as T)));

    /// <summary>Runs work on the UI thread; a failure shows in the page's message line.</summary>
    private void Run(Func<Task> work) => _ = this.RunGuardedAsync(work);

    private Task RunGuardedAsync(Func<Task> work) => this.jtf.RunAsync(async () =>
    {
        await this.jtf.SwitchToMainThreadAsync();
        try
        {
            await work();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.jtf.SwitchToMainThreadAsync();
            this.services.Log($"Settings: {e}");
            this.Say(e.Message, error: true);
        }
    }).Task;
}
