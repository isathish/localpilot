using System.Runtime.Serialization;
using LocalPilot.Acp.Text;
using Microsoft.VisualStudio.Extensibility.UI;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>A block of rendered markdown (paragraph, heading, list item, quote, rule, table or code).</summary>
[DataContract]
internal sealed class BlockViewModel : NotifyPropertyChangedObject
{
    private string kind = "paragraph";
    private string text = string.Empty;
    private string language = string.Empty;
    private string marker = string.Empty;
    private string margin = "0,2,0,2";
    private string filePath = string.Empty;
    private bool isClosed = true;

    [DataMember]
    public string Kind
    {
        get => this.kind;
        set => this.SetProperty(ref this.kind, value);
    }

    [DataMember]
    public string Text
    {
        get => this.text;
        set => this.SetProperty(ref this.text, value);
    }

    [DataMember]
    public string Language
    {
        get => this.language;
        set => this.SetProperty(ref this.language, value);
    }

    [DataMember]
    public string Marker
    {
        get => this.marker;
        set => this.SetProperty(ref this.marker, value);
    }

    /// <summary>The block's margin ("left,top,right,bottom"; nested list items are indented).</summary>
    [DataMember]
    public string Margin
    {
        get => this.margin;
        set => this.SetProperty(ref this.margin, value);
    }

    public void Update(MarkdownBlock b)
    {
        this.Kind = b.Kind switch
        {
            MarkdownBlockKind.Heading => b.Level <= 2 ? "heading" : "subheading",
            MarkdownBlockKind.Code => "code",
            MarkdownBlockKind.ListItem => "item",
            MarkdownBlockKind.Quote => "quote",
            MarkdownBlockKind.Rule => "rule",
            MarkdownBlockKind.Table => "table",
            _ => "paragraph",
        };
        this.Text = b.Text;
        this.Language = b.Language ?? string.Empty;
        this.Marker = b.Marker ?? string.Empty;
        this.Margin = $"{(b.Kind == MarkdownBlockKind.ListItem ? b.Level * 16 : 0)},2,0,2";
        this.FilePath = b.FilePath ?? string.Empty;
        this.IsClosed = b.IsClosed;
    }

    /// <summary>Copy (code blocks): puts the block's text on the clipboard.</summary>
    [DataMember]
    public IAsyncCommand? CopyCommand { get; set; }

    /// <summary>Insert at cursor (code blocks): replaces the selection in the last active editor.</summary>
    [DataMember]
    public IAsyncCommand? InsertCommand { get; set; }

    /// <summary>Apply (code blocks): writes the block to <see cref="FilePath"/> (or a file the user picks) for review.</summary>
    [DataMember]
    public IAsyncCommand? ApplyCommand { get; set; }

    /// <summary>The file the block names (fence info, the line before it, or its first-line comment); empty when none.</summary>
    [DataMember]
    public string FilePath
    {
        get => this.filePath;
        set
        {
            if (this.SetProperty(ref this.filePath, value))
            {
                this.RaiseNotifyPropertyChangedEvent(nameof(this.ApplyLabel));
            }
        }
    }

    /// <summary>"Apply to Program.cs", or "Apply…" when the block names no file.</summary>
    [DataMember]
    public string ApplyLabel => this.filePath.Length > 0 ? $"Apply to {System.IO.Path.GetFileName(this.filePath)}" : "Apply…";

    /// <summary>The block's closing fence arrived (Apply waits for the whole block).</summary>
    [DataMember]
    public bool IsClosed
    {
        get => this.isClosed;
        set => this.SetProperty(ref this.isClosed, value);
    }

    /// <summary>Re-renders <paramref name="markdown"/> into <paramref name="blocks"/>, updating rows in place (cheap while streaming).</summary>
    public static void Render(ObservableList<BlockViewModel> blocks, string markdown, Action<BlockViewModel>? init = null)
    {
        var parsed = MarkdownBlocks.Parse(markdown);
        for (int i = 0; i < parsed.Count; i++)
        {
            if (i < blocks.Count)
            {
                blocks[i].Update(parsed[i]);
            }
            else
            {
                var vm = new BlockViewModel();
                init?.Invoke(vm);
                vm.Update(parsed[i]);
                blocks.Add(vm);
            }
        }

        while (blocks.Count > parsed.Count)
        {
            blocks.RemoveAt(blocks.Count - 1);
        }
    }
}

