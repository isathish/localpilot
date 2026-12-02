using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LocalPilot.Acp.Chat;
using Xunit;

namespace LocalPilot.Acp.Tests;

/// <summary>Chat position and appearance: the shared values, the sizes they work out to, and the sync with config.json.</summary>
public class AppearanceModelTests
{
    [Fact]
    public void SharedValuesAreNormalizedLikeVsCode()
    {
        Assert.Equal(new SharedAppearance("comfortable", "default", "system"), SharedAppearance.Default);
        Assert.Equal(new SharedAppearance("compact", "large", "reduced"), SharedAppearance.Of("Compact", " large ", "REDUCED"));
        Assert.Equal(SharedAppearance.Default, SharedAppearance.Of("tiny", "huge", null));
        Assert.Equal("default", AppearanceKeys.Default(AppearanceKeys.TextSize));
        Assert.Equal(new[] { "appearance.density", "appearance.textSize", "appearance.motion" }, AppearanceKeys.Shared);

        // settings/get: an older CLI has no appearance object.
        Assert.Null(SharedAppearance.FromSettings(JsonNode.Parse("""{"approvals":{}}""")));
        Assert.Equal(new SharedAppearance("compact", "small", "system"), SharedAppearance.FromSettings(JsonNode.Parse("""{"appearance":{"density":"compact","textSize":"small","motion":"bogus"}}""")));
        var s = SharedAppearance.Default.With(AppearanceKeys.Motion, "reduced");
        Assert.Equal("reduced", s.Get(AppearanceKeys.Motion));
        Assert.Equal(s, SharedAppearance.FromJson(s.ToJson()));
        Assert.Throws<ArgumentOutOfRangeException>(() => s.Get("appearance.colour"));
        Assert.Equal("""{"key":"appearance.textSize","value":"default"}""", AppearanceSync.SetRequest(AppearanceKeys.TextSize, "nope").ToJsonString());
    }

    [Fact]
    public void SizesFollowDensityAndOptions()
    {
        var comfortable = ChatAppearance.Default;
        var compact = comfortable with { Shared = comfortable.Shared with { Density = "compact" } };
        Assert.Equal("12,6", comfortable.RowMargin);
        Assert.Equal("10,3", compact.RowMargin);
        Assert.Equal(52, comfortable.ComposerMinHeight);
        Assert.Equal(40, compact.ComposerMinHeight);
        Assert.Equal(28, (compact with { CompactComposer = true }).ComposerMinHeight);
        Assert.Equal("0", comfortable.CornerRadius);
        Assert.Equal("4", (comfortable with { RoundedCorners = true }).CornerRadius);
        Assert.Equal("3", (compact with { RoundedCorners = true }).CornerRadius);
        Assert.True(comfortable.MessageMaxWidth > 10000);
        Assert.Equal(860, (comfortable with { MessageWidth = "readable" }).MessageMaxWidth);
        Assert.Equal(640, (comfortable with { MessageWidth = "narrow" }).MessageMaxWidth);
        Assert.Equal(1.0, comfortable.FontScale);
        Assert.Equal(13.5, (comfortable with { Shared = comfortable.Shared with { TextSize = "large" } }).Scale(12));
        Assert.Equal(11, (comfortable with { Shared = comfortable.Shared with { TextSize = "small" } }).Scale(12));
    }

    [Fact]
    public void MotionFollowsTheSettingAndWindows()
    {
        var system = ChatAppearance.Default;
        Assert.False(system.ReducedMotion(systemAnimationsOn: true));
        Assert.True(system.ReducedMotion(systemAnimationsOn: false));
        Assert.True((system with { Shared = system.Shared with { Motion = "reduced" } }).ReducedMotion(systemAnimationsOn: true));
    }

    [Fact]
    public void NormalizingKeepsOnlyKnownChoicesAndSafeFonts()
    {
        var a = new ChatAppearance
        {
            Shared = new SharedAppearance("x", "y", "z"),
            FontFamily = "  Segoe UI ,  \"{Bad}\" ,",
            CodeFontFamily = "   ",
            MessageWidth = "WIDE",
            ToolSteps = "Hidden",
            Accent = "neon",
        }.Normalized();
        Assert.Equal(SharedAppearance.Default, a.Shared);
        Assert.Equal("Segoe UI, Bad", a.FontFamily);
        Assert.Equal(ChatAppearance.DefaultCodeFont, a.CodeFontFamily);
        Assert.Equal("full", a.MessageWidth);
        Assert.Equal("hidden", a.ToolSteps);
        Assert.True(a.HideToolSteps);
        Assert.False(a.ExpandToolSteps);
        Assert.Equal("subtle", a.Accent);
        Assert.False(a.UseAccent);
    }

