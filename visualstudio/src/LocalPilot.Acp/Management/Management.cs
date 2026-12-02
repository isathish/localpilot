using System.Text.Json.Nodes;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Management;

/// <summary>The agent's settings and management methods (served by the CLI's acpManage.ts).</summary>
public static class ManageMethods
{
    public const string Info = "_localpilot/manage/info";
    public const string Dashboard = "_localpilot/manage/dashboard";
    public const string ProvidersList = "_localpilot/providers/list";
    public const string ProvidersPresets = "_localpilot/providers/presets";
    public const string ProvidersAdd = "_localpilot/providers/add";
    public const string ProvidersTest = "_localpilot/providers/test";
    public const string ProvidersSetKey = "_localpilot/providers/setKey";
    public const string ProvidersSetEnabled = "_localpilot/providers/setEnabled";
    public const string ProvidersRemove = "_localpilot/providers/remove";
    public const string ModelsList = "_localpilot/models/list";
    public const string ModelsSetDefault = "_localpilot/models/setDefault";
    public const string ModelsPull = "_localpilot/models/pull";
    public const string ModelsJobs = "_localpilot/models/jobs";
    public const string ModelsCancel = "_localpilot/models/cancel";
    public const string ModelsStartOllama = "_localpilot/models/startOllama";
    public const string ModelsGallery = "_localpilot/models/gallery";
    public const string ModelsGalleryTags = "_localpilot/models/galleryTags";
    public const string SettingsGet = "_localpilot/settings/get";
    public const string SettingsSet = "_localpilot/settings/set";
    public const string McpList = "_localpilot/mcp/list";
    public const string McpAdd = "_localpilot/mcp/add";
    public const string McpRemove = "_localpilot/mcp/remove";
    public const string McpSetEnabled = "_localpilot/mcp/setEnabled";
    public const string McpAuth = "_localpilot/mcp/auth";
    public const string SecretsList = "_localpilot/secrets/list";
    public const string SecretsSet = "_localpilot/secrets/set";
    public const string SecretsDelete = "_localpilot/secrets/delete";
    public const string MemoryList = "_localpilot/memory/list";
    public const string MemoryDelete = "_localpilot/memory/delete";
    public const string MemorySave = "_localpilot/memory/save";
    public const string SkillsList = "_localpilot/skills/list";
    public const string SkillsSetEnabled = "_localpilot/skills/setEnabled";
    public const string SkillsRemove = "_localpilot/skills/remove";

    /// <summary>The setting key for "use memory notes" (<c>memory.enabled</c>; 1.x clients sent <c>memoryEnabled</c>, which nothing read).</summary>
    public const string MemoryEnabledKey = "memory.enabled";

    /// <summary>The methods the panel needs before it shows anything; an older CLI without them gets an "update" note.</summary>
    public static readonly string[] Required = [Info, ProvidersList, SettingsGet];
}

/// <summary>A management call's outcome: the CLI command's exit status and what it printed.</summary>
public sealed record ManageResult(bool Ok, string Message)
{
    public static ManageResult Parse(JsonNode? n) => new(Json.Bool(n?["ok"]) ?? false, Json.Str(n?["message"]) ?? string.Empty);
}

public sealed record AgentEnvironment(string Version, string Node, string Cli, string ConfigFile, string LogFile, string SecretsFile, string McpUserFile, bool Managed)
{
    public static AgentEnvironment Parse(JsonNode? n) => new(S(n, "version"), S(n, "node"), S(n, "cli"), S(n, "configFile"), S(n, "logFile"), S(n, "secretsFile"), S(n, "mcpUserFile"), Json.Bool(n?["managed"]) ?? false);

    internal static string S(JsonNode? n, string k) => Json.Str(n?[k]) ?? string.Empty;
}

public sealed record DashboardModel(string Model, int Calls, long PromptTokens, long CompletionTokens, double? CostUsd, bool Remote);