/// <summary>A button on an approval card.</summary>
[DataContract]
internal sealed class ApprovalOptionViewModel
{
    public ApprovalOptionViewModel(string label, string tooltip, bool isAllow, IAsyncCommand command)
    {
        this.Label = label;
        this.Tooltip = tooltip;
        this.IsAllow = isAllow;
        this.Command = command;
        this.AutomationName = label.Replace("_", string.Empty, StringComparison.Ordinal);
    }

    /// <summary>The label without its access-key marker, for screen readers.</summary>
    [DataMember]
    public string AutomationName { get; }

    [DataMember]
    public string Label { get; }

    [DataMember]
    public string Tooltip { get; }

    [DataMember]
    public bool IsAllow { get; }

    [DataMember]
    public IAsyncCommand Command { get; }
}

/// <summary>
/// One row of the conversation. <see cref="Kind"/> selects its look in the XAML: user, assistant, thought, tool,
/// approval or notice.
/// </summary>
[DataContract]
internal sealed class ChatRowViewModel : NotifyPropertyChangedObject
{
    private string text = string.Empty;
    private string title = string.Empty;
    private string status = string.Empty;
    private string glyph = string.Empty;
    private string detail = string.Empty;
    private bool isPending;
    private bool isError;
    private bool isStreaming;
    private string icon = string.Empty;
    private IAsyncCommand? retryCommand;
    private bool hasLocation;

    public ChatRowViewModel(int id, string kind)
    {
        this.Id = id;
        this.Kind = kind;
    }

    public int Id { get; }

    [DataMember]
    public string Kind { get; }

    /// <summary>User text, thought text, notice text.</summary>
    [DataMember]
    public string Text
    {
        get => this.text;
        set => this.SetProperty(ref this.text, value);
    }

    /// <summary>Assistant answer as rendered blocks.</summary>
    [DataMember]
    public ObservableList<BlockViewModel> Blocks { get; } = new();

    /// <summary>Tool call or approval title.</summary>
    [DataMember]
    public string Title
    {
        get => this.title;
        set => this.SetProperty(ref this.title, value);
    }

    /// <summary>Tool: pending, in_progress, completed, failed. Approval: the answer.</summary>
    [DataMember]
    public string Status
    {
        get => this.status;
        set => this.SetProperty(ref this.status, value);
    }

    [DataMember]
    public string Glyph
    {
        get => this.glyph;
        set => this.SetProperty(ref this.glyph, value);
    }

    /// <summary>Tool output or the approval's details (a diff, a command).</summary>
    [DataMember]
    public string Detail
    {
        get => this.detail;
        set => this.SetProperty(ref this.detail, value);
    }

    [DataMember]
    public bool IsPending
    {
        get => this.isPending;
        set => this.SetProperty(ref this.isPending, value);
    }

    [DataMember]
    public bool IsError
    {
        get => this.isError;
        set => this.SetProperty(ref this.isError, value);
    }

    [DataMember]
    public bool IsStreaming
    {
        get => this.isStreaming;
        set => this.SetProperty(ref this.isStreaming, value);
    }

    [DataMember]
    public ObservableList<ApprovalOptionViewModel> Options { get; } = new();

    /// <summary>A KnownMonikers image name for the row's status (tool calls, approvals, errors).</summary>
    [DataMember]
    public string Icon
    {
        get => this.icon;
        set => this.SetProperty(ref this.icon, value);
    }

    /// <summary>Error rows: re-sends the last prompt.</summary>
    [DataMember]
    public IAsyncCommand? RetryCommand
    {
        get => this.retryCommand;
        set => this.SetProperty(ref this.retryCommand, value);
    }

    /// <summary>Opens the tool call's first file (if any) in the editor.</summary>
    [DataMember]
    public IAsyncCommand? OpenCommand { get; set; }

    /// <summary>The tool call names a file (Open is shown).</summary>
    [DataMember]
    public bool HasLocation
    {
        get => this.hasLocation;
        set => this.SetProperty(ref this.hasLocation, value);
    }
}

[DataContract]
internal sealed class PlanEntryViewModel
{
    public PlanEntryViewModel(string content, string status)
    {
        this.Content = content;
        this.Status = status;
        this.Glyph = status switch
        {
            "completed" => "☑",
            "in_progress" => "◐",
            _ => "☐",
        };
    }

    [DataMember]
    public string Content { get; }

    [DataMember]
    public string Status { get; }

    [DataMember]
    public string Glyph { get; }
}

