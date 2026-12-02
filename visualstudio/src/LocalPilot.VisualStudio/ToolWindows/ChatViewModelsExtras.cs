using System.Runtime.Serialization;
using LocalPilot.Acp.Chat;
using Microsoft.VisualStudio.Extensibility.UI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>A background worker's lane (Multitask, parallel subagents): what it works on, what it is doing, Stop.</summary>
[DataContract]
internal sealed class WorkerViewModel
{
    public WorkerViewModel(WorkerLane lane, IAsyncCommand stop)
    {
        this.ChildId = lane.ChildId;
        this.Title = lane.Label.Length > 0 ? lane.Label : lane.Agent;
        this.Agent = lane.Model is { Length: > 0 } m ? $"{lane.Agent} · {m}" : lane.Agent;
        this.IsRunning = lane.IsRunning;
        this.Detail = lane.Status switch
        {
            "running" => lane.Activity.Length > 0 ? lane.Activity : "Working…",
            "done" => "Done",
            "stopped" => "Stopped",
            _ => lane.Error is { Length: > 0 } e ? $"Failed: {e}" : "Failed",
        };
        this.Icon = lane.Status switch
        {
            "running" => "KnownMonikers.StatusRunning",
            "done" => "KnownMonikers.StatusOK",
            "stopped" => "KnownMonikers.StatusStopped",
            _ => "KnownMonikers.StatusError",
        };
        this.StopCommand = stop;
        this.AutomationName = $"{this.Title}, {this.Agent}: {this.Detail}";
    }

    public string ChildId { get; }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string Agent { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public string Icon { get; }

    [DataMember]
    public bool IsRunning { get; }

    [DataMember]
    public IAsyncCommand StopCommand { get; }

    [DataMember]
    public string AutomationName { get; }
}

/// <summary>A message typed while LocalPilot works: read at its next step (steer) or sent after the turn.</summary>
[DataContract]
internal sealed class QueuedViewModel
{
    public QueuedViewModel(QueuedMessage m, IAsyncCommand remove, IAsyncCommand edit)
    {
        this.Id = m.Id;
        this.Text = m.Display.Replace("\n", " ", StringComparison.Ordinal);
        this.KindText = m.Kind == QueuedKind.Steer ? "Next step" : "After this turn";
        this.Tooltip = m.Kind == QueuedKind.Steer ? "LocalPilot reads this at its next step" : "Sent as its own message when this turn ends";
        this.RemoveCommand = remove;
        this.EditCommand = edit;
        this.AutomationName = $"Queued for {this.KindText.ToLowerInvariant()}: {this.Text}";
    }

    public string Id { get; }

    [DataMember]
    public string Text { get; }

    [DataMember]
    public string KindText { get; }

    [DataMember]
    public string Tooltip { get; }

    [DataMember]
    public IAsyncCommand RemoveCommand { get; }

    /// <summary>Takes it off the queue and back into the box.</summary>
    [DataMember]
    public IAsyncCommand EditCommand { get; }

    [DataMember]
    public string AutomationName { get; }
}

/// <summary>An entry of the <c>@</c> menu: a file, a folder, project context or a URL.</summary>
[DataContract]
internal sealed class MentionViewModel : NotifyPropertyChangedObject
{
    private bool isSelected;

    public MentionViewModel(LocalPilot.Acp.Protocol.MentionItem item, IAsyncCommand pick)
    {
        this.Item = item;
        this.Label = item.Kind == "folder" && !item.Label.EndsWith("/", StringComparison.Ordinal) ? item.Label + "/" : item.Label;
        this.Detail = item.Detail;
        this.Icon = item.Kind switch
        {
            "folder" => "KnownMonikers.FolderClosed",
            "special" => "KnownMonikers.Search",
            "url" => "KnownMonikers.Web",
            _ => "KnownMonikers.Document",
        };
        this.PickCommand = pick;
        this.AutomationName = $"{this.Label}: {this.Detail}";
    }

    public LocalPilot.Acp.Protocol.MentionItem Item { get; }

    [DataMember]
    public string Label { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public string Icon { get; }

    [DataMember]
    public string AutomationName { get; }

    [DataMember]
    public bool IsSelected
    {
        get => this.isSelected;
        set => this.SetProperty(ref this.isSelected, value);
    }

    [DataMember]
    public IAsyncCommand PickCommand { get; }
}

/// <summary>A turn of the chat that can be restored (its files, the conversation, or both).</summary>
[DataContract]
internal sealed class CheckpointViewModel
{
    public CheckpointViewModel(LocalPilot.Acp.Protocol.ChatTurn turn, IAsyncCommand both, IAsyncCommand files, IAsyncCommand chat)
    {
        this.Title = $"{turn.N}. {(turn.Prompt.Length > 0 ? turn.Prompt : "(images only)")}";
        this.Detail = !turn.HasCheckpoint ? "No checkpoint: only the conversation can be rewound"
            : turn.Files == 0 ? "No file changes since"
            : turn.Files == 1 ? "1 file changed since" : $"{turn.Files} files changed since";
        this.HasCheckpoint = turn.HasCheckpoint;
        this.RestoreCommand = both;
        this.FilesCommand = files;
        this.ChatCommand = chat;
        this.AutomationName = $"Turn {this.Title}. {this.Detail}";
    }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string Detail { get; }

    /// <summary>Files can be restored (Restore and Files only are offered).</summary>
    [DataMember]
    public bool HasCheckpoint { get; }

    /// <summary>Restore the files and rewind the conversation to before this turn.</summary>
    [DataMember]
    public IAsyncCommand RestoreCommand { get; }

    [DataMember]
    public IAsyncCommand FilesCommand { get; }

    [DataMember]
    public IAsyncCommand ChatCommand { get; }

    [DataMember]
    public string AutomationName { get; }
}