public sealed record Dashboard(int Days, bool Available, int Runs, int Done, int Stopped, int Failed, int ModelCalls, long PromptTokens, long CompletionTokens, double CostUsd, int UnpricedCalls, int ToolCalls, double TokPerSec, IReadOnlyList<DashboardModel> Models)
{
    public static Dashboard Parse(JsonNode? n) => new(
        I(n, "days"), Json.Bool(n?["available"]) ?? false, I(n, "runs"), I(n, "done"), I(n, "stopped"), I(n, "failed"), I(n, "modelCalls"),
        L(n, "promptTokens"), L(n, "completionTokens"), D(n, "costUsd") ?? 0, I(n, "unpricedCalls"), I(n, "toolCalls"), D(n, "tokPerSec") ?? 0,
        Json.Items(n?["models"]).Select(m => new DashboardModel(Json.Str(m?["model"]) ?? string.Empty, I(m, "calls"), L(m, "promptTokens"), L(m, "completionTokens"), D(m, "costUsd"), Json.Bool(m?["remote"]) ?? false)).ToList());

    /// <summary>"$1.23", "$0.00 (local)", or "≥ $0.10 · 2 unpriced", as the VS Code Dashboard says it.</summary>
    public string CostText => this.UnpricedCalls > 0
        ? $"≥ ${this.CostUsd:0.00} · {this.UnpricedCalls} unpriced"
        : this.CostUsd > 0 ? $"${this.CostUsd:0.00}" : "$0.00 (local)";

    internal static int I(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue(out double d) ? (int)d : 0;

    internal static long L(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue(out double d) ? (long)d : 0;

    internal static double? D(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue(out double d) ? d : null;
}

public sealed record ProviderInfo(string Id, string Name, string Type, string BaseUrl, bool Enabled, bool Cloud, string KeySource, bool KeyOk, string? KeyEnv, bool Managed, bool? Reachable, int Models, int LatencyMs, string? Error)
{
    public static ProviderInfo Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "id"), AgentEnvironment.S(n, "name"), AgentEnvironment.S(n, "type"), AgentEnvironment.S(n, "baseUrl"),
        Json.Bool(n?["enabled"]) ?? true, Json.Bool(n?["cloud"]) ?? false,
        Json.Str(n?["key"]?["source"]) ?? "none", Json.Bool(n?["key"]?["ok"]) ?? false, Json.Str(n?["key"]?["env"]), Json.Bool(n?["managed"]) ?? false,
        n?["probe"] is JsonObject p ? Json.Bool(p["ok"]) : null, Dashboard.I(n?["probe"], "models"), Dashboard.I(n?["probe"], "latencyMs"), Json.Str(n?["probe"]?["error"]));

    /// <summary>The status line: what works, or what to fix first.</summary>
    public string StatusText =>
        !this.Enabled ? "Disabled"
        : this.KeySource != "none" && !this.KeyOk ? (this.KeyEnv is { } env ? $"${env} is not set" : "API key missing")
        : this.KeySource == "none" && this.Cloud ? "Needs an API key"
        : this.Reachable == true ? $"{this.Models} model{(this.Models == 1 ? string.Empty : "s")} · {this.LatencyMs} ms"
        : this.Reachable == false ? (this.Error ?? "Not reachable")
        : "Not checked";

    public string KeyText => this.KeySource switch
    {
        "keychain" => this.KeyOk ? "Key stored" : "Key missing",
        "env" => this.KeyOk ? $"Key from ${this.KeyEnv}" : $"${this.KeyEnv} not set",
        "settings" => "Key in settings",
        _ => this.Cloud ? "No key" : string.Empty,
    };
}

public sealed record ProviderPresetInfo(string Key, string Label, string Group, string BaseUrl, bool Configured, string? KeyUrl, bool NeedsKey)
{
    public static ProviderPresetInfo Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "key"), AgentEnvironment.S(n, "label"), AgentEnvironment.S(n, "group"), AgentEnvironment.S(n, "baseUrl"),
        Json.Bool(n?["configured"]) ?? false, Json.Str(n?["keyUrl"]), Json.Bool(n?["needsKey"]) ?? false);
}

public sealed record ModelEntry(string Id, string Name, string ProviderId, bool Remote, bool IsDefault)
{
    public static ModelEntry Parse(JsonNode? n) => new(AgentEnvironment.S(n, "id"), AgentEnvironment.S(n, "name"), AgentEnvironment.S(n, "providerId"), Json.Bool(n?["remote"]) ?? false, Json.Bool(n?["isDefault"]) ?? false);
}

