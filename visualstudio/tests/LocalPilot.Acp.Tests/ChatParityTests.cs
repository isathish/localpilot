using System.Text.Json.Nodes;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using Xunit;

namespace LocalPilot.Acp.Tests;

/// <summary>The chat events, queue, workers and tool details behind the Visual Studio chat's parity features.</summary>
public class ChatParityTests
{
    private static ChatSession Started(string sid = "s1")
    {
        var chat = new ChatSession();
        chat.Reset(new SessionState(sid, Array.Empty<SessionMode>(), null, Array.Empty<ModelChoice>(), null));
        return chat;
    }

    private static ChatEvent Event(string json, string sid = "s1") =>
        ChatEvent.Parse(new JsonObject { ["sessionId"] = sid, ["event"] = JsonNode.Parse(json) });

    [Fact]
    public void ParsesEveryEventKind()
    {
        Assert.Equal(new ContextEvent("s1", 900, 4096), Event("""{"kind":"context","contextTokens":900,"contextWindow":4096}"""));
        var usage = Assert.IsType<UsageEvent>(Event("""{"kind":"usage","in":1200,"out":300,"cached":0,"costUsd":0.0042,"durationMs":8200,"model":"openai/gpt","totalCostUsd":0.02,"totalTokens":5900}"""));
        Assert.Equal("1.2k in · 300 out · $0.0042 · 8.2 s · openai/gpt", usage.Summary);
        Assert.Equal("~10 in · ~2 out", Assert.IsType<UsageEvent>(Event("""{"kind":"usage","in":10,"out":2,"estimated":true}""")).Summary);
        var w = Assert.IsType<WorkerEvent>(Event("""{"kind":"worker","childId":"k1","status":"running","agent":"coder","label":"Fix the parser"}"""));
        Assert.Equal(("k1", "coder", "Fix the parser"), (w.ChildId, w.Agent, w.Label));
        var plan = Assert.IsType<PlanReadyEvent>(Event("""{"kind":"plan_ready","title":"Parser","summary":"Add it","file":"/ws/.localpilot/plans/p.plan.md","steps":["a","b"]}"""));
        Assert.Equal(2, plan.Steps.Count);
        Assert.Equal(new[] { "x" }, Assert.IsType<SteerDeliveredEvent>(Event("""{"kind":"steer","ids":["x"],"count":1}""")).Ids);
        Assert.Equal(new[] { "left" }, Assert.IsType<SteerLeftoverEvent>(Event("""{"kind":"steer_leftover","texts":["left"," "]}""")).Texts);
        Assert.StartsWith("Compacted the conversation: 9k → 2k tokens", Assert.IsType<NoteEvent>(Event("""{"kind":"compaction","before":9000,"after":2000,"removed":12}""")).Text);
        Assert.Equal("Saved to memory: Uses pnpm", Assert.IsType<NoteEvent>(Event("""{"kind":"memory","saved":["Uses pnpm"]}""")).Text);
        Assert.Equal("Answered by Qwen instead of gpt: not reachable.", Assert.IsType<NoteEvent>(Event("""{"kind":"route","wanted":"gpt","used":"q","usedName":"Qwen","reason":"not reachable"}""")).Text);
        Assert.True(Assert.IsType<NoteEvent>(Event("""{"kind":"budget","level":"stop","message":"Budget reached"}""")).IsError);
        Assert.Equal("Auto → Review: asks for a review", Assert.IsType<NoteEvent>(Event("""{"kind":"auto_mode","mode":"ask","specialist":"review","label":"Review","reason":"asks for a review"}""")).Text);
        var rec = Assert.IsType<RecoveryEvent>(Event("""{"kind":"recovery","id":"r1","phase":"fixing","title":"TS2345 in a.ts","attempt":1,"max":3,"rootCause":"wrong type"}"""));
        Assert.Equal("Self-healing · TS2345 in a.ts · fixing (attempt 1 of 3)\nRoot cause: wrong type", rec.Text);
        Assert.IsType<UnknownChatEvent>(Event("""{"kind":"something-new"}"""));
    }

