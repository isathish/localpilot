using System.ComponentModel.Design;
using System.IO;
using System.Runtime.InteropServices;
using EnvDTE80;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Management;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace LocalPilot.Ssms.Chat;

/// <summary>
/// Where the SSMS chat is and how it looks. SSMS loads in-process packages, so unlike Visual Studio's out-of-process
/// extension this one moves its real window frame at run time (<see cref="IVsWindowFrame"/>: dock, document tab, float)
/// and docks it beside another tool window through EnvDTE's linked windows. Density, text size and motion are kept in
/// step with the agent's ~/.localpilot/config.json (shared with VS Code, the CLI and Visual Studio).
/// </summary>
public sealed class SsmsChatLayout
{
    private readonly AsyncPackage package;
    private readonly SsmsAppearanceOptions options;
    private readonly Func<ChatPaneViewModel> viewModel;
    private readonly Action<string> log;
    private readonly string stateFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalPilot", "ssms-appearance.json");
    private readonly SemaphoreSlim syncGate = new(1, 1);
    private DTE2? dte;
    private ChatToolWindow? window;
    private AgentHost? watched;
    private SharedAppearance? lastSynced;
    private bool stateLoaded;
    private SharedAppearance appliedShared;

    public SsmsChatLayout(AsyncPackage package, SsmsAppearanceOptions options, Func<ChatPaneViewModel> viewModel, Action<string> log)
    {
        this.package = package;
        this.options = options;
        this.viewModel = viewModel;
        this.log = log;
        this.appliedShared = options.Shared;
        options.Changed += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            this.OnOptionsChanged();
        };
        VSColorTheme.ThemeChanged += _ =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            this.Restyle();
        };
    }

    /// <summary>The package's layout, for the tool window to find when its frame is created.</summary>
    public static SsmsChatLayout? Current { get; set; }

    /// <summary>Adds Window > Move LocalPilot Chat To (the positions and Reset Chat Position).</summary>
    public void Register(OleMenuCommandService commands, DTE2? dte)
    {
        this.dte = dte;
        foreach (var (id, position) in new[]
        {
            (PackageIds.MoveChatDocked, SsmsChatPosition.Docked),
            (PackageIds.MoveChatBottom, SsmsChatPosition.Bottom),
            (PackageIds.MoveChatDocument, SsmsChatPosition.DocumentTab),
            (PackageIds.MoveChatFloating, SsmsChatPosition.Floating),
        })
        {
            var p = position;
            commands.AddCommand(new MenuCommand((_, _) => this.Run(() => this.MoveAsync(p, reset: false)), new CommandID(PackageIds.CommandSet, id)));
        }

        commands.AddCommand(new MenuCommand((_, _) => this.Run(() => this.MoveAsync(SsmsChatPosition.Docked, reset: true)), new CommandID(PackageIds.CommandSet, PackageIds.ResetChatPosition)));
    }

    /// <summary>
    /// The chat's frame was created (ChatToolWindow.OnToolWindowCreated): style it, and move it when the position option
    /// changed since it was last applied (SSMS restores the frame where the user left it otherwise).
    /// </summary>
    public void Attach(ChatToolWindow chat)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        this.window = chat;
        this.Restyle();
        this.Watch(this.viewModel().Agent);
        if (this.options.AppliedPosition != this.options.PlacementId)
        {
            this.Run(() => this.MoveAsync(this.options.ChatPosition, reset: false));
        }
    }

    /// <summary>Moves the chat's frame and saves the position.</summary>
    public async Task MoveAsync(SsmsChatPosition position, bool reset)
    {
        await this.package.JoinableTaskFactory.SwitchToMainThreadAsync(this.package.DisposalToken);
        var chat = await this.package.ShowToolWindowAsync(typeof(ChatToolWindow), 0, create: true, this.package.DisposalToken) as ChatToolWindow;
        await this.package.JoinableTaskFactory.SwitchToMainThreadAsync(this.package.DisposalToken);
        if (chat?.Frame is not IVsWindowFrame frame)
        {
            return;
        }

        this.window = chat;
        switch (position)
        {
            case SsmsChatPosition.DocumentTab:
                ErrorHandler.ThrowOnFailure(frame.SetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, VSFRAMEMODE.VSFM_MdiChild));
                break;
            case SsmsChatPosition.Floating:
                ErrorHandler.ThrowOnFailure(frame.SetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, VSFRAMEMODE.VSFM_Float));
                break;
            case SsmsChatPosition.Bottom:
                ErrorHandler.ThrowOnFailure(frame.SetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, VSFRAMEMODE.VSFM_Dock));
                this.DockBeside(EnvDTE.Constants.vsWindowKindOutput);
                break;
            default:
                // Docked: back where it was docked last (at first, beside Solution Explorer: ProvideToolWindow). Reset
                // also tabs it into Solution Explorer's group again.
                ErrorHandler.ThrowOnFailure(frame.SetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, VSFRAMEMODE.VSFM_Dock));
                if (reset)
                {
                    this.DockBeside(EnvDTE.Constants.vsWindowKindSolutionExplorer);
                }

                break;
        }

        ErrorHandler.ThrowOnFailure(frame.Show());
        this.options.SetPosition(position, applied: true);
    }

    /// <summary>Tabs the chat into another tool window's group (EnvDTE linked windows); on failure it stays docked.</summary>
    private void DockBeside(string windowKind)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.dte is null)
        {
            return;
        }

        try
        {
            var target = this.dte.Windows.Item(windowKind);
            var chat = this.dte.Windows.Item("{" + PackageIds.ChatWindowGuidString + "}");
            target.Visible = true;
            if (target.LinkedWindowFrame?.LinkedWindows is { } group)
            {
                group.Add(chat);
            }
            else
            {
                this.dte.Windows.CreateLinkedWindowFrame(target, chat, EnvDTE.vsLinkedWindowType.vsLinkedWindowTypeTabbed);
            }

            chat.Activate();
        }
        catch (Exception e) when (e is COMException or ArgumentException or InvalidOperationException)
        {
            this.log($"LocalPilot: could not dock the chat beside {windowKind}: {e.Message}");
        }
    }

    private void OnOptionsChanged()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        this.Restyle();
        if (this.window is not null && this.options.AppliedPosition != this.options.PlacementId)
        {
            this.Run(() => this.MoveAsync(this.options.ChatPosition, reset: false));
        }

        if (this.options.Shared != this.appliedShared)
        {
            this.appliedShared = this.options.Shared;
            if (this.watched is { Status: AgentStatus.Ready } host)
            {
                this.Run(() => this.SyncAsync(host));
            }
        }
    }

    private void Restyle()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.window?.Control is { } control)
        {
            ChatAppearanceResources.Apply(control, this.options.ToAppearance());
        }
    }

    private void Watch(AgentHost host)
    {
        if (this.watched == host)
        {
            return;
        }

        this.watched = host;
        host.StatusChanged += () =>
        {
            if (host.Status == AgentStatus.Ready)
            {
                this.Run(() => this.SyncAsync(host));
            }
        };
        if (host.Status == AgentStatus.Ready)
        {
            this.Run(() => this.SyncAsync(host));
        }
    }

    /// <summary>The shared values: what changed here since the last sync goes to config.json, the rest comes from it.</summary>
    private async Task SyncAsync(AgentHost host)
    {
        if (host.Status != AgentStatus.Ready || !host.Supports(ManageMethods.SettingsGet) || !host.Supports(ManageMethods.SettingsSet))
        {
            return;
        }

        await this.syncGate.WaitAsync(this.package.DisposalToken).ConfigureAwait(false);
        try
        {
            if (!this.stateLoaded)
            {
                this.lastSynced = AppearanceSync.LoadState(this.stateFile);
                this.stateLoaded = true;
            }

            var agent = SharedAppearance.FromSettings(await host.CallExtensionAsync(ManageMethods.SettingsGet, null, this.package.DisposalToken).ConfigureAwait(false));
            if (agent is null)
            {
                return; // An older CLI: SSMS keeps its own values.
            }

            var local = this.options.Shared;
            var plan = AppearanceSync.Decide(local, this.lastSynced, agent);
            var agreed = agent;
            foreach (var kv in plan.Push)
            {
                try
                {
                    await host.CallExtensionAsync(ManageMethods.SettingsSet, AppearanceSync.SetRequest(kv.Key, kv.Value), this.package.DisposalToken).ConfigureAwait(false);
                    agreed = agreed.With(kv.Key, kv.Value);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    this.log($"LocalPilot: could not save {kv.Key} to LocalPilot's settings: {e.Message}");
                }
            }

            if (agreed != local)
            {
                await this.package.JoinableTaskFactory.SwitchToMainThreadAsync(this.package.DisposalToken);
                this.appliedShared = agreed;
                this.options.TakeShared(agreed);
            }

            if (this.lastSynced != agreed)
            {
                this.lastSynced = agreed;
                AppearanceSync.SaveState(this.stateFile, agreed);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.log($"LocalPilot: could not sync the chat appearance with LocalPilot's settings: {e.Message}");
        }
        finally
        {
            this.syncGate.Release();
        }
    }

    private void Run(Func<Task> work) => _ = this.package.JoinableTaskFactory.RunAsync(async () =>
    {
        try
        {
            await work();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.log($"LocalPilot: {e.Message}");
        }
    });
}