/// <summary>A model download (or Ollama start) the CLI's model manager runs.</summary>
public sealed record ModelJobInfo(string Id, string Kind, string Model, string Status, double Progress, string Detail, string? Error)
{
    public static ModelJobInfo Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "id"), AgentEnvironment.S(n, "kind"), AgentEnvironment.S(n, "model"), Json.Str(n?["status"]) ?? "running",
        Dashboard.D(n, "progress") ?? -1, AgentEnvironment.S(n, "detail"), Json.Str(n?["error"]));

    public bool IsRunning => this.Status == "running";

    /// <summary>0–100 for a progress bar, or -1 when the size is not known yet.</summary>
    public int Percent => this.Progress < 0 ? -1 : (int)Math.Round(Math.Min(Math.Max(this.Progress, 0), 1) * 100);
}

/// <summary>The settings the panel edits, as the CLI reads them, with what the organization's policy locks.</summary>
public sealed record AgentSettings(
    string DefaultModel,
    IReadOnlyDictionary<string, string> Approvals,
    bool DangerousAlwaysAsk,
    int MaxIterations,
    bool MemoryEnabled,
    bool TelemetryEnabled,
    string ConfigFile,
    IReadOnlyDictionary<string, string> Locked,
    IReadOnlyDictionary<string, IReadOnlyList<string>> DisabledOptions)
{
    public static readonly string[] Kinds = ["terminal", "write", "delete", "network", "mcp"];

    /// <summary>The range the agent accepts for "max steps" (package.json: 5–500; other values are clamped when read).</summary>
    public const int MinIterations = 5;
    public const int MaxIterationsLimit = 500;

    public static AgentSettings Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "defaultModel"),
        Kinds.ToDictionary(k => k, k => Json.Str(n?["approvals"]?[k]) ?? "ask"),
        Json.Bool(n?["dangerousAlwaysAsk"]) ?? true,
        Dashboard.I(n, "maxIterations") is > 0 and var m ? m : 40,
        Json.Bool(n?["memoryEnabled"]) ?? true,
        Json.Bool(n?["telemetryEnabled"]) ?? true,
        AgentEnvironment.S(n, "configFile"),
        n?["locked"] is JsonObject l ? l.Where(kv => Json.Str(kv.Value) is not null).ToDictionary(kv => kv.Key, kv => Json.Str(kv.Value)!) : new Dictionary<string, string>(),
        n?["disabledOptions"] is JsonObject o
            ? o.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)Json.Items(kv.Value).Select(Json.Str).Where(x => x is not null).Select(x => x!).ToList())
            : new Dictionary<string, IReadOnlyList<string>>());

    /// <summary>Why the organization locks a setting, or null.</summary>
    public string? LockReason(string key) => this.Locked.TryGetValue(key, out var r) ? r : null;

    /// <summary>Whether the organization refuses this value for the setting.</summary>
    public bool Refuses(string key, string value) => this.DisabledOptions.TryGetValue(key, out var v) && v.Contains(value);

    /// <summary>A "max steps" entry as the number to save, or null when it is not a whole number from 5 to 500.</summary>
    public static int? ParseMaxIterations(string text) =>
        int.TryParse(text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.CurrentCulture, out int n) && n is >= MinIterations and <= MaxIterationsLimit ? n : null;
}

/// <summary>The approval presets of VS Code's Settings page (media/settings.js APPROVAL_PRESETS).</summary>
public static class ApprovalPresets
{
    public static readonly IReadOnlyList<(string Id, string Title, string Description, IReadOnlyDictionary<string, string> Levels)> All =
    [
        ("safe", "Careful", "Ask before every command, edit, delete, network call and MCP tool.", Levels("ask", "ask", "ask", "ask", "ask")),
        ("balanced", "Balanced", "Edits, web and MCP tools are allowed; ask for terminal commands and deletes. (Default)", Levels("ask", "always", "ask", "always", "always")),
        ("autonomous", "Autonomous", "Let the agent run commands and edit freely; only deletes need approval.", Levels("always", "always", "ask", "always", "always")),
    ];

    /// <summary>The preset all five levels match (as VS Code marks the current one), or null.</summary>
    public static string? Match(IReadOnlyDictionary<string, string> levels) =>
        All.FirstOrDefault(p => p.Levels.All(kv => levels.GetValueOrDefault(kv.Key) == kv.Value)).Id;