    [Fact]
    public void ToolDetailsMakeTheBadge()
    {
        var d = ToolDetails.Parse(JsonNode.Parse("""{"exitCode":1,"durationMs":2100,"tests":{"passed":6,"failed":1,"skipped":0,"runner":"jest","failures":[{"name":"adds","file":"a.test.ts","line":3,"message":"expected 2"}]}}"""))!;
        Assert.Equal("exit 1 · 6 passed · 1 failed · 2.1 s", d.Badge);
        Assert.Equal("adds (a.test.ts:3): expected 2", Assert.Single(d.Failures));
        Assert.Null(ToolDetails.Parse(null));
        var update = SessionUpdate.Parse(JsonNode.Parse("""{"sessionId":"s1","update":{"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed","rawInput":{"command":"npm test"},"_meta":{"localpilot":{"exitCode":0}}}}"""));
        var chat = Started();
        chat.Apply(new ToolCallStarted("s1", new ToolCallInfo("c1", "$ npm test", "execute", "pending", null, Array.Empty<string>(), JsonNode.Parse("""{"command":"npm test"}"""))));
        chat.Apply(update);
        var call = Assert.Single(chat.Items.OfType<ToolCallItem>());
        Assert.Equal(("npm test", 0), (call.Command, call.Details?.ExitCode));
    }

    [Fact]
    public void UsageAndContextFeedTheMeterAndAddALine()
    {
        var chat = Started();
        int metrics = 0;
        chat.MetricsChanged += () => metrics++;
        chat.Apply(Event("""{"kind":"context","contextTokens":900,"contextWindow":4096}"""));
        Assert.Equal((900, 4096), (chat.ContextUsed, chat.ContextWindow));
        chat.Apply(Event("""{"kind":"usage","in":10,"out":2,"totalCostUsd":0.5,"totalTokens":12,"contextTokens":950}"""));
        Assert.Equal((950, 0.5, 12), (chat.ContextUsed, chat.TotalCostUsd!.Value, chat.TotalTokens));
        Assert.Single(chat.Items.OfType<UsageItem>());
        Assert.Equal(2, metrics);

        // Another chat's events are ignored; a new chat resets the meter.
        chat.Apply(Event("""{"kind":"context","contextTokens":1,"contextWindow":2}""", sid: "other"));
        Assert.Equal(950, chat.ContextUsed);
        chat.Reset(new SessionState("s2", Array.Empty<SessionMode>(), null, Array.Empty<ModelChoice>(), null));
        Assert.Equal((0, 0, (double?)null), (chat.ContextUsed, chat.ContextWindow, chat.TotalCostUsd));
    }

    [Fact]
    public void WorkersKeepOneLanePerChildAndClearOnTheNextTurn()
    {
        var chat = Started();
        chat.BeginTurn("split it");
        chat.Apply(Event("""{"kind":"worker","childId":"k1","status":"running","agent":"coder","label":"Parser"}"""));
        chat.Apply(Event("""{"kind":"worker","childId":"k1","status":"running","activity":"Reading a.ts"}"""));
        chat.Apply(Event("""{"kind":"worker","childId":"k2","status":"running","agent":"tester","label":"Tests"}"""));
        chat.Apply(Event("""{"kind":"worker","childId":"k1","status":"done","agent":"coder","files":1}"""));
        var lanes = chat.Workers;
        Assert.Equal(2, lanes.Count);
        Assert.Equal(("Parser", "done", string.Empty), (lanes[0].Label, lanes[0].Status, lanes[0].Activity));
        Assert.True(lanes[1].IsRunning);
        chat.EndTurn(StopReason.EndTurn);
        chat.BeginTurn("next");
        Assert.Empty(chat.Workers);
    }

