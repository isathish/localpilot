using System.Globalization;
using System.Text.Json.Nodes;

namespace LocalPilot.Acp.Protocol;

/// <summary>
/// A chat event from LocalPilot (<c>_localpilot/session/event</c>, sent because the client asked for them in
/// <c>initialize</c>): the context meter, usage of a turn, background workers, a prepared plan, steering, and notes such
/// as compaction, memory, a model fallback or a self-healing step.
/// </summary>
public abstract record ChatEvent(string SessionId)
{
    public static ChatEvent Parse(JsonNode? p)
    {
        string sid = Json.Str(p?["sessionId"]) ?? string.Empty;
        var e = p?["event"];
        string kind = Json.Str(e?["kind"]) ?? string.Empty;
        switch (kind)
        {
            case "context":
                return new ContextEvent(sid, Num(e?["contextTokens"]), Num(e?["contextWindow"]));
            case "usage":
                return new UsageEvent(
                    sid,
                    Num(e?["in"]),
                    Num(e?["out"]),
                    Num(e?["cached"]),
                    Dbl(e?["costUsd"]),
                    Json.Bool(e?["estimated"]) ?? false,
                    e?["durationMs"] is null ? null : Num(e?["durationMs"]),
                    Json.Str(e?["model"]),
                    Dbl(e?["totalCostUsd"]),
                    e?["totalTokens"] is null ? null : Num(e?["totalTokens"]),
                    e?["contextTokens"] is null ? null : Num(e?["contextTokens"]));
            case "worker":
                return new WorkerEvent(sid, Json.Str(e?["childId"]) ?? string.Empty, Json.Str(e?["status"]), Json.Str(e?["agent"]), Json.Str(e?["label"]), Json.Str(e?["activity"]), Json.Str(e?["error"]), Json.Str(e?["model"]));
            case "plan_ready":
                return new PlanReadyEvent(sid, Json.Str(e?["title"]) ?? "Plan", Json.Str(e?["summary"]) ?? string.Empty, Json.Str(e?["file"]) ?? string.Empty, Json.Items(e?["steps"]).Select(Json.Str).Where(s => s is not null).Select(s => s!).ToList());
            case "steer":
                return new SteerDeliveredEvent(sid, Json.Items(e?["ids"]).Select(Json.Str).Where(s => s is not null).Select(s => s!).ToList());
            case "steer_leftover":
                return new SteerLeftoverEvent(sid, Json.Items(e?["texts"]).Select(Json.Str).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList());
            case "recovery":
                return new RecoveryEvent(sid, Json.Str(e?["id"]) ?? string.Empty, RecoveryText(e), Json.Str(e?["outcome"]) is "failed" or "blocked" or "escalated");
            default:
                string? note = NoteText(kind, e);
                return note is null ? new UnknownChatEvent(sid, kind) : new NoteEvent(sid, kind, note, kind == "budget" && Json.Str(e?["level"]) == "stop");
        }
    }

    /// <summary>A one-line note for the conversation, or null for an event that is not a note.</summary>
    internal static string? NoteText(string kind, JsonNode? e)
    {
        switch (kind)
        {
            case "compaction":
                return $"Compacted the conversation: {Tokens(Num(e?["before"]))} → {Tokens(Num(e?["after"]))} tokens ({Num(e?["removed"])} older messages summarized).";
            case "memory":
                var saved = Json.Items(e?["saved"]).Select(Json.Str).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                return saved.Count == 0 ? null : $"Saved to memory: {string.Join("; ", saved)}";
            case "route":
                string why = Json.Str(e?["reason"]) ?? string.Empty;
                return $"Answered by {Json.Str(e?["usedName"]) ?? Json.Str(e?["used"])} instead of {Json.Str(e?["wanted"])}{(why.Length > 0 ? $": {why}" : string.Empty)}.";
            case "retry":
                string msg = Json.Str(e?["message"]) ?? string.Empty;
                return $"The model did not answer; retrying ({Num(e?["attempt"])} of {Num(e?["max"])}){(msg.Length > 0 ? $": {msg}" : string.Empty)}.";
            case "budget":
                return Json.Str(e?["message"]) ?? "A spending limit was reached.";
            case "auto_mode":
                return $"Auto → {Json.Str(e?["label"]) ?? Json.Str(e?["mode"])}: {Json.Str(e?["reason"])}";
            default:
                return null;
        }
    }