    /// <summary>The levels applying a preset changes: those that differ, without the ones the organization locks or refuses.</summary>
    public static IReadOnlyList<(string Kind, string Level)> Changes(string presetId, AgentSettings current)
    {
        var p = All.FirstOrDefault(x => x.Id == presetId);
        if (p.Levels is null)
        {
            return [];
        }

        return p.Levels
            .Where(kv => current.Approvals.GetValueOrDefault(kv.Key) != kv.Value)
            .Where(kv => current.LockReason($"approvals.{kv.Key}") is null && !current.Refuses($"approvals.{kv.Key}", kv.Value))
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }

    private static IReadOnlyDictionary<string, string> Levels(string terminal, string write, string delete, string network, string mcp) =>
        new Dictionary<string, string> { ["terminal"] = terminal, ["write"] = write, ["delete"] = delete, ["network"] = network, ["mcp"] = mcp };
}

public sealed record McpServerInfo(string Name, string Source, string? File, string Transport, string Target, bool Enabled)
{
    public static McpServerInfo Parse(JsonNode? n) => new(AgentEnvironment.S(n, "name"), AgentEnvironment.S(n, "source"), Json.Str(n?["file"]), AgentEnvironment.S(n, "transport"), AgentEnvironment.S(n, "target"), Json.Bool(n?["enabled"]) ?? true);

    /// <summary>Only the user and project files can be changed from here (policy, setting and plugin servers cannot).</summary>
    public bool Editable => this.Source is "user" or "project";

    /// <summary>A remote (HTTP) server: the only kind that signs in.</summary>
    public bool Remote => this.Target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || this.Target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}

/// <summary>What <c>mcp/list</c> found wrong in the server files, as one line per file.</summary>
public static class McpProblems
{
    public static IReadOnlyList<string> Parse(JsonNode? n) =>
        Json.Items(n?["problems"]).Select(p => $"{Json.Str(p?["file"])}: {string.Join("; ", Json.Items(p?["problems"]).Select(Json.Str).Where(x => x is not null))}").ToList();
}

/// <summary>One model family in the gallery (Ollama library, Docker Hub ai/, Hugging Face GGUF).</summary>
public sealed record GalleryModel(string Name, string Description, IReadOnlyList<string> Capabilities, IReadOnlyList<string> Sizes, string? Pulls, bool Cloud, string Url)
{
    public static GalleryModel Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "name"), AgentEnvironment.S(n, "description"),
        Json.Items(n?["capabilities"]).Select(Json.Str).Where(x => x is not null).Select(x => x!).ToList(),
        Json.Items(n?["sizes"]).Select(Json.Str).Where(x => x is not null).Select(x => x!).ToList(),
        Json.Str(n?["pulls"]), Json.Bool(n?["cloud"]) ?? false, AgentEnvironment.S(n, "url"));

    /// <summary>"tools · vision · 1b, 4b · 4.8M pulls", what the row's second line says.</summary>
    public string Facts => string.Join(" · ", new[]
    {
        this.Cloud ? "cloud only" : null,
        this.Capabilities.Count > 0 ? string.Join(", ", this.Capabilities) : null,
        this.Sizes.Count > 0 ? string.Join(", ", this.Sizes.Take(8)) : null,
        this.Pulls is { } p ? $"{p} pulls" : null,
    }.Where(x => x is not null));
}

/// <summary>A runtime that can download a gallery tag, and the name it downloads.</summary>
public sealed record GalleryInstall(string Target, string Ref)
{
    public string RuntimeLabel => this.Target switch { "docker" => "Docker", "lmstudio" => "LM Studio", _ => "Ollama" };
}

public sealed record GalleryTag(string Tag, string Model, double? SizeGb, string? Context, bool IsLatest, IReadOnlyList<GalleryInstall> Installs)
{
    public static GalleryTag Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "tag"), AgentEnvironment.S(n, "model"), Dashboard.D(n, "sizeGb"), Json.Str(n?["context"]), Json.Bool(n?["isLatest"]) ?? false,
        Json.Items(n?["installs"]).Select(i => new GalleryInstall(AgentEnvironment.S(i, "target"), AgentEnvironment.S(i, "ref"))).Where(i => i.Ref.Length > 0).ToList());

    public string Facts => string.Join(" · ", new[]
    {
        this.SizeGb is { } gb ? $"{gb:0.#} GB" : null,
        this.Context is { } c ? $"{c} context" : null,
        this.IsLatest ? "latest" : null,
    }.Where(x => x is not null));
}