    [Fact]
    public void SteeringMessagesShowWhenReadAndLeftoversLeadTheQueue()
    {
        var chat = Started();
        chat.BeginTurn("work");
        chat.Enqueue(new QueuedMessage("steer_1", QueuedKind.Steer, "also docs", "also docs", Array.Empty<JsonNode>()));
        chat.Enqueue(new QueuedMessage(chat.NextQueueId(), QueuedKind.After, "then tests", "then tests", Array.Empty<JsonNode>()));
        chat.Apply(Event("""{"kind":"steer","ids":["steer_1"],"count":1}"""));
        Assert.Contains(chat.Items, i => i is UserItem { IsSteer: true, Text: "also docs" });
        Assert.Equal(QueuedKind.After, Assert.Single(chat.Queue).Kind);

        chat.Enqueue(new QueuedMessage("steer_2", QueuedKind.Steer, "late", "late", Array.Empty<JsonNode>()));
        chat.Apply(Event("""{"kind":"steer_leftover","texts":["late"]}"""));
        var q = chat.Queue;
        Assert.Equal(new[] { "late", "then tests" }, q.Select(m => m.Text));
        Assert.All(q, m => Assert.Equal(QueuedKind.After, m.Kind));
        Assert.Equal("late", chat.DequeueAfter()!.Text);
        Assert.Equal("then tests", chat.TakeQueue().Single().Text);
        Assert.Empty(chat.Queue);
        Assert.Null(chat.RemoveQueued("missing"));
    }

    [Fact]
    public void ARecoveryCardUpdatesInPlaceAndAPlanCardCanBeBuilt()
    {
        var chat = Started();
        chat.Apply(Event("""{"kind":"recovery","id":"r1","phase":"fixing","title":"Build"}"""));
        chat.Apply(Event("""{"kind":"recovery","id":"r1","phase":"done","title":"Build","outcome":"failed"}"""));
        var card = Assert.Single(chat.Items.OfType<NoticeItem>());
        Assert.Equal(("Self-healing · Build · done · failed", true), (card.Text, card.IsError));

        chat.Apply(Event("""{"kind":"plan_ready","title":"Parser","summary":"Add it","file":"","steps":["a"]}"""));
        var plan = Assert.Single(chat.Items.OfType<PlanCardItem>());
        chat.MarkBuilt(plan.Id);
        Assert.True(plan.Built);
    }

    [Fact]
    public void SteeringContentTurnsLinksIntoMentionsAndKeepsImages()
    {
        var ctx = new JsonNode[] { ContentBlocks.Link("/ws/src/a.ts"), ContentBlocks.Image("image/png", "AAAA"), ContentBlocks.Resource("/ws/b.cs", "class B {}") };
        var (text, images) = AgentHost.SteerContent("also this", ctx);
        Assert.Equal("also this\n\n@/ws/src/a.ts\n\n<file path=\"/ws/b.cs\">\nclass B {}\n</file>", text);
        Assert.Equal(new[] { "AAAA" }, images);
        Assert.Equal("C:/w/a b.cs", AgentHost.SteerContent(string.Empty, new JsonNode[] { ContentBlocks.Link(@"C:\w\a b.cs") }).Text.TrimStart('@'));
    }

    [Fact]
    public void ParsesTurnsRewindsMentionsAndSearchHits()
    {
        var t = ChatTurn.Parse(JsonNode.Parse("""{"n":2,"index":4,"prompt":"Fix it","checkpoint":true,"files":3}"""));
        Assert.Equal(new ChatTurn(2, 4, "Fix it", true, 3), t);
        Assert.Equal(new RewindResult(true, "Reverted 1 file", "Fix it"), RewindResult.Parse(JsonNode.Parse("""{"ok":true,"message":"Reverted 1 file","prompt":"Fix it"}""")));
        Assert.Equal(new MentionItem("src/a.ts", "a.ts", "src/a.ts", "file"), MentionItem.Parse(JsonNode.Parse("""{"ref":"src/a.ts","label":"a.ts","detail":"src/a.ts","kind":"file"}""")));
        var hit = ChatSearchHit.Parse(JsonNode.Parse("""{"sessionId":"x","title":"T","updatedAt":1700000000000,"snippet":"…found…","pinned":true}"""));
        Assert.Equal(("x", "…found…", true), (hit.SessionId, hit.Snippet, hit.Pinned));
        Assert.Equal("""{"type":"image","mimeType":"image/png","data":"AA"}""", ContentBlocks.Image("image/png", "AA").ToJsonString());
    }
}
