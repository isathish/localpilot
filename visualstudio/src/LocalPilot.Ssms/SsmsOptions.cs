using System.ComponentModel;
using Microsoft.VisualStudio.Shell;

namespace LocalPilot.Ssms;

/// <summary>
/// Tools > Options > LocalPilot > General. Only what SSMS needs to start the agent; providers, models, approvals and the
/// rest are LocalPilot's own settings in ~/.localpilot/config.json, shared with the CLI, VS Code and Visual Studio.
/// </summary>
[DesignerCategory("code")]
public sealed class SsmsOptions : DialogPage
{
    [Category("Agent")]
    [DisplayName("Node.js path")]
    [Description("node.exe (or its folder) to run LocalPilot with. Empty: detect Node.js 18.17 or newer on PATH and in the usual install folders. Download: https://nodejs.org/en/download")]
    public string NodePath { get; set; } = string.Empty;

    [Category("Agent")]
    [DisplayName("Extra CLI arguments")]
    [Description("Added after --acp when LocalPilot starts, for example: -m ollama/qwen3:8b --no-mcp. Restart LocalPilot (the chat's Restart button) to apply.")]
    public string ExtraArgs { get; set; } = string.Empty;

    [Category("Chat")]
    [DisplayName("Default mode")]
    [Description("The mode a new chat starts in: agent (reads, edits and runs commands, with approvals), ask (read-only answers) or plan.")]
    [DefaultValue("agent")]
    public string DefaultMode { get; set; } = "agent";
}
