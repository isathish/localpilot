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

    [Fact]
    public void TheMentionMenuFollowsTheTokenBeingTyped()
    {
        Assert.Equal((4, "src"), Mentions.Typing("fix @src")!.Value);
        Assert.Equal((0, string.Empty), Mentions.Typing("@")!.Value);
        Assert.Null(Mentions.Typing("mail me@example.com"));
        Assert.Null(Mentions.Typing("fix @src now"));
        Assert.Null(Mentions.Typing("no mention"));
        Assert.Equal(("fix ", true), Mentions.Pick("fix @par", 4, new MentionItem("src/parser.ts", "parser.ts", "src/parser.ts", "file")));
        Assert.Equal(("explain @codebase ", false), Mentions.Pick("explain @co", 8, new MentionItem("codebase", "@codebase", "Whole project", "special")));
        Assert.Equal((string.Empty, true), Mentions.Pick("@a", 0, new MentionItem("a/", "a/", "a/", "folder")));
    }

    [Fact]
    public void ChatSearchMergesTitleAndMessageMatches()
    {
        var chats = new[]
        {
            new ChatThread("a", "Fix the parser", "/ws", DateTimeOffset.Now),
            new ChatThread("b", "Write tests", "/ws", DateTimeOffset.Now) { Pinned = true },
            new ChatThread("c", "Other", "/ws", DateTimeOffset.Now),
        };
        Assert.Equal(new[] { "a" }, ChatSearch.ByTitle(chats, "PARSER").Select(c => c.SessionId));
        Assert.Equal(3, ChatSearch.ByTitle(chats, " ").Count);
        var merged = ChatSearch.Merge(chats, "parser", new[] { new ChatSearchHit("b", "Write tests", DateTimeOffset.Now, "…the parser test…", true) });
        Assert.Equal(new[] { "a", "b" }, merged.Select(c => c.SessionId));
        Assert.Equal("…the parser test…", merged[1].Snippet);
        Assert.True(merged[1].Pinned);
    }

    [Fact]
    public void TheComposerTakesMessagesWhileBusyWhenTheAgentQueuesThem()
    {
        var busy = Composer.Compute(AgentStatus.Ready, isBusy: true, hasText: true, attachments: 0, canQueue: true);
        Assert.True(busy.CanSend);
        Assert.True(busy.ShowStop);
        Assert.Contains("Alt+Enter", busy.Placeholder, StringComparison.Ordinal);
        Assert.False(Composer.Compute(AgentStatus.Ready, true, false, 0, canQueue: true).CanSend);
        Assert.False(Composer.Compute(AgentStatus.Ready, true, true, 0, canQueue: false).CanSend);
        Assert.Equal(Composer.Compute(AgentStatus.Ready, false, true, 0), Composer.Compute(AgentStatus.Ready, false, true, 0, canQueue: true));
    }

    [Fact]
    public void ImagesHaveTheirTypeLimitAndAClipboardBitmapBecomesAPng()
    {
        Assert.Equal("image/png", ImageAttachments.MimeFor("shot.PNG"));
        Assert.Equal("image/jpeg", ImageAttachments.MimeFor("a.jpeg"));
        Assert.Null(ImageAttachments.MimeFor("a.bmp"));
        Assert.Null(ImageAttachments.Problem("a.png", "image/png", 1000));
        Assert.Contains("not a PNG", ImageAttachments.Problem("a.bmp", null, 10), StringComparison.Ordinal);
        Assert.Contains("MB", ImageAttachments.Problem("a.png", "image/png", ImageAttachments.MaxBytes + 1L), StringComparison.Ordinal);

        // A 2×2 bottom-up 24-bit DIB: rows padded to 8 bytes; bottom row blue, green; top row red, white.
        var dib = new byte[40 + 16];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(2).CopyTo(dib, 4);
        BitConverter.GetBytes(2).CopyTo(dib, 8);
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);
        BitConverter.GetBytes((short)24).CopyTo(dib, 14);
        new byte[] { 255, 0, 0, 0, 255, 0, 0, 0 }.CopyTo(dib, 40);
        new byte[] { 0, 0, 255, 255, 255, 255, 0, 0 }.CopyTo(dib, 48);
        byte[] png = ImageAttachments.DibToPng(dib)!;
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Take(8));
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(2, (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19]);

        // The pixels survive: inflate IDAT (skip the zlib header) and compare top-down RGBA rows.
        int idat = IndexOf(png, "IDAT");
        int len = (png[idat - 4] << 24) | (png[idat - 3] << 16) | (png[idat - 2] << 8) | png[idat - 1];
        using var deflated = new MemoryStream(png, idat + 4 + 2, len - 2 - 4);
        using var inflate = new System.IO.Compression.DeflateStream(deflated, System.IO.Compression.CompressionMode.Decompress);
        using var raw = new MemoryStream();
        inflate.CopyTo(raw);
        Assert.Equal(new byte[] { 0, 255, 0, 0, 255, 255, 255, 255, 255, 0, 0, 0, 255, 255, 0, 255, 0, 255 }, raw.ToArray());
        Assert.Null(ImageAttachments.DibToPng(new byte[10]));
    }

    private static int IndexOf(byte[] data, string ascii)
    {
        var needle = System.Text.Encoding.ASCII.GetBytes(ascii);
        for (int i = 0; i + needle.Length <= data.Length; i++)
        {
            if (data.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                return i;
            }
        }

        return -1;
    }
}