/// <summary>An installed skill (a SKILL.md playbook).</summary>
public sealed record SkillInfo(string Name, string Description, string Source, bool Disabled, bool AlwaysEnabled, string? Path, bool Removable)
{
    public static SkillInfo Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "name"), AgentEnvironment.S(n, "description"), AgentEnvironment.S(n, "source"),
        Json.Bool(n?["disabled"]) ?? false, Json.Bool(n?["alwaysEnabled"]) ?? false, Json.Str(n?["path"]), Json.Bool(n?["removable"]) ?? false);

    public string SourceLabel => SourceText(this.Source);

    internal static string SourceText(string source) => source switch { "builtin" => "built-in", "managed" => "organization", "workspace" => "this project", "user" => "your skills", _ => source };
}

/// <summary>A subagent the agent can delegate to.</summary>
public sealed record SubagentInfo(string Name, string Description, string Source)
{
    public static SubagentInfo Parse(JsonNode? n) => new(AgentEnvironment.S(n, "name"), AgentEnvironment.S(n, "description"), AgentEnvironment.S(n, "source"));

    public string SourceLabel => SkillInfo.SourceText(this.Source);
}

/// <summary>A stored secret: its name and what uses it. The value never leaves the agent.</summary>
public sealed record SecretInfo(string Name, IReadOnlyList<string> UsedBy, string Source, DateTimeOffset Updated, DateTimeOffset? LastUsed)
{
    public static SecretInfo Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "name"),
        Json.Items(n?["usedBy"]).Select(Json.Str).Where(s => s is not null).Select(s => s!).ToList(),
        AgentEnvironment.S(n, "source"),
        DateTimeOffset.FromUnixTimeMilliseconds(Dashboard.L(n, "updatedAt")),
        Dashboard.D(n, "lastUsedAt") is { } t ? DateTimeOffset.FromUnixTimeMilliseconds((long)t) : null);
}

public sealed record MemoryNoteInfo(string Name, string Scope, string Summary, string? Path)
{
    public static MemoryNoteInfo Parse(JsonNode? n) => new(AgentEnvironment.S(n, "name"), AgentEnvironment.S(n, "scope"), AgentEnvironment.S(n, "summary"), Json.Str(n?["path"]));
}

public sealed record InstructionFileInfo(string Label, string Scope, string? Path)
{
    public static InstructionFileInfo Parse(JsonNode? n) => new(AgentEnvironment.S(n, "label"), AgentEnvironment.S(n, "scope"), Json.Str(n?["path"]));
}

/// <summary>One page of <c>models/gallery</c> results, or why the registry did not answer.</summary>
public sealed record GalleryPage(IReadOnlyList<GalleryModel> Models, bool HasMore, string? Error)
{
    public static GalleryPage Parse(JsonNode? n) => new(Json.Items(n?["models"]).Select(GalleryModel.Parse).ToList(), Json.Bool(n?["hasMore"]) ?? false, Json.Str(n?["error"]));
}

/// <summary>The versions of a gallery model that some runtime can download (<c>models/galleryTags</c>).</summary>
public sealed record GalleryTagList(IReadOnlyList<GalleryTag> Tags, string? Error)
{
    public static GalleryTagList Parse(JsonNode? n) => new(Json.Items(n?["tags"]).Select(GalleryTag.Parse).Where(t => t.Installs.Count > 0).ToList(), Json.Str(n?["error"]));
}

/// <summary>Installed skills and subagents (<c>skills/list</c>).</summary>
public sealed record SkillsOverview(bool Available, IReadOnlyList<SkillInfo> Skills, IReadOnlyList<SubagentInfo> Agents)
{
    public static SkillsOverview Parse(JsonNode? n) => new(Json.Bool(n?["available"]) ?? true, Json.Items(n?["skills"]).Select(SkillInfo.Parse).ToList(), Json.Items(n?["agents"]).Select(SubagentInfo.Parse).ToList());

    public string Summary => !this.Available
        ? "Skills are not available in this LocalPilot."
        : $"{this.Skills.Count(x => !x.Disabled)} of {this.Skills.Count} skills enabled · {this.Agents.Count} subagent{(this.Agents.Count == 1 ? string.Empty : "s")}. Disabled skills stay on disk; the agent no longer sees them.";
}

/// <summary>The job a <c>models/pull</c> started (null when the CLI did not report one).</summary>
public static class PullStarted
{
    public static string? JobId(JsonNode? n) => n?["job"] is JsonObject j ? Json.Str(j["id"]) : null;
}
