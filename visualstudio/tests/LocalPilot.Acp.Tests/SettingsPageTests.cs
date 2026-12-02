using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LocalPilot.Acp.Management;
using Xunit;

namespace LocalPilot.Acp.Tests;

/// <summary>The Settings page's parsers and rules (Management.cs), and a static check of SettingsControl.xaml.</summary>
public class SettingsPageModelTests
{
    [Fact]
    public void SettingsCarryPolicyLocksAndTheRealMaxStepsRange()
    {
        var s = AgentSettings.Parse(JsonNode.Parse("""
            {"defaultModel":"m","approvals":{"terminal":"ask","write":"always","delete":"ask","network":"always","mcp":"always"},
             "maxIterations":40,"memoryEnabled":true,"telemetryEnabled":true,"configFile":"c",
             "locked":{"telemetry.enabled":"Set by your organization"},"disabledOptions":{"approvals.terminal":["always"]}}
            """));
        Assert.Equal("Set by your organization", s.LockReason("telemetry.enabled"));
        Assert.Null(s.LockReason("approvals.write"));
        Assert.True(s.Refuses("approvals.terminal", "always"));
        Assert.False(s.Refuses("approvals.terminal", "safe"));

        Assert.Equal(40, AgentSettings.ParseMaxIterations(" 40 "));
        Assert.Equal(5, AgentSettings.ParseMaxIterations("5"));
        Assert.Equal(500, AgentSettings.ParseMaxIterations("500"));
        Assert.Null(AgentSettings.ParseMaxIterations("4"));
        Assert.Null(AgentSettings.ParseMaxIterations("1000"));
        Assert.Null(AgentSettings.ParseMaxIterations("2.5"));
        Assert.Null(AgentSettings.ParseMaxIterations("lots"));

        // An older CLI without the lock fields, and a missing max-steps value.
        var old = AgentSettings.Parse(JsonNode.Parse("""{"approvals":{}}"""));
        Assert.Empty(old.Locked);
        Assert.Equal(40, old.MaxIterations);
        Assert.Equal("memory.enabled", ManageMethods.MemoryEnabledKey);
    }

    [Fact]
    public void ApplyingAPresetChangesOnlyWhatDiffersAndThePolicyAllows()
    {
        var s = AgentSettings.Parse(JsonNode.Parse("""
            {"approvals":{"terminal":"ask","write":"always","delete":"ask","network":"always","mcp":"ask"},
             "locked":{"approvals.mcp":"Always blocked by your organization"},"disabledOptions":{"approvals.terminal":["always"]}}
            """));
        Assert.Empty(ApprovalPresets.Changes("balanced", s)); // only MCP differs, and it is locked
        var autonomous = ApprovalPresets.Changes("autonomous", s);
        Assert.Empty(autonomous); // terminal=always is refused, mcp is locked, the rest already match
        Assert.Equal(new[] { ("write", "ask"), ("network", "ask") }, ApprovalPresets.Changes("safe", s).ToList());
        Assert.Empty(ApprovalPresets.Changes("nope", s));
    }

    [Fact]
    public void GalleryResultsTagsAndDownloads()
    {
        var page = GalleryPage.Parse(JsonNode.Parse("""
            {"source":"ollama","hasMore":true,"models":[{"name":"qwen3","description":"Qwen 3","capabilities":["tools","thinking"],"sizes":["0.6b","8b"],"pulls":"4.8M","cloud":false,"url":"u"},
                                                       {"name":"big","description":"","capabilities":[],"sizes":[],"pulls":null,"cloud":true,"url":"u"}]}
            """));
        Assert.True(page.HasMore);
        Assert.Null(page.Error);
        Assert.Equal("tools, thinking · 0.6b, 8b · 4.8M pulls", page.Models[0].Facts);
        Assert.Equal("cloud only", page.Models[1].Facts);
        Assert.Equal("offline", GalleryPage.Parse(JsonNode.Parse("""{"models":[],"error":"offline"}""")).Error);

        var tags = GalleryTagList.Parse(JsonNode.Parse("""
            {"tags":[{"tag":"8b","model":"qwen3:8b","sizeGb":5.2,"context":"40K","isLatest":true,"installs":[{"target":"ollama","ref":"qwen3:8b"}]},
                     {"tag":"cloud","model":"qwen3:cloud","isLatest":false,"installs":[]},
                     {"tag":"Q4_K_M","model":"hf.co/org/repo:Q4_K_M","installs":[{"target":"ollama","ref":"hf.co/org/repo:Q4_K_M"},{"target":"lmstudio","ref":"org/repo@q4_k_m"}]}]}
            """));
        Assert.Equal(2, tags.Tags.Count); // a tag nothing can download is left out
        Assert.Equal("5.2 GB · 40K context · latest", tags.Tags[0].Facts);
        Assert.Equal(new[] { "Ollama", "LM Studio" }, tags.Tags[1].Installs.Select(i => i.RuntimeLabel).ToList());
        Assert.Equal("org/repo@q4_k_m", tags.Tags[1].Installs[1].Ref);

        Assert.Equal("j7", PullStarted.JobId(JsonNode.Parse("""{"job":{"id":"j7","kind":"pull","model":"m","status":"running"}}""")));
        Assert.Null(PullStarted.JobId(JsonNode.Parse("""{"job":null}""")));
    }

