using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.TaskStatusCenter;
using Task = System.Threading.Tasks.Task;

namespace LocalPilot.Ssms.Native;

/// <summary>
/// The running turn in SSMS's Task Status Center (IVsTaskStatusCenterService), like a build: "LocalPilot is working"
/// with the current step ("Waiting for your approval: …"); cancelling it there stops the turn.
/// </summary>
internal sealed class TurnProgress
{
    private readonly IVsTaskStatusCenterService? service;
    private readonly Func<Task> stop;
    private ITaskHandler? handler;
    private TaskCompletionSource<bool>? done;
    private CancellationTokenRegistration cancelled;
    private string? lastText;

    public TurnProgress(IVsTaskStatusCenterService? service, Func<Task> stop)
    {
        this.service = service;
        this.stop = stop;
    }

    /// <summary>A turn runs (or waits for an approval): starts the entry if needed and shows <paramref name="text"/>.</summary>
    public void Update(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (this.service is null)
        {
            return;
        }

        if (this.handler is null)
        {
            var options = default(TaskHandlerOptions);
            options.Title = "LocalPilot is working";
            options.ActionsAfterCompletion = CompletionActions.None;
            var data = default(TaskProgressData);
            data.CanBeCanceled = true;
            data.ProgressText = text;
            this.handler = this.service.PreRegister(options, data);
            this.done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            this.handler.RegisterTask(this.done.Task);
            var stopTurn = this.stop;
            this.cancelled = this.handler.UserCancellation.Register(() => _ = Task.Run(stopTurn));
            this.lastText = text;
            return;
        }

        if (text != this.lastText)
        {
            var data = default(TaskProgressData);
            data.CanBeCanceled = true;
            data.ProgressText = text;
            this.handler.Progress.Report(data);
            this.lastText = text;
        }
    }

    /// <summary>The turn ended: the entry completes (any thread).</summary>
    public void Complete()
    {
        this.cancelled.Dispose();
        this.cancelled = default;
        this.done?.TrySetResult(true);
        this.done = null;
        this.handler = null;
        this.lastText = null;
    }
}
