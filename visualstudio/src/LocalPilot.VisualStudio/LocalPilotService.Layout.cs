using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Hosting;
using LocalPilot.Acp.Management;
using LocalPilot.VisualStudio.ToolWindows;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Settings;
using Microsoft.VisualStudio.Extensibility.Shell;

namespace LocalPilot.VisualStudio;

/// <summary>
/// Where the chat is and how it looks: Tools > Options > LocalPilot > Chat position and appearance, the Move Chat To
/// commands, and keeping the shared density / text size / motion in step with ~/.localpilot/config.json.
/// </summary>
internal sealed partial class LocalPilotService
{
    private readonly SemaphoreSlim appearanceGate = new(1, 1);
    private readonly AppearanceViewModel appearanceViewModel = new();
    private readonly string appearanceStateFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalPilot", "visualstudio-appearance.json");
    private ChatAppearance appearance = ChatAppearance.Default;
    private SharedAppearance? lastSyncedAppearance;
    private bool appearanceStateLoaded;
    private string? chatPosition;
    private string? visibleChatPosition;
    private IDisposable? appearanceSubscription;

    /// <summary>The chat's and the Settings page's look (bound as <c>Appearance.*</c> in their XAML).</summary>
    public AppearanceViewModel Appearance => this.appearanceViewModel;

    /// <summary>The position the chat opens in (Tools > Options > LocalPilot > Chat position).</summary>
    public async Task<string> ChatPositionAsync(CancellationToken cancellationToken) =>
        this.chatPosition ??= ChatPlacement.Normalize(await this.ReadSettingAsync(AppearanceSettings.ChatPosition, ChatPlacement.Default, cancellationToken));

    /// <summary>
    /// A chat window became visible. Returns false when it is not the current position's window: it hides itself and the
    /// current one opens instead (so a saved layout or the startup constraint never shows a second chat).
    /// </summary>
    public async Task<bool> OnChatWindowShownAsync(string placement, CancellationToken cancellationToken)
    {
        string current = await this.ChatPositionAsync(cancellationToken);
        if (placement == current)
        {
            this.visibleChatPosition = placement;
            return true;
        }

        await this.HideChatWindowAsync(placement, cancellationToken);
        await this.ShowChatWindowAsync(current, this.ShowRequested || !this.IsStartupShow, cancellationToken);
        return false;
    }

    /// <summary>A chat window was hidden (closed, or another tab took the front of its group).</summary>
    public void OnChatWindowHidden(string placement)
    {
        if (this.visibleChatPosition == placement)
        {
            this.visibleChatPosition = null;
        }
    }