    [Fact]
    public void PlacementsHaveLabelsAndADefault()
    {
        Assert.Equal(ChatPlacement.SolutionExplorer, ChatPlacement.Default);
        Assert.Equal(ChatPlacement.Document, ChatPlacement.Normalize("DOCUMENT"));
        Assert.Equal(ChatPlacement.Default, ChatPlacement.Normalize("nowhere"));
        Assert.Equal(ChatPlacement.All.Length, ChatPlacement.All.Select(ChatPlacement.Label).Distinct().Count());
        Assert.Subset(ChatPlacement.All.ToHashSet(), ChatPlacement.Ssms.ToHashSet());
    }

    [Fact]
    public void SyncSendsLocalChangesAndTakesTheAgentsOthers()
    {
        var d = SharedAppearance.Default;

        // No agent appearance (an older CLI): nothing to do.
        Assert.True(AppearanceSync.Decide(d with { Density = "compact" }, null, null).IsEmpty);

        // In step: nothing to do.
        Assert.True(AppearanceSync.Decide(d, d, d).IsEmpty);

        // First sync: a value chosen here wins over the agent's default; the agent's choice wins over a default here.
        var first = AppearanceSync.Decide(d with { TextSize = "large" }, null, d with { Density = "compact" });
        Assert.Equal(new Dictionary<string, string> { [AppearanceKeys.TextSize] = "large" }, first.Push);
        Assert.Equal(new Dictionary<string, string> { [AppearanceKeys.Density] = "compact" }, first.Pull);

        // Changed here since the last sync: sent. Changed in VS Code since then: taken.
        var last = d with { Density = "compact" };
        var plan = AppearanceSync.Decide(last with { Motion = "reduced" }, last, last with { Density = "comfortable" });
        Assert.Equal(new Dictionary<string, string> { [AppearanceKeys.Motion] = "reduced" }, plan.Push);
        Assert.Equal(new Dictionary<string, string> { [AppearanceKeys.Density] = "comfortable" }, plan.Pull);

        // Both sides changed the same key: this editor's newer change is sent.
        var both = AppearanceSync.Decide(d with { TextSize = "small" }, d, d with { TextSize = "large" });
        Assert.Equal("small", both.Push[AppearanceKeys.TextSize]);
        Assert.Empty(both.Pull);
    }

