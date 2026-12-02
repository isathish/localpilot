using System.Text.Json.Nodes;

namespace LocalPilot.Acp.Protocol;

/// <summary>Method names of the Agent Client Protocol (https://agentclientprotocol.com), version 1.</summary>
public static class AcpMethods
{
    public const int ProtocolVersion = 1;
    public const string Initialize = "initialize";
    public const string SessionNew = "session/new";
    public const string SessionLoad = "session/load";
    public const string SessionPrompt = "session/prompt";
    public const string SessionCancel = "session/cancel";
    public const string SessionSetMode = "session/set_mode";
    public const string SessionSetModel = "session/set_model";
    public const string SessionUpdate = "session/update";
    public const string RequestPermission = "session/request_permission";
    public const string ReadTextFile = "fs/read_text_file";
    public const string WriteTextFile = "fs/write_text_file";

    /// <summary>LocalPilot's extension methods (ACP reserves names starting with <c>_</c> for extensions).</summary>
    public const string SessionList = "_localpilot/session/list";
    public const string SessionRename = "_localpilot/session/rename";
    public const string SessionDelete = "_localpilot/session/delete";
    public const string CodePlan = "_localpilot/code/plan";

    /// <summary>Editor features the CLI serves for editors (src/cli/acpEditor.ts): see <see cref="Editor.EditorRequests"/>.</summary>
    public const string Complete = "_localpilot/complete";
    public const string Edit = "_localpilot/edit";
    public const string CommitMessage = "_localpilot/commitMessage";
    /// <summary>Chat events (a notification, sent to clients that set <c>clientCapabilities._meta.localpilot.events</c>).</summary>
    public const string SessionEvent = "_localpilot/session/event";
    public const string SessionSteer = "_localpilot/session/steer";
    public const string SessionUnsteer = "_localpilot/session/unsteer";
    public const string SessionStopWorker = "_localpilot/session/stopWorker";
    public const string SessionTurns = "_localpilot/session/turns";
    public const string SessionRewind = "_localpilot/session/rewind";
    public const string SessionPin = "_localpilot/session/pin";
    public const string SessionExport = "_localpilot/session/export";
    public const string SessionSearch = "_localpilot/session/search";
    public const string MentionsSearch = "_localpilot/mentions/search";
}

/// <summary>What the agent said about itself in <c>initialize</c>.</summary>
public sealed record AgentInfo(int ProtocolVersion, string Name, string Title, string Version, bool LoadSession, bool EmbeddedContext, bool Images)
{
    /// <summary>The extension methods the agent serves (<c>agentCapabilities._meta.localpilot.methods</c>); empty for an older CLI.</summary>
    public IReadOnlyList<string> Extensions { get; init; } = Array.Empty<string>();

    /// <summary>Whether the agent advertises slash commands (<c>available_commands_update</c>).</summary>
    public bool SlashCommands { get; init; }

    public bool Supports(string method) => this.Extensions.Contains(method, StringComparer.Ordinal);

    public static AgentInfo Parse(JsonNode? result)
    {
        var caps = result?["agentCapabilities"];
        var info = result?["agentInfo"];
        return new AgentInfo(
            Json.Int(result?["protocolVersion"]) ?? 0,
            Json.Str(info?["name"]) ?? string.Empty,
            Json.Str(info?["title"]) ?? Json.Str(info?["name"]) ?? "Agent",
            Json.Str(info?["version"]) ?? string.Empty,
            Json.Bool(caps?["loadSession"]) ?? false,
            Json.Bool(caps?["promptCapabilities"]?["embeddedContext"]) ?? false,
            Json.Bool(caps?["promptCapabilities"]?["image"]) ?? false)
        {
            Extensions = Json.Items(caps?["_meta"]?["localpilot"]?["methods"]).Select(Json.Str).Where(m => m is not null).Select(m => m!).ToList(),
            SlashCommands = Json.Bool(caps?["_meta"]?["localpilot"]?["slashCommands"]) ?? false,
        };
    }
}

public sealed record SessionMode(string Id, string Name, string? Description);

/// <summary>
/// What Apply on a code block does to a file (the agent's <c>planCodeApply</c>): create, replace, merge (lines
/// <see cref="From"/>..<see cref="To"/>, 0-based), partial (a fragment it cannot place) or same.
/// </summary>
public sealed record CodePlan(string Kind, string? Text, int From, int To)
{
    public static CodePlan Parse(JsonNode? n) => new(Json.Str(n?["kind"]) ?? "partial", Json.Str(n?["text"]), Json.Int(n?["from"]) ?? 0, Json.Int(n?["to"]) ?? 0);

    /// <summary>Without the agent's planner (an older CLI): the block becomes the whole file.</summary>
    public static CodePlan Fallback(string? current, string code)
    {
        string text = code.EndsWith('\n') ? code : code + "\n";
        return current is null ? new("create", text, 0, 0) : current.TrimEnd() == code.TrimEnd() ? new("same", null, 0, 0) : new("replace", text, 0, 0);
    }
}

/// <summary>A saved chat of a folder (<c>_localpilot/session/list</c>).</summary>
public sealed record SavedChat(string SessionId, string Title, DateTimeOffset UpdatedAt, int MessageCount, bool Pinned)
{
    public static SavedChat Parse(JsonNode? n) => new(
        Json.Str(n?["sessionId"]) ?? string.Empty,
        Json.Str(n?["title"]) ?? "Chat",
        DateTimeOffset.FromUnixTimeMilliseconds(n?["updatedAt"] is JsonValue v && v.TryGetValue(out double ms) ? (long)ms : 0),
        Json.Int(n?["messageCount"]) ?? 0,
        Json.Bool(n?["pinned"]) ?? false);
}