    private static string RecoveryText(JsonNode? e)
    {
        string title = Json.Str(e?["title"]) ?? "Self-healing";
        string phase = Json.Str(e?["phase"]) ?? string.Empty;
        string? decision = Json.Str(e?["decision"]);
        string? outcome = Json.Str(e?["outcome"]);
        string? cause = Json.Str(e?["rootCause"]);
        int attempt = Num(e?["attempt"]);
        int max = Num(e?["max"]);
        var parts = new List<string> { $"Self-healing · {title}" };
        if (phase.Length > 0)
        {
            parts.Add(attempt > 0 && max > 0 ? $"{phase} (attempt {attempt} of {max})" : phase);
        }

        if (!string.IsNullOrEmpty(decision) && !parts.Contains(decision!))
        {
            parts.Add(decision);
        }

        if (!string.IsNullOrEmpty(outcome) && !parts.Contains(outcome!))
        {
            parts.Add(outcome);
        }

        string line = string.Join(" · ", parts);
        return string.IsNullOrEmpty(cause) ? line : $"{line}\nRoot cause: {cause}";
    }

    internal static int Num(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) && !double.IsNaN(d) ? (int)Math.Min(int.MaxValue, Math.Max(int.MinValue, d)) : 0;

    internal static double? Dbl(JsonNode? n) => n is JsonValue v && v.TryGetValue(out double d) ? d : null;