    [Fact]
    public void SkillsAndSubagents()
    {
        var o = SkillsOverview.Parse(JsonNode.Parse("""
            {"available":true,"skills":[{"name":"review","description":"Review","source":"builtin","disabled":false,"alwaysEnabled":false,"path":"/s/review/SKILL.md","removable":false},
                                        {"name":"mine","description":"Mine","source":"workspace","disabled":true,"path":"/w/SKILL.md","removable":true},
                                        {"name":"org","description":"Org","source":"managed","disabled":false,"alwaysEnabled":true,"removable":false}],
             "agents":[{"name":"explore","description":"Reads","source":"builtin"}]}
            """));
        Assert.Equal("2 of 3 skills enabled · 1 subagent. Disabled skills stay on disk; the agent no longer sees them.", o.Summary);
        Assert.Equal(("built-in", "this project", "organization"), (o.Skills[0].SourceLabel, o.Skills[1].SourceLabel, o.Skills[2].SourceLabel));
        Assert.True(o.Skills[1].Disabled && o.Skills[1].Removable);
        Assert.True(o.Skills[2].AlwaysEnabled);
        Assert.Equal("built-in", o.Agents[0].SourceLabel);
        Assert.Equal("Skills are not available in this LocalPilot.", SkillsOverview.Parse(JsonNode.Parse("""{"available":false}""")).Summary);
    }

    [Fact]
    public void McpRemoteServersAndProblems()
    {
        Assert.True(McpServerInfo.Parse(JsonNode.Parse("""{"name":"gh","source":"user","transport":"http","target":"https://api.example.com/mcp"}""")).Remote);
        Assert.False(McpServerInfo.Parse(JsonNode.Parse("""{"name":"fs","source":"user","transport":"stdio","target":"npx -y server https://x"}""")).Remote);
        Assert.Equal(new[] { "/h/.localpilot/mcp.json: a: no command; b: bad url" }, McpProblems.Parse(JsonNode.Parse("""{"servers":[],"problems":[{"file":"/h/.localpilot/mcp.json","problems":["a: no command","b: bad url"]}]}""")));
    }
}

