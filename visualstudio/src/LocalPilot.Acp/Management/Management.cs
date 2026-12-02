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
    public const string SettingsGet = "_localpilot/settings/get";
    public const string SettingsSet = "_localpilot/settings/set";
    public const string McpList = "_localpilot/mcp/list";
    public const string McpAdd = "_localpilot/mcp/add";
    public const string McpRemove = "_localpilot/mcp/remove";
    public const string McpSetEnabled = "_localpilot/mcp/setEnabled";
    public const string SecretsList = "_localpilot/secrets/list";
    public const string SecretsSet = "_localpilot/secrets/set";
    public const string SecretsDelete = "_localpilot/secrets/delete";
    public const string MemoryList = "_localpilot/memory/list";
    public const string MemoryDelete = "_localpilot/memory/delete";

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

/// <summary>The settings the panel edits, as the CLI reads them.</summary>
public sealed record AgentSettings(string DefaultModel, IReadOnlyDictionary<string, string> Approvals, bool DangerousAlwaysAsk, int MaxIterations, bool MemoryEnabled, bool TelemetryEnabled, string ConfigFile)
{
    public static readonly string[] Kinds = ["terminal", "write", "delete", "network", "mcp"];

    public static AgentSettings Parse(JsonNode? n) => new(
        AgentEnvironment.S(n, "defaultModel"),
        Kinds.ToDictionary(k => k, k => Json.Str(n?["approvals"]?[k]) ?? "ask"),
        Json.Bool(n?["dangerousAlwaysAsk"]) ?? true, Dashboard.I(n, "maxIterations"), Json.Bool(n?["memoryEnabled"]) ?? true, Json.Bool(n?["telemetryEnabled"]) ?? true, AgentEnvironment.S(n, "configFile"));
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

    /// <summary>The preset the levels match (terminal, write, delete and network decide, as in VS Code), or null.</summary>
    public static string? Match(IReadOnlyDictionary<string, string> levels) =>
        All.FirstOrDefault(p => new[] { "terminal", "write", "delete", "network" }.All(k => levels.GetValueOrDefault(k) == p.Levels[k])).Id;

    private static IReadOnlyDictionary<string, string> Levels(string terminal, string write, string delete, string network, string mcp) =>
        new Dictionary<string, string> { ["terminal"] = terminal, ["write"] = write, ["delete"] = delete, ["network"] = network, ["mcp"] = mcp };
}

public sealed record McpServerInfo(string Name, string Source, string? File, string Transport, string Target, bool Enabled)
{
    public static McpServerInfo Parse(JsonNode? n) => new(AgentEnvironment.S(n, "name"), AgentEnvironment.S(n, "source"), Json.Str(n?["file"]), AgentEnvironment.S(n, "transport"), AgentEnvironment.S(n, "target"), Json.Bool(n?["enabled"]) ?? true);

    /// <summary>Only the user and project files can be changed from here (policy, setting and plugin servers cannot).</summary>
    public bool Editable => this.Source is "user" or "project";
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
