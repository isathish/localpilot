using System.Text.Json.Nodes;

namespace LocalPilot.Acp.Protocol;

/// <summary>A <c>session/update</c> notification, by its <c>sessionUpdate</c> kind.</summary>
public abstract record SessionUpdate(string SessionId)
{
    public static SessionUpdate Parse(JsonNode? p)
    {
        string sid = Json.Str(p?["sessionId"]) ?? string.Empty;
        var u = p?["update"];
        string kind = Json.Str(u?["sessionUpdate"]) ?? string.Empty;
        return kind switch
        {
            "agent_message_chunk" => new AgentMessageChunk(sid, BlockText(u?["content"])),
            "agent_thought_chunk" => new AgentThoughtChunk(sid, BlockText(u?["content"])),
            "user_message_chunk" => new UserMessageChunk(sid, BlockText(u?["content"])),
            "tool_call" => new ToolCallStarted(sid, ToolCallInfo.Parse(u)),
            "tool_call_update" => new ToolCallUpdated(sid, ToolCallInfo.Parse(u)),
            "plan" => new PlanUpdated(sid, Json.Items(u?["entries"]).Select(e => new PlanEntry(Json.Str(e?["content"]) ?? string.Empty, Json.Str(e?["status"]) ?? "pending", Json.Str(e?["priority"]) ?? "medium")).ToList()),
            "current_mode_update" => new CurrentModeChanged(sid, Json.Str(u?["currentModeId"]) ?? string.Empty),
            "available_commands_update" => new AvailableCommandsUpdated(sid, Json.Items(u?["availableCommands"]).Select(SlashCommand.Parse).Where(c => c.Name.Length > 0).ToList()),
            "config_option_update" or "config_options_update" => ConfigOptionsUpdated.Parse(sid, u?["configOptions"]),
            _ => new UnknownUpdate(sid, kind),
        };
    }

    /// <summary>The text of a content block (images and audio show as a placeholder).</summary>
    internal static string BlockText(JsonNode? block) => Json.Str(block?["type"]) switch
    {
        "text" => Json.Str(block?["text"]) ?? string.Empty,
        "resource_link" => $"@{Json.Str(block?["uri"])}",
        "resource" => Json.Str(block?["resource"]?["text"]) ?? $"@{Json.Str(block?["resource"]?["uri"])}",
        "image" => "[image]",
        "audio" => "[audio]",
        _ => string.Empty,
    };
}

public sealed record AgentMessageChunk(string SessionId, string Text) : SessionUpdate(SessionId);

public sealed record AgentThoughtChunk(string SessionId, string Text) : SessionUpdate(SessionId);

public sealed record UserMessageChunk(string SessionId, string Text) : SessionUpdate(SessionId);

public sealed record ToolCallStarted(string SessionId, ToolCallInfo Call) : SessionUpdate(SessionId);

public sealed record ToolCallUpdated(string SessionId, ToolCallInfo Call) : SessionUpdate(SessionId);

public sealed record PlanUpdated(string SessionId, IReadOnlyList<PlanEntry> Entries) : SessionUpdate(SessionId);

public sealed record CurrentModeChanged(string SessionId, string ModeId) : SessionUpdate(SessionId);

public sealed record UnknownUpdate(string SessionId, string Kind) : SessionUpdate(SessionId);

/// <summary>The chat's slash commands (ACP <c>available_commands_update</c>).</summary>
public sealed record AvailableCommandsUpdated(string SessionId, IReadOnlyList<SlashCommand> Commands) : SessionUpdate(SessionId);

/// <summary>The session's config options changed (after <c>/mode</c> or <c>/model</c>): the current mode and model.</summary>
public sealed record ConfigOptionsUpdated(string SessionId, string? ModeId, string? ModelId) : SessionUpdate(SessionId)
{
    public static ConfigOptionsUpdated Parse(string sessionId, JsonNode? options)
    {
        string? Value(string id) => Json.Str(Json.Items(options).FirstOrDefault(o => Json.Str(o?["id"]) == id)?["currentValue"]);
        return new ConfigOptionsUpdated(sessionId, Value("mode"), Value("model"));
    }
}

/// <summary>A slash command the agent offers: its name (no <c>/</c>), description and the input hint, if any.</summary>
public sealed record SlashCommand(string Name, string Description, string? Hint)
{
    public static SlashCommand Parse(JsonNode? c) => new(
        (Json.Str(c?["name"]) ?? string.Empty).TrimStart('/'),
        Json.Str(c?["description"]) ?? string.Empty,
        Json.Str(c?["input"]?["hint"]));
}

public sealed record PlanEntry(string Content, string Status, string Priority);

/// <summary>The fields of a tool call (on an update, only the ones that changed are set).</summary>
public sealed record ToolCallInfo(string ToolCallId, string? Title, string? Kind, string? Status, string? Content, IReadOnlyList<string> Locations, JsonNode? RawInput)
{
    /// <summary>LocalPilot's details of a finished call (<c>_meta.localpilot</c>: exit code, duration, tests); null when absent.</summary>
    public ToolDetails? Details { get; init; }

    public static ToolCallInfo Parse(JsonNode? u) => new(
        Json.Str(u?["toolCallId"]) ?? string.Empty,
        Json.Str(u?["title"]),
        Json.Str(u?["kind"]),
        Json.Str(u?["status"]),
        PermissionRequest.ContentText(u?["content"]),
        Json.Items(u?["locations"]).Select(l => Json.Str(l?["path"])).Where(p => p is not null).Select(p => p!).ToList(),
        u?["rawInput"]?.DeepClone())
    {
        Details = ToolDetails.Parse(u?["_meta"]?["localpilot"]),
    };
}