/// <summary>
/// The XAML binding check: every <c>{Binding X}</c> in SettingsControl.xaml names a <c>[DataMember]</c> property of the
/// Settings view models (Remote UI only sends those; a typo is a silent blank), every section has a page and a trigger,
/// icon-only buttons have an accessible name, and the masked key boxes keep their protections.
/// </summary>
public class SettingsXamlTests
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Vs = "http://schemas.microsoft.com/visualstudio/extensibility/2022/xaml";

    private static string Dir => Path.Combine(RealCliTests.RepoRoot(), "visualstudio", "src", "LocalPilot.VisualStudio", "ToolWindows");

    private static XDocument Xaml() => XDocument.Load(Path.Combine(Dir, "SettingsControl.xaml"));

    private static string ViewModels() => File.ReadAllText(Path.Combine(Dir, "SettingsViewModel.cs"));

    [Fact]
    public void EveryBindingIsADataMember()
    {
        var members = Regex.Matches(ViewModels(), @"\[DataMember\]\s+public\s+[\w<>?,\s]+?\s(\w+)\s*(\{|=>)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Contains("Section", members);
        var paths = Xaml().Descendants().SelectMany(e => e.Attributes())
            .SelectMany(a => Regex.Matches(a.Value, @"\{Binding\s+(?:Path=)?([A-Za-z_][\w.]*)").Select(m => m.Groups[1].Value.Split('.')[0]))
            .ToHashSet();
        Assert.NotEmpty(paths);
        var unknown = paths.Except(members).ToList();
        Assert.True(unknown.Count == 0, $"bindings without a [DataMember]: {string.Join(", ", unknown)}");
    }

    [Fact]
    public void EverySectionHasAPageAndATrigger()
    {
        var doc = Xaml();
        var ids = Regex.Matches(ViewModels(), @"\(""(\w+)"", ""[^""]+"", ""KnownMonikers\.\w+""\)").Select(m => m.Groups[1].Value).ToList();
        Assert.Contains("gallery", ids);
        Assert.Contains("skills", ids);
        var triggers = doc.Root!.Elements(Wpf + "DataTemplate.Triggers").Elements(Wpf + "DataTrigger")
            .Where(t => (string?)t.Attribute("Binding") == "{Binding Section}")
            .ToDictionary(t => (string)t.Attribute("Value")!, t => (string)t.Element(Wpf + "Setter")!.Attribute("TargetName")!);
        var pages = doc.Descendants(Wpf + "ScrollViewer").Select(e => (string?)e.Attribute(X + "Name")).Where(n => n is not null).ToHashSet();
        foreach (string id in ids)
        {
            Assert.True(triggers.TryGetValue(id, out string? page), $"no trigger shows section {id}");
            Assert.Contains(page, pages);
        }
    }

    [Fact]
    public void IconOnlyButtonsHaveAnAccessibleName()
    {
        var iconOnly = Xaml().Descendants(Wpf + "Button")
            .Where(b => b.Elements().Count() == 1 && b.Elements().Single().Name == Vs + "Image")
            .ToList();
        Assert.NotEmpty(iconOnly);
        Assert.All(iconOnly, b => Assert.False(string.IsNullOrWhiteSpace((string?)b.Attribute("AutomationProperties.Name")), b.ToString()));
    }

    [Fact]
    public void MaskedBoxesBlockCopyAndCut()
    {
        var doc = Xaml();
        var style = doc.Descendants(Wpf + "Style").Single(s => (string?)s.Attribute(X + "Key") == "Masked");
        var setters = style.Elements(Wpf + "Setter").ToDictionary(s => (string)s.Attribute("Property")!, s => (string)s.Attribute("Value")!);
        Assert.Equal("Transparent", setters["Foreground"]);
        Assert.Equal("False", setters["IsUndoEnabled"]);
        Assert.Equal("False", setters["ContextMenuService.IsEnabled"]);
        Assert.Equal("False", setters["InputMethod.IsInputMethodEnabled"]);
        var masked = doc.Descendants(Wpf + "TextBox").Where(t => (string?)t.Attribute("Style") == "{StaticResource Masked}").ToList();
        Assert.Equal(4, masked.Count);
        foreach (var box in masked)
        {
            var keys = box.Elements(Wpf + "TextBox.InputBindings").Elements(Wpf + "KeyBinding")
                .Where(k => ((string?)k.Attribute("Command"))?.Contains("NotACommand", StringComparison.Ordinal) == true)
                .Select(k => $"{k.Attribute("Modifiers")?.Value}+{k.Attribute("Key")?.Value}")
                .ToHashSet();
            Assert.Superset(new HashSet<string> { "Control+C", "Control+X", "Control+Insert", "Shift+Delete" }, keys);
            Assert.Contains("hidden", (string?)box.Attribute("AutomationProperties.Name") ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OnlyThemeBrushesNoFixedColors()
    {
        // Colors come from EnvironmentColors so the page follows the theme; Transparent is the only literal.
        var literal = Xaml().Descendants().SelectMany(e => e.Attributes())
            .Where(a => a.Name.LocalName is "Background" or "Foreground" or "BorderBrush" or "CaretBrush" or "Value" && Regex.IsMatch(a.Value, @"^(#|[A-Z][a-z]+$)") && a.Value is not ("Transparent" or "True" or "False" or "Visible" or "Collapsed" or "Auto" or "Disabled" or "Center" or "SemiBold" or "Wrap"))
            .Select(a => $"{a.Parent!.Name.LocalName}.{a.Name}={a.Value}")
            .ToList();
        Assert.Empty(literal);
    }
}
