using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Protocol;
using LocalPilot.Acp.Text;
using LocalPilot.Acp.Workspace;
using Xunit;

namespace LocalPilot.Acp.Tests;

/// <summary>The shared logic behind the native IDE surfaces: status bar, toolbar status, Task Status Center, Output, What's new, Solution Explorer, Error List.</summary>
public class AgentActivityTests
{
    [Theory]
    [InlineData(AgentStatus.Stopped, false, 0, AgentActivity.Stopped)]
    [InlineData(AgentStatus.Starting, false, 0, AgentActivity.Starting)]
    [InlineData(AgentStatus.Ready, false, 0, AgentActivity.Idle)]
    [InlineData(AgentStatus.Ready, true, 0, AgentActivity.Working)]
    [InlineData(AgentStatus.Ready, true, 1, AgentActivity.WaitingForApproval)]
    [InlineData(AgentStatus.Ready, false, 2, AgentActivity.WaitingForApproval)]
    [InlineData(AgentStatus.Error, true, 1, AgentActivity.Error)]
    [InlineData(AgentStatus.Starting, true, 0, AgentActivity.Starting)]
    public void ActivityFromStatus(AgentStatus status, bool busy, int approvals, AgentActivity expected) =>
        Assert.Equal(expected, AgentActivities.From(status, busy, approvals));

