using System.Globalization;
using System.Text.Json.Nodes;
using LocalPilot.Acp.Protocol;

namespace LocalPilot.Acp.Chat;

/// <summary>
/// The appearance settings LocalPilot shares between VS Code, the CLI, Visual Studio and SSMS: the
/// <c>appearance.*</c> keys of <c>~/.localpilot/config.json</c> (VS Code: <c>localpilot.appearance.*</c>), with the
/// values each accepts and its default (package.json).
/// </summary>
public static class AppearanceKeys
{
    public const string Density = "appearance.density";
    public const string TextSize = "appearance.textSize";
    public const string Motion = "appearance.motion";

    /// <summary>The shared keys, in the order the settings pages list them.</summary>
    public static readonly string[] Shared = [Density, TextSize, Motion];

    private static readonly Dictionary<string, string[]> Values = new()
    {
        [Density] = ["comfortable", "compact"],
        [TextSize] = ["default", "small", "large"],
        [Motion] = ["system", "reduced"],
    };

    /// <summary>The values a shared key accepts; the first one is its default.</summary>
    public static IReadOnlyList<string> Allowed(string key) => Values.TryGetValue(key, out var v) ? v : Array.Empty<string>();

    /// <summary>The default of a shared key.</summary>
    public static string Default(string key) => Allowed(key).FirstOrDefault() ?? string.Empty;

    /// <summary>A value as the key accepts it: unknown values (or another letter case) fall back to the default.</summary>
    public static string Normalize(string key, string? value)
    {
        var allowed = Allowed(key);
        string? hit = allowed.FirstOrDefault(v => string.Equals(v, value?.Trim(), StringComparison.OrdinalIgnoreCase));
        return hit ?? Default(key);
    }
}

/// <summary>The three shared appearance values (density, text size, motion), always valid.</summary>
public sealed record SharedAppearance(string Density, string TextSize, string Motion)
{
    public static readonly SharedAppearance Default = new("comfortable", "default", "system");

    /// <summary>Normalizes each value (unknown values fall back to the default).</summary>
    public static SharedAppearance Of(string? density, string? textSize, string? motion) => new(
        AppearanceKeys.Normalize(AppearanceKeys.Density, density),
        AppearanceKeys.Normalize(AppearanceKeys.TextSize, textSize),
        AppearanceKeys.Normalize(AppearanceKeys.Motion, motion));

    /// <summary>
    /// The <c>appearance</c> object of <c>_localpilot/settings/get</c>, or null when the agent does not send one (a CLI
    /// older than 1.14 has no shared appearance; the editor keeps its own values then).
    /// </summary>
    public static SharedAppearance? FromSettings(JsonNode? settings) =>
        settings?["appearance"] is JsonObject a ? Of(Json.Str(a["density"]), Json.Str(a["textSize"]), Json.Str(a["motion"])) : null;

    /// <summary>The value of one shared key.</summary>
    public string Get(string key) => key switch
    {
        AppearanceKeys.Density => this.Density,
        AppearanceKeys.TextSize => this.TextSize,
        AppearanceKeys.Motion => this.Motion,
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Not a shared appearance key."),
    };

    /// <summary>A copy with one shared key changed (normalized).</summary>
    public SharedAppearance With(string key, string value) => key switch
    {
        AppearanceKeys.Density => this with { Density = AppearanceKeys.Normalize(key, value) },
        AppearanceKeys.TextSize => this with { TextSize = AppearanceKeys.Normalize(key, value) },
        AppearanceKeys.Motion => this with { Motion = AppearanceKeys.Normalize(key, value) },
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Not a shared appearance key."),
    };

    /// <summary>For the sync state file.</summary>
    public JsonObject ToJson() => new() { ["density"] = this.Density, ["textSize"] = this.TextSize, ["motion"] = this.Motion };

    /// <summary>Reads <see cref="ToJson"/>'s output (null for anything else).</summary>
    public static SharedAppearance? FromJson(JsonNode? n) =>
        n is JsonObject o ? Of(Json.Str(o["density"]), Json.Str(o["textSize"]), Json.Str(o["motion"])) : null;
}

/// <summary>
/// How the chat looks in Visual Studio and SSMS: the shared values plus the editor-only ones (font, message width,
/// which parts show, the composer, accent and corners), and the sizes they work out to. Pure: the Visual Studio view
/// model and the SSMS resource dictionary both read these numbers, so the two windows stay alike and the rules are
/// unit-tested. Colours are never chosen here: the windows keep Visual Studio's theme brushes.
/// </summary>
public sealed record ChatAppearance
{
    public const string DefaultCodeFont = "Cascadia Mono, Consolas, Courier New";