    [Fact]
    public void SyncStateIsKeptInAFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lp-appearance-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "state.json");
        try
        {
            Assert.Null(AppearanceSync.LoadState(file));
            var v = new SharedAppearance("compact", "small", "reduced");
            AppearanceSync.SaveState(file, v);
            Assert.Equal(v, AppearanceSync.LoadState(file));
            File.WriteAllText(file, "{not json");
            Assert.Null(AppearanceSync.LoadState(file));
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

/// <summary>
/// Static checks of the position and appearance wiring: every Appearance.* binding in the Visual Studio XAML is a
/// [DataMember] of AppearanceViewModel (Remote UI sends nothing else), every position has a tool window, every
/// %string% of the new settings and commands has a text, and the SSMS XAML only uses the resource keys the package sets.
/// </summary>
public class AppearanceWiringTests
{
    private static string Vs => Path.Combine(RealCliTests.RepoRoot(), "visualstudio", "src", "LocalPilot.VisualStudio");

    private static string Ssms => Path.Combine(RealCliTests.RepoRoot(), "visualstudio", "src", "LocalPilot.Ssms");

    private static HashSet<string> DataMembers(string file) =>
        Regex.Matches(File.ReadAllText(file), @"\[DataMember\]\s+public\s+[\w<>?,\s]+?\s(\w+)\s*(\{|=>)").Select(m => m.Groups[1].Value).ToHashSet();

    [Theory]
    [InlineData("ChatControl.xaml", "ChatViewModel.cs")]
    [InlineData("SettingsControl.xaml", "SettingsViewModel.cs")]
    public void AppearanceBindingsAreDataMembers(string xaml, string viewModel)
    {
        string dir = Path.Combine(Vs, "ToolWindows");
        Assert.Contains("Appearance", DataMembers(Path.Combine(dir, viewModel)));
        var members = DataMembers(Path.Combine(dir, "AppearanceViewModel.cs"));
        var doc = XDocument.Load(Path.Combine(dir, xaml));
        var used = doc.Descendants().SelectMany(e => e.Attributes())
            .SelectMany(a => Regex.Matches(a.Value, @"\{Binding\s+(?:Path=)?(?:DataContext\.)?Appearance\.(\w+)").Select(m => m.Groups[1].Value))
            .ToHashSet();
        Assert.NotEmpty(used);
        var unknown = used.Except(members).ToList();
        Assert.True(unknown.Count == 0, $"Appearance bindings without a [DataMember]: {string.Join(", ", unknown)}");

        // DataContext.Appearance.* is read through the named root, which must exist.
        string text = File.ReadAllText(Path.Combine(dir, xaml));
        if (text.Contains("ElementName=Root", StringComparison.Ordinal))
        {
            Assert.Contains("x:Name=\"Root\"", text, StringComparison.Ordinal);
        }

        // Text size and font come from the appearance style, not fixed attributes on the root.
        var root = doc.Root!.Elements().First(e => e.Name.LocalName == "Grid");
        Assert.Null(root.Attribute("TextElement.FontSize"));
        Assert.Null(root.Attribute("TextElement.FontFamily"));
    }

    [Fact]
    public void ChatControlHasNoLiteralSizesForAppearanceValues()
    {
        string xaml = File.ReadAllText(Path.Combine(Vs, "ToolWindows", "ChatControl.xaml"));
        Assert.DoesNotContain("MinHeight=\"52\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Value=\"Cascadia Mono", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Grid Margin=\"12,6\">", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryPositionHasAToolWindowAndACommand()
    {
        string windows = File.ReadAllText(Path.Combine(Vs, "ToolWindows", "ChatPlacementWindows.cs")) + File.ReadAllText(Path.Combine(Vs, "ToolWindows", "ChatToolWindow.cs"));
        string commands = File.ReadAllText(Path.Combine(Vs, "Commands", "ChatPositionCommands.cs"));
        string layout = File.ReadAllText(Path.Combine(Vs, "LocalPilotService.Layout.cs"));
        string settings = File.ReadAllText(Path.Combine(Vs, "AppearanceSettings.cs"));
        var names = new Dictionary<string, string>
        {
            ["SolutionExplorer"] = "ChatToolWindow",
            ["Right"] = "ChatRightToolWindow",
            ["Left"] = "ChatLeftToolWindow",
            ["Bottom"] = "ChatBottomToolWindow",
            ["Document"] = "ChatDocumentToolWindow",
            ["Floating"] = "ChatFloatingToolWindow",
        };
        Assert.Equal(ChatPlacement.All.Length, names.Count);
        foreach (var (placement, window) in names)
        {
            Assert.Contains($"class {window}", windows, StringComparison.Ordinal);
            Assert.Contains($"ChatPlacement.{placement})", windows, StringComparison.Ordinal);
            Assert.Contains($"ShowToolWindowAsync<{window}>", layout, StringComparison.Ordinal);
            Assert.Contains($"HideToolWindowAsync<{window}>", layout, StringComparison.Ordinal);
            Assert.Contains($"ChatPlacement.{placement}, \"%LocalPilot.Placement.{placement}%\"", settings, StringComparison.Ordinal);
            Assert.Contains($"\"%LocalPilot.Placement.{placement}%\"", commands, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EverySettingAndCommandStringHasAText()
    {
        var strings = JsonNode.Parse(File.ReadAllText(Path.Combine(Vs, ".vsextension", "string-resources.json")))!.AsObject();
        var used = new[] { "AppearanceSettings.cs", Path.Combine("Commands", "ChatPositionCommands.cs"), Path.Combine("ToolWindows", "ChatToolWindow.cs") }
            .SelectMany(f => Regex.Matches(File.ReadAllText(Path.Combine(Vs, f)), "\"%([^%\"]+)%\"").Select(m => m.Groups[1].Value))
            .ToHashSet();
        Assert.Contains("LocalPilot.Appearance.Density", used);
        var missing = used.Where(k => !strings.ContainsKey(k)).ToList();
        Assert.True(missing.Count == 0, $"no text for: {string.Join(", ", missing)}");
    }

    [Fact]
    public void SsmsXamlUsesOnlyTheAppearanceKeysThePackageSets()
    {
        string xaml = File.ReadAllText(Path.Combine(Ssms, "Chat", "ChatControl.xaml"));
        string code = File.ReadAllText(Path.Combine(Ssms, "Chat", "ChatAppearanceResources.cs"));
        var set = Regex.Matches(code, @"public const string \w+ = ""(LocalPilot\.\w+)"";").Select(m => m.Groups[1].Value).ToHashSet();
        var used = Regex.Matches(xaml, @"\{DynamicResource (LocalPilot\.\w+)\}").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.NotEmpty(used);
        Assert.Empty(used.Except(set));
        Assert.Contains("x:Name=\"Root\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("FontFamily=\"Cascadia Mono", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SsmsMoveCommandsMatchTheCommandTable()
    {
        string vsct = File.ReadAllText(Path.Combine(Ssms, "LocalPilotSsms.vsct"));
        string ids = File.ReadAllText(Path.Combine(Ssms, "PackageIds.cs"));
        foreach (var (name, symbol) in new[] { ("MoveChatDocked", "cmdidMoveChatDocked"), ("MoveChatBottom", "cmdidMoveChatBottom"), ("MoveChatDocument", "cmdidMoveChatDocument"), ("MoveChatFloating", "cmdidMoveChatFloating"), ("ResetChatPosition", "cmdidResetChatPosition") })
        {
            string? id = Regex.Match(ids, $@"const int {name} = (0x[0-9A-Fa-f]+);").Groups[1].Value;
            Assert.False(string.IsNullOrEmpty(id), name);
            Assert.Contains($"<IDSymbol name=\"{symbol}\" value=\"{id}\" />", vsct, StringComparison.Ordinal);
            Assert.Contains($"id=\"{symbol}\"", vsct, StringComparison.Ordinal);
        }
    }
}
