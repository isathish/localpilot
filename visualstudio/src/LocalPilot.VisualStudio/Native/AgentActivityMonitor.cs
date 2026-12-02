using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Hosting;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.RpcContracts.ProgressReporting;

namespace LocalPilot.VisualStudio.Native;

/// <summary>
/// Follows the agent (status, turn, approval cards, model) and keeps Visual Studio's native surfaces in step: the
/// LocalPilot toolbar's status button, the running turn's Task Status Center entry ("Waiting for your approval: …"),
/// and a time-stamped line in the LocalPilot Output pane for each change. VisualStudio.Extensibility has no status bar
/// or InfoBar API out of process (17.14 and 18.x), so the toolbar button and the Task Status Center stand in for them.
/// </summary>
internal sealed class AgentActivityMonitor
{
    private readonly AgentHost host;
    private readonly Func<string, Task> log;
    private readonly object gate = new();
    private ProgressReporter? turnProgress;
    private string? lastProgressText;
    private int queued;

    public AgentActivityMonitor(AgentHost host, Func<string, Task> log)
    {
        this.host = host;
        this.log = log;
        this.Current = AgentActivities.Describe(AgentActivity.Stopped, null);

        // The chat raises its events under its lock: only queue a refresh here.
        host.StatusChanged += this.Queue;
        host.Chat.StateChanged += this.Queue;
        host.Chat.ItemAdded += item =>
        {
            if (item is PermissionItem)
            {
                this.Queue();
            }
        };
        host.Chat.ItemChanged += item =>
        {
            if (item is PermissionItem)
            {
                this.Queue();
            }
        };
    }

    /// <summary>Raised (on a background thread) when the text, icon or activity changes.</summary>
    public event Action<ActivityDisplay>? Changed;

    /// <summary>What the agent is doing now.</summary>
    public ActivityDisplay Current { get; private set; }

    /// <summary>
    /// The running turn's Task Status Center entry: its description follows the turn (working, waiting for an
    /// approval) until the returned handle is disposed.
    /// </summary>
    public IDisposable TrackTurn(ProgressReporter? progress)
    {
        lock (this.gate)
        {
            this.turnProgress = progress;
            this.lastProgressText = null;
        }

        this.Queue();
        return new Untrack(this, progress);
    }

    private void Queue()
    {
        // Coalesce bursts (a streaming turn changes state often).
        if (Interlocked.Exchange(ref this.queued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(100);
            Interlocked.Exchange(ref this.queued, 0);
            await this.RefreshAsync();
        });
    }

    private async Task RefreshAsync()
    {
        try
        {
            var chat = this.host.Chat;
            var pending = chat.PendingPermissions;
            var activity = AgentActivities.From(this.host.Status, chat.IsBusy, pending.Count);
            string? model = AgentActivities.ModelName(chat.Models, chat.CurrentModelId);
            string? detail = activity switch
            {
                AgentActivity.WaitingForApproval => pending.FirstOrDefault()?.Request.Title,
                AgentActivity.Error => this.host.StatusDetail,
                _ => null,
            };
            var next = AgentActivities.Describe(activity, model, detail);

            ActivityDisplay previous;
            ProgressReporter? progress;
            string? progressText = null;
            lock (this.gate)
            {
                previous = this.Current;
                this.Current = next;
                progress = this.turnProgress;
                if (progress is not null && activity is AgentActivity.Working or AgentActivity.WaitingForApproval)
                {
                    string text = AgentActivities.ProgressText(activity, model, detail);
                    if (text != this.lastProgressText)
                    {
                        this.lastProgressText = progressText = text;
                    }
                }
            }

            if (progressText is not null)
            {
                progress!.Report(new ProgressStatus(null, progressText));
            }

            if (previous != next)
            {
                this.Changed?.Invoke(next);
                if (AgentActivities.TransitionLine(previous.Activity, next.Activity, model, detail) is { } line)
                {
                    await this.log(line);
                }
            }
        }
        catch (Exception e)
        {
            await this.log($"Status update failed: {e.Message}");
        }
    }

    private sealed class Untrack(AgentActivityMonitor owner, ProgressReporter? progress) : IDisposable
    {
        public void Dispose()
        {
            lock (owner.gate)
            {
                if (ReferenceEquals(owner.turnProgress, progress))
                {
                    owner.turnProgress = null;
                }
            }
        }
    }
}