    /// <summary>Message widths: full (the window's width), readable (about 100 characters) or narrow.</summary>
    public static readonly string[] MessageWidths = ["full", "readable", "narrow"];

    /// <summary>Tool steps: a collapsed line (expand for the output), expanded, or hidden.</summary>
    public static readonly string[] ToolStepModes = ["collapsed", "expanded", "hidden"];

    /// <summary>Accent: subtle (theme borders only) or accent (your messages and pending approvals in the accent colour).</summary>
    public static readonly string[] AccentModes = ["subtle", "accent"];

    public static readonly ChatAppearance Default = new();

    public SharedAppearance Shared { get; init; } = SharedAppearance.Default;

    /// <summary>The chat's font family; empty follows Visual Studio's environment font (Tools > Options > Fonts and Colors).</summary>
    public string FontFamily { get; init; } = string.Empty;

    /// <summary>The font of code blocks and tool output.</summary>
    public string CodeFontFamily { get; init; } = DefaultCodeFont;

    public string MessageWidth { get; init; } = "full";

    public bool ShowSuggestions { get; init; } = true;

    public string ToolSteps { get; init; } = "collapsed";

    public bool CompactComposer { get; init; }

    public string Accent { get; init; } = "subtle";

    public bool RoundedCorners { get; init; }

    /// <summary>Every value valid: unknown choices fall back to their defaults, fonts are trimmed.</summary>
    public ChatAppearance Normalized() => this with
    {
        Shared = SharedAppearance.Of(this.Shared.Density, this.Shared.TextSize, this.Shared.Motion),
        FontFamily = CleanFont(this.FontFamily),
        CodeFontFamily = CleanFont(this.CodeFontFamily) is { Length: > 0 } code ? code : DefaultCodeFont,
        MessageWidth = Pick(MessageWidths, this.MessageWidth),
        ToolSteps = Pick(ToolStepModes, this.ToolSteps),
        Accent = Pick(AccentModes, this.Accent),
    };

    public bool IsCompact => this.Shared.Density == "compact";

    /// <summary>The chat's text size relative to the environment font: Visual Studio's 90% and 111% font sizes (VS Code uses 92% and 112%).</summary>
    public double FontScale => this.Shared.TextSize switch { "small" => 0.9, "large" => 1.11, _ => 1.0 };

    /// <summary>Whether animations are off: "reduced", or "system" while Windows has animations turned off.</summary>
    public bool ReducedMotion(bool systemAnimationsOn) => this.Shared.Motion == "reduced" || !systemAnimationsOn;

    /// <summary>Space around each conversation row (a Thickness: left,top,right,bottom or horizontal,vertical).</summary>
    public string RowMargin => this.IsCompact ? "10,3" : "12,6";

    /// <summary>Padding inside cards: your messages, approvals, code blocks.</summary>
    public string CardPadding => this.IsCompact ? "8,4" : "10,6";

    /// <summary>Space between cards where the rows have no margin of their own (SSMS).</summary>
    public string CardMargin => this.IsCompact ? "0,2" : "0,4";

    /// <summary>Space around the composer box.</summary>
    public string ComposerMargin => this.IsCompact ? "8,4,8,8" : "12,6,12,12";

    public string ComposerPadding => this.IsCompact ? "4" : "6";

    /// <summary>The prompt box's height when empty: one line for the compact composer.</summary>
    public double ComposerMinHeight => this.CompactComposer ? 28 : this.IsCompact ? 40 : 52;

    /// <summary>Corner radius of cards and the composer (square keeps Visual Studio's flat look).</summary>
    public string CornerRadius => !this.RoundedCorners ? "0" : this.IsCompact ? "3" : "4";

    /// <summary>The conversation's maximum width in device-independent pixels (a large number for "full").</summary>
    public double MessageMaxWidth => this.MessageWidth switch { "readable" => 860, "narrow" => 640, _ => 100000 };

    /// <summary>Tool steps start expanded.</summary>
    public bool ExpandToolSteps => this.ToolSteps == "expanded";

    /// <summary>Tool steps are not shown at all (approvals still are).</summary>
    public bool HideToolSteps => this.ToolSteps == "hidden";

    public bool UseAccent => this.Accent == "accent";

    /// <summary>A font size scaled for the text size setting, rounded to half a point.</summary>
    public double Scale(double environmentSize) => Math.Round(environmentSize * this.FontScale * 2, MidpointRounding.AwayFromZero) / 2;