    /// <summary>1234 → "1.2k", 1234567 → "1.2M".</summary>
    public static string Tokens(long n) => n >= 1_000_000 ? (n / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M"
        : n >= 1_000 ? (n / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        : n.ToString(CultureInfo.InvariantCulture);

    /// <summary>US dollars as the chat shows them: "$0.0042", "$1.25", "&lt;$0.0001".</summary>
    public static string Usd(double v) => v <= 0 ? "$0" : v < 0.0001 ? "<$0.0001" : v < 0.01 ? "$" + v.ToString("0.0000", CultureInfo.InvariantCulture) : "$" + v.ToString("0.00", CultureInfo.InvariantCulture);
}

/// <summary>The prompt size against the model's window (the context meter).</summary>
public sealed record ContextEvent(string SessionId, int Used, int Window) : ChatEvent(SessionId);

/// <summary>What a finished turn used: tokens, cost, time, model, and the chat's totals.</summary>
public sealed record UsageEvent(string SessionId, int In, int Out, int Cached, double? CostUsd, bool Estimated, int? DurationMs, string? Model, double? TotalCostUsd, int? TotalTokens, int? ContextTokens) : ChatEvent(SessionId)
{
    /// <summary>"1.2k in · 300 out · $0.0042 · 8.2 s · model" for the line under the answer.</summary>
    public string Summary
    {
        get
        {
            string approx = this.Estimated ? "~" : string.Empty;
            var parts = new List<string> { $"{approx}{Tokens(this.In)} in", $"{approx}{Tokens(this.Out)} out" };
            if (this.Cached > 0)
            {
                parts.Add($"{Tokens(this.Cached)} cached");
            }

            if (this.CostUsd is double c)
            {
                parts.Add(Usd(c));
            }

            if (this.DurationMs is int ms)
            {
                parts.Add(ms >= 60_000 ? $"{ms / 60_000} min {ms % 60_000 / 1000} s" : (ms / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " s");
            }

            if (!string.IsNullOrEmpty(this.Model))
            {
                parts.Add(this.Model!);
            }

            return string.Join(" · ", parts);
        }
    }
}

/// <summary>A background worker (subagent) started, reported what it is doing, or ended (done, failed, stopped).</summary>
public sealed record WorkerEvent(string SessionId, string ChildId, string? Status, string? Agent, string? Label, string? Activity, string? Error, string? Model) : ChatEvent(SessionId);

/// <summary>Plan mode produced a checklist, saved as a plan file: the "Prepared plan" card with Build.</summary>
public sealed record PlanReadyEvent(string SessionId, string Title, string Summary, string File, IReadOnlyList<string> Steps) : ChatEvent(SessionId);

/// <summary>The loop read steering messages (by the ids <c>_localpilot/session/steer</c> returned).</summary>
public sealed record SteerDeliveredEvent(string SessionId, IReadOnlyList<string> Ids) : ChatEvent(SessionId);

/// <summary>The turn ended before it read these steering messages: they go out as the next prompt.</summary>
public sealed record SteerLeftoverEvent(string SessionId, IReadOnlyList<string> Texts) : ChatEvent(SessionId);

/// <summary>A self-healing card (one per task, updated in place by <see cref="Id"/>).</summary>
public sealed record RecoveryEvent(string SessionId, string Id, string Text, bool IsError) : ChatEvent(SessionId);

/// <summary>A one-line note for the conversation (compaction, memory, fallback, retry, budget, Auto's pick).</summary>
public sealed record NoteEvent(string SessionId, string Kind, string Text, bool IsError) : ChatEvent(SessionId);

public sealed record UnknownChatEvent(string SessionId, string Kind) : ChatEvent(SessionId);

/// <summary>A turn the chat can go back to (<c>_localpilot/session/turns</c>).</summary>
public sealed record ChatTurn(int N, int Index, string Prompt, bool HasCheckpoint, int Files)
{
    public static ChatTurn Parse(JsonNode? n) => new(Json.Int(n?["n"]) ?? 0, Json.Int(n?["index"]) ?? -1, Json.Str(n?["prompt"]) ?? string.Empty, Json.Bool(n?["checkpoint"]) ?? false, Json.Int(n?["files"]) ?? 0);
}

/// <summary>What a restore did (<c>_localpilot/session/rewind</c>), and the prompt of that turn for the composer.</summary>
public sealed record RewindResult(bool Ok, string Message, string Prompt)
{
    public static RewindResult Parse(JsonNode? n) => new(Json.Bool(n?["ok"]) ?? false, Json.Str(n?["message"]) ?? string.Empty, Json.Str(n?["prompt"]) ?? string.Empty);
}

/// <summary>An entry of the composer's <c>@</c> menu: a file, a folder, <c>@codebase</c>-like context or a URL.</summary>
public sealed record MentionItem(string Ref, string Label, string Detail, string Kind)
{
    public static MentionItem Parse(JsonNode? n) => new(Json.Str(n?["ref"]) ?? string.Empty, Json.Str(n?["label"]) ?? string.Empty, Json.Str(n?["detail"]) ?? string.Empty, Json.Str(n?["kind"]) ?? "file");
}

/// <summary>A chat whose title or messages match a search (<c>_localpilot/session/search</c>).</summary>
public sealed record ChatSearchHit(string SessionId, string Title, DateTimeOffset UpdatedAt, string Snippet, bool Pinned)
{
    public static ChatSearchHit Parse(JsonNode? n) => new(
        Json.Str(n?["sessionId"]) ?? string.Empty,
        Json.Str(n?["title"]) ?? "Chat",
        DateTimeOffset.FromUnixTimeMilliseconds(n?["updatedAt"] is JsonValue v && v.TryGetValue(out double ms) ? (long)ms : 0),
        Json.Str(n?["snippet"]) ?? string.Empty,
        Json.Bool(n?["pinned"]) ?? false);
}

/// <summary>A finished tool call's details (<c>_meta.localpilot</c>): exit code, duration, a test run's counts.</summary>
public sealed record ToolDetails(int? ExitCode, int? DurationMs, int Passed, int Failed, int Skipped, string Runner, IReadOnlyList<string> Failures, bool IsTestRun)
{
    public static ToolDetails? Parse(JsonNode? meta)
    {
        if (meta is not JsonObject)
        {
            return null;
        }

        var tests = meta["tests"];
        return new ToolDetails(
            meta["exitCode"] is JsonValue ec && ec.TryGetValue(out double code) ? (int)code : null,
            meta["durationMs"] is JsonValue dm && dm.TryGetValue(out double ms) ? (int)ms : null,
            Json.Int(tests?["passed"]) ?? 0,
            Json.Int(tests?["failed"]) ?? 0,
            Json.Int(tests?["skipped"]) ?? 0,
            Json.Str(tests?["runner"]) ?? string.Empty,
            Json.Items(tests?["failures"]).Select(f =>
            {
                string name = Json.Str(f?["name"]) ?? "test";
                string? file = Json.Str(f?["file"]);
                int? line = Json.Int(f?["line"]);
                string? message = Json.Str(f?["message"]);
                string where = file is null ? string.Empty : line is null ? $" ({file})" : $" ({file}:{line})";
                return message is null ? $"{name}{where}" : $"{name}{where}: {message}";
            }).ToList(),
            tests is JsonObject);
    }

    /// <summary>"exit 1 · 6 passed · 1 failed · 2.1 s".</summary>
    public string Badge
    {
        get
        {
            var parts = new List<string>();
            if (this.ExitCode is int c)
            {
                parts.Add($"exit {c}");
            }

            if (this.IsTestRun)
            {
                parts.Add($"{this.Passed} passed");
                if (this.Failed > 0)
                {
                    parts.Add($"{this.Failed} failed");
                }

                if (this.Skipped > 0)
                {
                    parts.Add($"{this.Skipped} skipped");
                }
            }

            if (this.DurationMs is int ms && ms >= 100)
            {
                parts.Add((ms / 1000d).ToString("0.0", CultureInfo.InvariantCulture) + " s");
            }

            return string.Join(" · ", parts);
        }
    }
}