    [Theory]
    [InlineData(AgentActivity.Stopped, "LocalPilot: Not started", "StatusStopped", false)]
    [InlineData(AgentActivity.Starting, "LocalPilot: Starting…", "StatusRunning", true)]
    [InlineData(AgentActivity.Idle, "LocalPilot: Ready (Qwen3 8B)", "StatusOK", false)]
    [InlineData(AgentActivity.Working, "LocalPilot: Working… (Qwen3 8B)", "StatusRunning", true)]
    [InlineData(AgentActivity.WaitingForApproval, "LocalPilot: Waiting for your approval (Qwen3 8B)", "StatusPaused", false)]
    [InlineData(AgentActivity.Error, "LocalPilot: Not running", "StatusError", false)]
    public void DisplayOfEachActivity(AgentActivity activity, string text, string icon, bool animated)
    {
        var d = AgentActivities.Describe(activity, "Qwen3 8B");
        Assert.Equal(text, d.Text);
        Assert.Equal(icon, d.Icon);
        Assert.Equal(animated, d.IsAnimated);
        Assert.StartsWith(text, d.Tooltip, StringComparison.Ordinal);
        Assert.Contains("Click to", d.Tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void TooltipCarriesTheFirstLineOfTheDetailAndTheTextStaysShort()
    {
        var d = AgentActivities.Describe(AgentActivity.Error, null, "Node.js 18.17 or newer is needed\nTried: C:\\node");
        Assert.Equal("LocalPilot: Not running", d.Text);
        Assert.Contains("Node.js 18.17 or newer is needed", d.Tooltip, StringComparison.Ordinal);
        Assert.DoesNotContain("Tried", d.Tooltip, StringComparison.Ordinal);
        Assert.Contains("fix the setup", d.Tooltip, StringComparison.Ordinal);

        var longModel = AgentActivities.Describe(AgentActivity.Idle, new string('m', 100));
        Assert.True(longModel.Text.Length < 70);
        Assert.EndsWith("…)", longModel.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelNameUsesTheAgentsNameElseTheId()
    {
        var models = new[] { new ModelChoice("ollama/qwen3:8b", "Qwen3 8B"), new ModelChoice("lmstudio/x", "") };
        Assert.Equal("Qwen3 8B", AgentActivities.ModelName(models, "ollama/qwen3:8b"));
        Assert.Equal("lmstudio/x", AgentActivities.ModelName(models, "lmstudio/x"));
        Assert.Equal("other/y", AgentActivities.ModelName(models, "other/y"));
        Assert.Null(AgentActivities.ModelName(models, null));
        Assert.Null(AgentActivities.ModelName(models, " "));
    }

    [Fact]
    public void ProgressTextNamesTheApproval()
    {
        Assert.Equal("Waiting for your approval: Run npm test", AgentActivities.ProgressText(AgentActivity.WaitingForApproval, "m", "Run npm test\nin C:\\x"));
        Assert.Equal("Waiting for your approval", AgentActivities.ProgressText(AgentActivity.WaitingForApproval, "m", null));
        Assert.Equal("Working… (m)", AgentActivities.ProgressText(AgentActivity.Working, "m", null));
        Assert.Equal("Working…", AgentActivities.ProgressText(AgentActivity.Working, null, null));
    }

    [Fact]
    public void TransitionLines()
    {
        Assert.Null(AgentActivities.TransitionLine(AgentActivity.Idle, AgentActivity.Idle, null, null));
        Assert.Equal("Agent ready (model m)", AgentActivities.TransitionLine(AgentActivity.Starting, AgentActivity.Idle, "m", null));
        Assert.Equal("Turn started (model m)", AgentActivities.TransitionLine(AgentActivity.Idle, AgentActivity.Working, "m", null));
        Assert.Equal("Waiting for approval: Edit a.cs", AgentActivities.TransitionLine(AgentActivity.Working, AgentActivity.WaitingForApproval, "m", "Edit a.cs"));
        Assert.Equal("Approval answered; working", AgentActivities.TransitionLine(AgentActivity.WaitingForApproval, AgentActivity.Working, "m", null));
        Assert.Equal("Turn finished", AgentActivities.TransitionLine(AgentActivity.Working, AgentActivity.Idle, "m", null));
        Assert.Equal("Agent stopped: boom", AgentActivities.TransitionLine(AgentActivity.Idle, AgentActivity.Error, null, "boom\nstack"));
    }

    [Fact]
    public void OutputLinesAreTimeStamped() =>
        Assert.Equal("[09:05:03] Turn started", AgentActivities.Stamp(new DateTime(2026, 12, 3, 9, 5, 3), "Turn started"));
}

public class WhatsNewTests
{
    [Theory]
    [InlineData(null, "1.14.0", false)]
    [InlineData("", "1.14.0", false)]
    [InlineData("1.13.0", "1.14.0", true)]
    [InlineData("1.13.0", "1.13.1", true)]
    [InlineData("1.14.0", "1.14.0", false)]
    [InlineData("1.15.0", "1.14.0", false)]
    [InlineData("v1.13.0", "1.14.0-beta.1", true)]
    [InlineData("garbage", "1.14.0", false)]
    public void AnnouncesOnlyAnUpdate(string? last, string current, bool expected) =>
        Assert.Equal(expected, WhatsNew.ShouldAnnounce(last, current));

    [Fact]
    public void RecordsTheVersionLocally()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lp-whatsnew-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "sub", "last-version.txt");
        try
        {
            Assert.False(WhatsNew.CheckAndRecord(file, "1.13.0")); // first install
            Assert.Equal("1.13.0", File.ReadAllText(file));
            Assert.False(WhatsNew.CheckAndRecord(file, "1.13.0")); // same version
            Assert.True(WhatsNew.CheckAndRecord(file, "1.14.0")); // updated
            Assert.False(WhatsNew.CheckAndRecord(file, "1.14.0")); // announced once
            Assert.Equal("LocalPilot was updated to 1.14.0.", WhatsNew.Notice("1.14.0"));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}

public class SolutionNodeTests
{
    private static readonly HashSet<string> Dirs = new(StringComparer.OrdinalIgnoreCase) { "/src/App/Models" };

    [Theory]
    [InlineData("/src/App.sln", SolutionNodeKind.Solution, "/src", "Solution App")]
    [InlineData("/src/App.slnx", SolutionNodeKind.Solution, "/src", "Solution App")]
    [InlineData("/src/App/App.csproj", SolutionNodeKind.Project, "/src/App", "Project App")]
    [InlineData("/src/Db/Db.sqlproj", SolutionNodeKind.Project, "/src/Db", "Project Db")]
    [InlineData("/src/App/Models", SolutionNodeKind.Folder, "/src/App/Models", "Models/")]
    [InlineData("/src/App/Models/", SolutionNodeKind.Folder, "/src/App/Models", "Models/")]
    [InlineData("/src/App/Program.cs", SolutionNodeKind.File, "/src/App/Program.cs", "Program.cs")]
    public void ClassifiesTheSelectedNode(string path, SolutionNodeKind kind, string attached, string label)
    {
        var node = SolutionNode.FromPath(path, Dirs.Contains);
        Assert.NotNull(node);
        Assert.Equal(kind, node!.Kind);
        Assert.Equal(attached, node.Path);
        Assert.Equal(label, node.Label);
    }

    [Fact]
    public void PromptsSayWhatTheNodeIs()
    {
        Assert.Null(SolutionNode.FromPath(null, _ => false));
        Assert.Null(SolutionNode.FromPath("  ", _ => false));
        var project = SolutionNode.FromPath("/src/App/App.csproj", _ => false)!;
        Assert.Contains("project App", project.ExplainPrompt, StringComparison.Ordinal);
        Assert.Contains("do not change anything", project.ExplainPrompt, StringComparison.Ordinal);
        Assert.Equal("Explain project App", project.ExplainDisplay);
        Assert.Equal("Explain solution App", SolutionNode.FromPath("/src/App.sln", _ => false)!.ExplainDisplay);
        Assert.Equal("Explain folder Models", SolutionNode.FromPath("/src/App/Models", Dirs.Contains)!.ExplainDisplay);
    }
}

public class ErrorListPromptTests
{
    private static readonly ErrorListEntry[] Rows =
    [
        new(ErrorListSeverity.Warning, "Unused variable", "/q/Query1.sql", 9, 1),
        new(ErrorListSeverity.Error, "Incorrect syntax near 'FROM'.", "/q/Query1.sql", 3, 5),
        new(ErrorListSeverity.Error, "Incorrect syntax near 'FROM'.", "/q/Query1.sql", 3, 5),
        new(ErrorListSeverity.Message, "Info only", "/q/Query1.sql", 1, 1),
        new(ErrorListSeverity.Error, "Invalid object name 'dbo.X'.\r\nSecond line", "/q/Other.sql", 1, 0),
        new(ErrorListSeverity.Error, " ", "/q/Other.sql", 2, 0),
    ];

    [Fact]
    public void SelectsErrorsAndWarningsOnceErrorsFirst()
    {
        var all = ErrorListPrompt.Select(Rows);
        Assert.Equal(3, all.Count);
        Assert.Equal(ErrorListSeverity.Error, all[0].Severity);
        Assert.Equal(ErrorListSeverity.Warning, all[2].Severity);

        var one = ErrorListPrompt.Select(Rows, @"\q\Query1.sql");
        Assert.Equal(2, one.Count);
        Assert.All(one, e => Assert.Equal("/q/Query1.sql", e.File));
    }

    [Fact]
    public void BuildsAPromptListingEachRow()
    {
        string prompt = ErrorListPrompt.Build(ErrorListPrompt.Select(Rows), "the active query")!;
        Assert.StartsWith("Fix the 2 errors and 1 warning that the Error List shows for the active query:", prompt, StringComparison.Ordinal);
        Assert.Contains("- error at /q/Query1.sql(3,5): Incorrect syntax near 'FROM'.", prompt, StringComparison.Ordinal);
        Assert.Contains("- error at /q/Other.sql(1): Invalid object name 'dbo.X'. Second line", prompt, StringComparison.Ordinal);
        Assert.Contains("- warning at /q/Query1.sql(9,1): Unused variable", prompt, StringComparison.Ordinal);
        Assert.Null(ErrorListPrompt.Build(Array.Empty<ErrorListEntry>(), "x"));

        string warningsOnly = ErrorListPrompt.Build([new(ErrorListSeverity.Warning, "w", null, 0, 0)], "x")!;
        Assert.StartsWith("Fix the 1 warning that", warningsOnly, StringComparison.Ordinal);
        Assert.Contains("- warning: w", warningsOnly, StringComparison.Ordinal);
    }

    [Fact]
    public void CapsTheNumberOfRows()
    {
        var many = Enumerable.Range(1, ErrorListPrompt.MaxEntries + 7).Select(i => new ErrorListEntry(ErrorListSeverity.Error, $"e{i}", "/a.sql", i, 1)).ToList();
        string prompt = ErrorListPrompt.Build(ErrorListPrompt.Select(many), "x")!;
        Assert.Contains("… and 7 more.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain($"e{ErrorListPrompt.MaxEntries + 1}:", prompt, StringComparison.Ordinal);
    }
}