    private static string Pick(string[] allowed, string? value) =>
        allowed.FirstOrDefault(v => string.Equals(v, value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? allowed[0];

    /// <summary>A font family list as WPF reads it ("A, B"); characters WPF would reject are dropped.</summary>
    private static string CleanFont(string? font)
    {
        if (string.IsNullOrWhiteSpace(font))
        {
            return string.Empty;
        }

        var parts = font!.Split(',').Select(p => new string(p.Where(c => !char.IsControl(c) && c != '"' && c != '{' && c != '}').ToArray()).Trim()).Where(p => p.Length > 0);
        return string.Join(", ", parts);
    }

    /// <summary>For logs.</summary>
    public override string ToString() => string.Format(
        CultureInfo.InvariantCulture,
        "density={0} textSize={1} motion={2} font='{3}' code='{4}' width={5} suggestions={6} toolSteps={7} compactComposer={8} accent={9} rounded={10}",
        this.Shared.Density, this.Shared.TextSize, this.Shared.Motion, this.FontFamily, this.CodeFontFamily, this.MessageWidth, this.ShowSuggestions, this.ToolSteps, this.CompactComposer, this.Accent, this.RoundedCorners);
}

/// <summary>
/// Where the chat window opens. Visual Studio (VisualStudio.Extensibility) fixes a tool window's placement when the
/// extension is built, so each position is its own tool window with that placement and the chat moves by hiding one
/// and showing another; SSMS (in-process) moves its one window frame.
/// </summary>
public static class ChatPlacement
{
    public const string SolutionExplorer = "solutionExplorer";
    public const string Right = "right";
    public const string Left = "left";
    public const string Bottom = "bottom";
    public const string Document = "document";
    public const string Floating = "floating";

    /// <summary>Every position Visual Studio offers, the default first.</summary>
    public static readonly string[] All = [SolutionExplorer, Right, Left, Bottom, Document, Floating];

    /// <summary>The positions SSMS offers (its in-process frame API docks, tabs in the document well, or floats).</summary>
    public static readonly string[] Ssms = [SolutionExplorer, Bottom, Document, Floating];

    public const string Default = SolutionExplorer;

    /// <summary>A known position, or the default.</summary>
    public static string Normalize(string? id) =>
        All.FirstOrDefault(p => string.Equals(p, id?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Default;

    /// <summary>What the position is called in menus and settings.</summary>
    public static string Label(string id) => Normalize(id) switch
    {
        Right => "Right of the editor",
        Left => "Left of the editor",
        Bottom => "Bottom, with Output and Error List",
        Document => "Editor tab",
        Floating => "Floating window",
        _ => "Beside Solution Explorer",
    };
}

/// <summary>
/// Keeps the shared appearance values of an editor (Visual Studio, SSMS) and of the agent's config.json in step. The
/// editor remembers what it last agreed with the agent (<c>lastSynced</c>): a value the user changed in the editor since
/// then is sent to the agent; otherwise the agent's value (changed in VS Code or the CLI) is taken.
/// </summary>
public static class AppearanceSync
{
    /// <summary>What to do with one shared key.</summary>
    public sealed record Plan(IReadOnlyDictionary<string, string> Push, IReadOnlyDictionary<string, string> Pull)
    {
        public bool IsEmpty => this.Push.Count == 0 && this.Pull.Count == 0;
    }

    /// <summary>
    /// Decides, key by key, what to send to the agent and what to take from it. With nothing synced before, a value the
    /// user chose in the editor (not the default) wins over the agent's default, and the agent's choice wins otherwise.
    /// </summary>
    public static Plan Decide(SharedAppearance local, SharedAppearance? lastSynced, SharedAppearance? agent)
    {
        var push = new Dictionary<string, string>();
        var pull = new Dictionary<string, string>();
        if (agent is null)
        {
            return new Plan(push, pull);
        }

        foreach (string key in AppearanceKeys.Shared)
        {
            string mine = local.Get(key);
            string theirs = agent.Get(key);
            if (mine == theirs)
            {
                continue;
            }

            bool changedHere = lastSynced is null ? mine != AppearanceKeys.Default(key) && theirs == AppearanceKeys.Default(key) : mine != lastSynced.Get(key);
            if (changedHere)
            {
                push[key] = mine;
            }
            else
            {
                pull[key] = theirs;
            }
        }

        return new Plan(push, pull);
    }

    /// <summary>The <c>_localpilot/settings/set</c> parameters for one key.</summary>
    public static JsonObject SetRequest(string key, string value) => new() { ["key"] = key, ["value"] = AppearanceKeys.Normalize(key, value) };

    /// <summary>The last agreed values, kept in a small JSON file (null when there is none or it cannot be read).</summary>
    public static SharedAppearance? LoadState(string file)
    {
        try
        {
            return File.Exists(file) ? SharedAppearance.FromJson(JsonNode.Parse(File.ReadAllText(file))) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Saves the last agreed values; a failure only means the next start asks again.</summary>
    public static void SaveState(string file, SharedAppearance values)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, values.ToJson().ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not saved: the next start compares with the defaults instead.
        }
    }
}