    /// <summary>Moves the chat to a position, opens it there and saves the position in Tools > Options.</summary>
    public async Task MoveChatAsync(string placement, CancellationToken cancellationToken)
    {
        string target = ChatPlacement.Normalize(placement);
        string old = await this.ChatPositionAsync(cancellationToken);
        this.chatPosition = target;
        this.ShowRequested = true;
        if (old != target)
        {
            await this.HideChatWindowAsync(old, cancellationToken);
        }

        await this.ShowChatWindowAsync(target, activate: true, cancellationToken);
        try
        {
            await this.extensibility.Settings().WriteAsync(b => b.WriteSetting(AppearanceSettings.ChatPosition, target), "LocalPilot: chat position", cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.LogAsync($"Could not save the chat position: {e.Message}");
        }
    }

    /// <summary>The chat toolbar's Move button: asks where to.</summary>
    public async Task PickChatPositionAsync(CancellationToken cancellationToken)
    {
        string current = await this.ChatPositionAsync(cancellationToken);
        var choices = new ChoiceResultCollection<int>();
        for (int i = 0; i < ChatPlacement.All.Length; i++)
        {
            string p = ChatPlacement.All[i];
            choices.Add(p == current ? $"{ChatPlacement.Label(p)} (current)" : ChatPlacement.Label(p), i);
        }

        var options = new PromptOptions<int>(choices, Math.Max(0, Array.IndexOf(ChatPlacement.All, current)), -1) { Title = "Move LocalPilot Chat" };
        int picked = await this.extensibility.Shell().ShowPromptAsync("Where should the LocalPilot chat go?", options, cancellationToken);
        if (picked >= 0 && picked < ChatPlacement.All.Length)
        {
            await this.MoveChatAsync(ChatPlacement.All[picked], cancellationToken);
        }
    }

    /// <summary>Shows the chat in its current position.</summary>
    private async Task ShowChatWindowAsync(bool activate, CancellationToken cancellationToken) =>
        await this.ShowChatWindowAsync(await this.ChatPositionAsync(cancellationToken), activate, cancellationToken);

    /// <summary>Shows the chat window of a position (see ChatPlacementWindows.cs).</summary>
    private Task ShowChatWindowAsync(string placement, bool activate, CancellationToken cancellationToken)
    {
        var shell = this.extensibility.Shell();
        return ChatPlacement.Normalize(placement) switch
        {
            ChatPlacement.Right => shell.ShowToolWindowAsync<ChatRightToolWindow>(activate, cancellationToken),
            ChatPlacement.Left => shell.ShowToolWindowAsync<ChatLeftToolWindow>(activate, cancellationToken),
            ChatPlacement.Bottom => shell.ShowToolWindowAsync<ChatBottomToolWindow>(activate, cancellationToken),
            ChatPlacement.Document => shell.ShowToolWindowAsync<ChatDocumentToolWindow>(activate, cancellationToken),
            ChatPlacement.Floating => shell.ShowToolWindowAsync<ChatFloatingToolWindow>(activate, cancellationToken),
            _ => shell.ShowToolWindowAsync<ChatToolWindow>(activate, cancellationToken),
        };
    }

    /// <summary>Hides the chat window of a position.</summary>
    private Task HideChatWindowAsync(string placement, CancellationToken cancellationToken)
    {
        var shell = this.extensibility.Shell();
        return ChatPlacement.Normalize(placement) switch
        {
            ChatPlacement.Right => shell.HideToolWindowAsync<ChatRightToolWindow>(cancellationToken),
            ChatPlacement.Left => shell.HideToolWindowAsync<ChatLeftToolWindow>(cancellationToken),
            ChatPlacement.Bottom => shell.HideToolWindowAsync<ChatBottomToolWindow>(cancellationToken),
            ChatPlacement.Document => shell.HideToolWindowAsync<ChatDocumentToolWindow>(cancellationToken),
            ChatPlacement.Floating => shell.HideToolWindowAsync<ChatFloatingToolWindow>(cancellationToken),
            _ => shell.HideToolWindowAsync<ChatToolWindow>(cancellationToken),
        };
    }

    /// <summary>Reads the appearance settings, follows their changes, and syncs the shared ones whenever the agent starts.</summary>
    private void InitializeLayout()
    {
        this.host.StatusChanged += () =>
        {
            if (this.host.Status == AgentStatus.Ready)
            {
                _ = Task.Run(() => this.SyncAppearanceAsync(this.disposed.Token));
            }
        };
        _ = Task.Run(() => this.WatchAppearanceAsync(this.disposed.Token));
    }

    private async Task WatchAppearanceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var settings = this.extensibility.Settings();
            this.OnAppearanceSettings(await settings.ReadEffectiveValuesAsync([AppearanceSettings.Category], cancellationToken));
            this.appearanceSubscription = await settings.SubscribeAsync([AppearanceSettings.Category], cancellationToken, this.OnAppearanceSettings);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.LogAsync($"Could not read the chat appearance settings: {e.Message}");
        }
    }

    /// <summary>Tools > Options changed (or was read): restyle the windows at once, move the chat, sync shared values.</summary>
    private void OnAppearanceSettings(SettingValues values)
    {
        var before = this.appearance;
        var next = AppearanceSettings.Read(values, before);
        this.appearance = next;
        this.ui.Post(_ => this.appearanceViewModel.Update(next), null);
        if (next.Shared != before.Shared && this.IsReady)
        {
            _ = Task.Run(() => this.SyncAppearanceAsync(this.disposed.Token));
        }

        if (values.ContainsKey(AppearanceSettings.ChatPosition))
        {
            string position = ChatPlacement.Normalize(values.ValueOrDefault(AppearanceSettings.ChatPosition, ChatPlacement.Default));
            if (this.chatPosition is null)
            {
                this.chatPosition = position;
            }
            else if (position != this.chatPosition)
            {
                // Changed in Tools > Options: an open chat moves now, a closed one opens there next time.
                bool open = this.visibleChatPosition is not null;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (open)
                        {
                            await this.MoveChatAsync(position, this.disposed.Token);
                        }
                        else
                        {
                            this.chatPosition = position;
                        }
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        await this.LogAsync($"Could not move the chat: {e.Message}");
                    }
                });
            }
        }
    }

    /// <summary>
    /// Brings density, text size and motion in step with the agent's config.json (shared with VS Code and the CLI): what
    /// the user changed here since the last sync is saved there, anything else is taken from there.
    /// </summary>
    private async Task SyncAppearanceAsync(CancellationToken cancellationToken)
    {
        if (!this.IsReady || !this.host.Supports(ManageMethods.SettingsGet) || !this.host.Supports(ManageMethods.SettingsSet))
        {
            return;
        }

        await this.appearanceGate.WaitAsync(cancellationToken);
        try
        {
            if (!this.appearanceStateLoaded)
            {
                this.lastSyncedAppearance = AppearanceSync.LoadState(this.appearanceStateFile);
                this.appearanceStateLoaded = true;
            }

            var agent = SharedAppearance.FromSettings(await this.host.CallExtensionAsync(ManageMethods.SettingsGet, null, cancellationToken));
            if (agent is null)
            {
                return; // An older CLI: Visual Studio keeps its own values.
            }

            var plan = AppearanceSync.Decide(this.appearance.Shared, this.lastSyncedAppearance, agent);
            var agreed = agent;
            foreach (var (key, value) in plan.Push)
            {
                try
                {
                    await this.host.CallExtensionAsync(ManageMethods.SettingsSet, AppearanceSync.SetRequest(key, value), cancellationToken);
                    agreed = agreed.With(key, value);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The organization's policy may lock the key: Visual Studio takes the agent's value below.
                    await this.LogAsync($"Could not save {key} to LocalPilot's settings: {e.Message}");
                }
            }

            var pull = plan.Pull.Concat(plan.Push.Where(kv => agreed.Get(kv.Key) != kv.Value).Select(kv => new KeyValuePair<string, string>(kv.Key, agreed.Get(kv.Key)))).ToList();
            if (pull.Count > 0)
            {
                await this.extensibility.Settings().WriteAsync(
                    b =>
                    {
                        foreach (var (key, value) in pull)
                        {
                            b.WriteSetting(AppearanceSettings.ForSharedKey(key), value);
                        }
                    },
                    "LocalPilot: appearance from ~/.localpilot/config.json",
                    cancellationToken);
            }

            if (this.lastSyncedAppearance != agreed)
            {
                this.lastSyncedAppearance = agreed;
                AppearanceSync.SaveState(this.appearanceStateFile, agreed);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await this.LogAsync($"Could not sync the chat appearance with LocalPilot's settings: {e.Message}");
        }
        finally
        {
            this.appearanceGate.Release();
        }
    }
}