[DataContract]
internal sealed class ChangedFileViewModel : NotifyPropertyChangedObject
{
    private string summary = string.Empty;

    public ChangedFileViewModel(string path, string folder, IAsyncCommand openDiff, IAsyncCommand open, IAsyncCommand keep, IAsyncCommand undo)
    {
        this.Path = path;
        this.Name = System.IO.Path.GetFileName(path);
        this.Folder = folder;
        this.OpenDiffCommand = openDiff;
        this.OpenCommand = open;
        this.KeepCommand = keep;
        this.UndoCommand = undo;
    }

    /// <summary>The file's folder relative to the working folder (the full path when outside it).</summary>
    [DataMember]
    public string Folder { get; }

    [DataMember]
    public IAsyncCommand KeepCommand { get; }

    [DataMember]
    public IAsyncCommand UndoCommand { get; }

    public string Path { get; }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Summary
    {
        get => this.summary;
        set => this.SetProperty(ref this.summary, value);
    }

    [DataMember]
    public IAsyncCommand OpenDiffCommand { get; }

    [DataMember]
    public IAsyncCommand OpenCommand { get; }
}

/// <summary>Context attached to the next prompt (a selection or a file), shown as a chip above the composer.</summary>
[DataContract]
internal sealed class AttachmentViewModel
{
    public AttachmentViewModel(string label, string path, string? text, IAsyncCommand remove)
    {
        this.Label = label;
        this.Path = path;
        this.Text = text;
        this.RemoveCommand = remove;
    }

    [DataMember]
    public string Label { get; }

    public string Path { get; }

    /// <summary>The selected text (null for a whole file, sent as a link the agent reads).</summary>
    public string? Text { get; }

    [DataMember]
    public IAsyncCommand RemoveCommand { get; }
}

[DataContract]
internal sealed class ChoiceViewModel
{
    public ChoiceViewModel(string id, string name, string? description)
    {
        this.Id = id;
        this.Name = name;
        this.Description = description ?? name;
    }

    [DataMember]
    public string Id { get; }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Description { get; }
}

/// <summary>A welcome-screen suggestion: a ready prompt the user can send with one click.</summary>
[DataContract]
internal sealed class SuggestionViewModel
{
    public SuggestionViewModel(string title, string detail, string icon, IAsyncCommand command)
    {
        this.Title = title;
        this.Detail = detail;
        this.Icon = icon;
        this.Command = command;
    }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string Detail { get; }

    [DataMember]
    public string Icon { get; }

    [DataMember]
    public IAsyncCommand Command { get; }
}

/// <summary>A saved chat in the Chats list.</summary>
[DataContract]
internal sealed class ThreadViewModel
{
    public ThreadViewModel(string sessionId, string title, string when, bool isCurrent, bool canManage, IAsyncCommand open, IAsyncCommand rename, IAsyncCommand delete)
    {
        this.SessionId = sessionId;
        this.Title = title;
        this.When = when;
        this.IsCurrent = isCurrent;
        this.CanManage = canManage;
        this.OpenCommand = open;
        this.RenameCommand = rename;
        this.DeleteCommand = delete;
    }

    /// <summary>Rename and Delete are offered (the agent serves them).</summary>
    [DataMember]
    public bool CanManage { get; }

    [DataMember]
    public IAsyncCommand RenameCommand { get; }

    [DataMember]
    public IAsyncCommand DeleteCommand { get; }

    public string SessionId { get; }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string When { get; }

    [DataMember]
    public bool IsCurrent { get; }

    [DataMember]
    public IAsyncCommand OpenCommand { get; }
}

/// <summary>An entry of the composer's slash-command list.</summary>
[DataContract]
internal sealed class SlashCommandViewModel : NotifyPropertyChangedObject
{
    private bool isSelected;

    public SlashCommandViewModel(LocalPilot.Acp.Protocol.SlashCommand command, IAsyncCommand pick)
    {
        this.Command = command;
        this.Name = $"/{command.Name}";
        this.Description = command.Description;
        this.Hint = command.Hint ?? string.Empty;
        this.AutomationName = this.Hint.Length > 0 ? $"{this.Name} {this.Hint}: {command.Description}" : $"{this.Name}: {command.Description}";
        this.PickCommand = pick;
    }

    public LocalPilot.Acp.Protocol.SlashCommand Command { get; }

    [DataMember]
    public string Name { get; }

    [DataMember]
    public string Description { get; }

    [DataMember]
    public string Hint { get; }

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
