using System.Globalization;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Management;

/// <summary>A section of the LocalPilot Settings page: its id, title and KnownMonikers image name.</summary>
public sealed record SettingsSection(string Id, string Title, string Icon);

/// <summary>An approval kind of the Agent &amp; approvals section.</summary>
public sealed record ApprovalKind(string Kind, string Label, string Detail);

/// <summary>
/// The LocalPilot Settings page's sections and texts, shared by the Visual Studio and SSMS pages (pure, unit-tested):
/// what each management result says, in the words of VS Code's Settings page.
/// </summary>
public static class SettingsText
{
    /// <summary>The sections, in VS Code's order.</summary>
    public static readonly IReadOnlyList<SettingsSection> Sections =
    [
        new("dashboard", "Dashboard", "BarChart"),
        new("providers", "Providers", "CloudServer"),
        new("models", "Models", "NeuralNetwork"),
        new("gallery", "Model gallery", "Gallery"),
        new("approvals", "Agent & approvals", "UACShield"),
        new("skills", "Skills & subagents", "Library"),
        new("mcp", "MCP servers", "ServerSettings"),
        new("secrets", "Secrets", "Lock"),
        new("memory", "Memory & history", "History"),
        new("advanced", "Advanced", "Settings"),
    ];

    public static readonly IReadOnlyList<ApprovalKind> ApprovalKinds =
    [
        new("terminal", "Terminal commands", "Builds, tests and other commands the agent runs"),
        new("write", "File edits", "Creating and changing files"),
        new("delete", "Deletes", "Removing files and folders"),
        new("network", "Network", "Web search and fetching pages"),
        new("mcp", "MCP tools", "Tools of your MCP servers"),
    ];

    /// <summary>The registries the Model gallery searches.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> GallerySources =
    [
        ("ollama", "Ollama library"),
        ("docker", "Docker Hub (ai/)"),
        ("huggingface", "Hugging Face (GGUF)"),
    ];

    /// <summary>The levels an approval kind can have (Allow safe commands only for terminal commands).</summary>
    public static IReadOnlyList<(string Key, string Text)> Levels(bool terminal) => terminal
        ? [("ask", "Ask"), ("safe", "Allow safe commands"), ("always", "Allow"), ("never", "Block")]
        : [("ask", "Ask"), ("always", "Allow"), ("never", "Block")];

    /// <summary>The method a section needs beyond <see cref="ManageMethods.Required"/> (an older CLI may not have it).</summary>
    public static string? SectionMethod(string id) => id switch
    {
        "gallery" => ManageMethods.ModelsGallery,
        "skills" => ManageMethods.SkillsList,
        _ => null,
    };

    /// <summary>Bullets for a typed secret (at most 40), so the value is never shown.</summary>
    public static string Mask(string? s) => new('•', Math.Min((s ?? string.Empty).Length, 40));

    public static string DashboardSummary(Dashboard d, CultureInfo c) => d.Available
        ? $"{d.Runs.ToString("N0", c)} runs · {d.Done} done · {d.Stopped} stopped · {d.Failed} failed (last {d.Days} days)"
        : "Usage is recorded when telemetry is on (Agent & approvals).";

    public static string DashboardTokens(Dashboard d, CultureInfo c) =>
        $"{d.PromptTokens.ToString("N0", c)} tokens in · {d.CompletionTokens.ToString("N0", c)} out · {d.ModelCalls.ToString("N0", c)} model calls{(d.TokPerSec > 0 ? $" · {d.TokPerSec.ToString("0.#", c)} tok/s" : string.Empty)}";

    public static string DashboardTools(Dashboard d, CultureInfo c) => $"{d.ToolCalls.ToString("N0", c)} tool calls";

    public static string DashboardModel(DashboardModel m, CultureInfo c) =>
        $"{m.Calls} calls · {(m.PromptTokens + m.CompletionTokens).ToString("N0", c)} tokens{(m.CostUsd is { } usd ? $" · ${usd:0.00}" : m.Remote ? " · price unknown" : " · local")}";

    public static string ProviderDetail(ProviderInfo p) => $"{p.Id} · {p.Type} · {p.BaseUrl}{(p.Cloud ? " · cloud" : string.Empty)}";

    /// <summary>A provider works (reachable, with its key when it needs one).</summary>
    public static bool ProviderOk(ProviderInfo p) => p.Enabled && p.Reachable == true && (p.KeySource == "none" || p.KeyOk);

    public static string PresetLabel(ProviderPresetInfo p) =>
        $"{p.Label} ({p.Group switch { "local" => "On this machine", "cloud" => "Cloud API (your key)", _ => "Gateway" }})";

    public static string ModelDetail(ModelEntry m) => $"{m.ProviderId}{(m.Remote ? " · cloud" : " · local")}";

    /// <summary>What a finished download says: ready, stopped or why it failed.</summary>
    public static string DownloadOutcome(string name, ModelJobInfo? job) => job?.Status switch
    {
        "error" => $"{name}: {job.Error ?? job.Detail}",
        "cancelled" => $"{name}: download stopped.",
        _ => $"{name} is ready.",
    };

    public static string McpSource(string source) => source switch
    {
        "user" => "Your servers file",
        "project" => "This project (.mcp.json)",
        "managed" => "Organization policy",
        "settings" => "VS Code setting",
        "plugin" => "Plugin",
        _ => source,
    };

    public static string SecretUsedBy(SecretInfo s) => s.UsedBy.Count > 0 ? $"Used by {string.Join(", ", s.UsedBy)}" : "Not used";

    public static string SecretChanged(SecretInfo s, CultureInfo c) =>
        $"Changed {s.Updated.LocalDateTime.ToString("g", c)}{(s.LastUsed is { } u ? $" · used {u.LocalDateTime.ToString("g", c)}" : string.Empty)}";

    /// <summary>The secret store line of <c>secrets/list</c>: where the secrets are and how they are protected, or why it is locked.</summary>
    public static string SecretStore(JsonNode? n)
    {
        bool locked = Json.Bool(n?["locked"]) ?? false;
        return locked
            ? $"The secret store is locked: {Json.Str(n?["error"]) ?? "unknown reason"}"
            : $"{Dashboard.I(n, "count")} secret(s) in {Json.Str(n?["file"])} · {Json.Str(n?["cipher"])}, unlocked by {Json.Str(n?["unlockedBy"])}. Values are never shown.";
    }

    public static string MemoryDetail(MemoryNoteInfo n) => $"{(n.Scope == "global" ? "Every project" : "This project")} · {n.Summary}";

    public static string SkillDetail(SkillInfo s) =>
        $"{s.SourceLabel}{(s.Disabled ? " · disabled" : string.Empty)}{(s.AlwaysEnabled ? " · always on (organization)" : string.Empty)}";

    /// <summary>What the organization's policy decides, or empty.</summary>
    public static string LockNote(AgentSettings s) => s.Locked.Count + s.DisabledOptions.Count == 0
        ? string.Empty
        : "Your organization's policy decides some of these: " + string.Join("; ", s.Locked.Select(kv => $"{kv.Key}: {kv.Value}").Concat(s.DisabledOptions.Select(kv => $"{kv.Key} cannot be {string.Join(" or ", kv.Value)}")));

    /// <summary>A setting's value as the JSON <c>settings/set</c> takes.</summary>
    public static JsonNode? SettingValue(object value) => value switch
    {
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        _ => JsonValue.Create(value.ToString()),
    };
}