public sealed record ModelChoice(string Id, string Name);

/// <summary>The modes and models a session offers (from <c>session/new</c> or <c>session/load</c>).</summary>
public sealed record SessionState(string? SessionId, IReadOnlyList<SessionMode> Modes, string? CurrentModeId, IReadOnlyList<ModelChoice> Models, string? CurrentModelId)
{
    public static SessionState Parse(JsonNode? result, string? sessionId = null)
    {
        var modes = new List<SessionMode>();
        foreach (var m in Json.Items(result?["modes"]?["availableModes"]))
        {
            string? id = Json.Str(m?["id"]);
            if (id is not null)
            {
                modes.Add(new SessionMode(id, Json.Str(m?["name"]) ?? id, Json.Str(m?["description"])));
            }
        }

        var models = new List<ModelChoice>();
        foreach (var m in Json.Items(result?["models"]?["availableModels"]))
        {
            string? id = Json.Str(m?["modelId"]);
            if (id is not null)
            {
                models.Add(new ModelChoice(id, Json.Str(m?["name"]) ?? id));
            }
        }

        return new SessionState(
            Json.Str(result?["sessionId"]) ?? sessionId,
            modes,
            Json.Str(result?["modes"]?["currentModeId"]),
            models,
            Json.Str(result?["models"]?["currentModelId"]));
    }
}

/// <summary>Why a prompt turn ended.</summary>
public enum StopReason
{
    EndTurn,
    MaxTokens,
    MaxTurnRequests,
    Refusal,
    Cancelled,
    Unknown,
}

public static class StopReasons
{
    public static StopReason Parse(string? s) => s switch
    {
        "end_turn" => StopReason.EndTurn,
        "max_tokens" => StopReason.MaxTokens,
        "max_turn_requests" => StopReason.MaxTurnRequests,
        "refusal" => StopReason.Refusal,
        "cancelled" => StopReason.Cancelled,
        _ => StopReason.Unknown,
    };
}

/// <summary>An option of a permission request.</summary>
public sealed record PermissionOption(string OptionId, string Name, string Kind)
{
    public bool IsAllow => this.Kind.StartsWith("allow", StringComparison.Ordinal);

    public bool IsAlways => this.Kind.EndsWith("always", StringComparison.Ordinal);
}

/// <summary><c>session/request_permission</c>: the agent asks before an edit, command, network call or MCP tool.</summary>
public sealed record PermissionRequest(string SessionId, string ToolCallId, string Title, string Kind, string? Detail, IReadOnlyList<PermissionOption> Options)
{
    public static PermissionRequest Parse(JsonNode? p)
    {
        var call = p?["toolCall"];
        var options = new List<PermissionOption>();
        foreach (var o in Json.Items(p?["options"]))
        {
            string? id = Json.Str(o?["optionId"]);
            if (id is not null)
            {
                options.Add(new PermissionOption(id, Json.Str(o?["name"]) ?? id, Json.Str(o?["kind"]) ?? id));
            }
        }

        return new PermissionRequest(
            Json.Str(p?["sessionId"]) ?? string.Empty,
            Json.Str(call?["toolCallId"]) ?? string.Empty,
            Json.Str(call?["title"]) ?? "Allow this action?",
            Json.Str(call?["kind"]) ?? "other",
            ContentText(call?["content"]),
            options);
    }

    /// <summary>The first option of a kind (allow_once, allow_always, reject_once, reject_always).</summary>
    public PermissionOption? Option(string kind) => this.Options.FirstOrDefault(o => o.Kind == kind);

    /// <summary>The text of tool-call content blocks (<c>[{type:"content", content:{type:"text", text}}]</c>, diffs as unified text).</summary>
    internal static string? ContentText(JsonNode? content)
    {
        var parts = new List<string>();
        foreach (var c in Json.Items(content))
        {
            string? type = Json.Str(c?["type"]);
            if (type == "content" && Json.Str(c?["content"]?["type"]) == "text")
            {
                parts.Add(Json.Str(c?["content"]?["text"]) ?? string.Empty);
            }
            else if (type == "diff")
            {
                parts.Add($"{Json.Str(c?["path"])}\n--- old\n{Json.Str(c?["oldText"])}\n+++ new\n{Json.Str(c?["newText"])}");
            }
            else if (type == "terminal")
            {
                parts.Add($"[terminal {Json.Str(c?["terminalId"])}]");
            }
        }

        return parts.Count == 0 ? null : string.Join("\n", parts);
    }
}

/// <summary>The user's answer to a permission request: an option, or cancelled (the turn was stopped).</summary>
public sealed record PermissionOutcome(string? OptionId)
{
    public static PermissionOutcome Cancelled { get; } = new((string?)null);

    public static PermissionOutcome Selected(string optionId) => new(optionId);

    public JsonNode ToJson() => this.OptionId is null
        ? new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } }
        : new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = this.OptionId } };
}

/// <summary>Small helpers for reading <see cref="JsonNode"/> trees without exceptions.</summary>
internal static class Json
{
    public static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue(out int i) ? i : null;

    public static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue(out bool b) ? b : null;

    public static IEnumerable<JsonNode?> Items(JsonNode? n) => n is JsonArray a ? a : Enumerable.Empty<JsonNode?>();
}
