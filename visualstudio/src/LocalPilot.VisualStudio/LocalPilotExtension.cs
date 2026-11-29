using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.Extensibility;

namespace LocalPilot.VisualStudio;

/// <summary>
/// LocalPilot for Visual Studio: the LocalPilot agent (the bundled <c>localpilot</c> CLI, started as an Agent Client
/// Protocol server) in a chat tool window, with approvals, edits through the editor and context menu commands.
/// </summary>
[VisualStudioContribution]
internal sealed class LocalPilotExtension : Extension
{
    public override ExtensionConfiguration ExtensionConfiguration => new()
    {
        Metadata = new(
            id: "LocalPilot.VisualStudio",
            version: this.ExtensionAssemblyVersion,
            publisherName: "localpilot",
            displayName: "LocalPilot",
            description: "The AI coding agent that runs on your machine: chat, edits and approvals with Ollama, LM Studio, llama.cpp, vLLM or your own cloud key. Private, offline, free.")
        {
            Icon = "Images\\logo.png",
            License = "LICENSE.txt",
            MoreInfo = "https://isathish.github.io/localpilot/docs/visual-studio/",
            Tags = ["AI", "agent", "chat", "ollama", "local llm", "copilot", "lm studio", "llama.cpp", "privacy", "offline"],
            InstallationTargetVersion = "[17.14,19.0)",
            Preview = false,
        },
    };

    protected override void InitializeServices(IServiceCollection serviceCollection)
    {
        base.InitializeServices(serviceCollection);
        serviceCollection.AddSingleton<LocalPilotService>();
    }
}
