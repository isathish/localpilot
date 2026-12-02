using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Text;
using LocalPilot.Ssms.Ui;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;

namespace LocalPilot.Ssms.Chat;

/// <summary>INotifyPropertyChanged with a setter helper.</summary>
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        this.Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) => this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A command that runs an action (the view model decides when it can run).</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> run;
    private readonly Func<object?, bool>? canRun;

    public RelayCommand(Action<object?> run, Func<object?, bool>? canRun = null)
    {
        this.run = run;
        this.canRun = canRun;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => this.canRun?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => this.run(parameter);

    public void Refresh() => this.CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>A row of the conversation.</summary>
public abstract class RowViewModel : Observable
{
    protected RowViewModel(int id) => this.Id = id;

    public int Id { get; }
}

public sealed class UserRowViewModel : RowViewModel
{
    private string text;

    public UserRowViewModel(int id, string text)
        : base(id) => this.text = text;

    public string Text { get => this.text; set => this.Set(ref this.text, value); }
}

/// <summary>A notice: information, or an error (with Retry when the failed prompt can be sent again).</summary>
public sealed class NoticeRowViewModel : RowViewModel
{
    private ICommand? retryCommand;

    public NoticeRowViewModel(int id, string text, bool isError)
        : base(id)
    {
        this.Text = text;
        this.IsError = isError;
    }

    public string Text { get; }

    public bool IsError { get; }

    public ImageMoniker Icon => this.IsError ? KnownMonikers.StatusError : KnownMonikers.StatusInformation;

    public ICommand? RetryCommand
    {
        get => this.retryCommand;
        set
        {
            if (this.Set(ref this.retryCommand, value))
            {
                this.Raise(nameof(this.HasRetry));
            }
        }
    }

    public bool HasRetry => this.retryCommand is not null;
}

public sealed class ThoughtRowViewModel : RowViewModel
{
    private string text = string.Empty;

    public ThoughtRowViewModel(int id)
        : base(id)
    {
    }

    public string Text { get => this.text; set => this.Set(ref this.text, value); }
}

/// <summary>A tool call: its state icon and word, its title, its output, and Open for the file it worked on.</summary>
public sealed class ToolRowViewModel : RowViewModel
{
    private string title = "Tool";
    private string status = "pending";
    private string detail = string.Empty;
    private bool hasLocation;

    public ToolRowViewModel(int id, ICommand open)
        : base(id) => this.OpenCommand = open;

    public string Title { get => this.title; set => this.Set(ref this.title, value); }

    public string Status
    {
        get => this.status;
        set
        {
            if (this.Set(ref this.status, value))
            {
                this.Raise(nameof(this.State));
                this.Raise(nameof(this.Icon));
                this.Raise(nameof(this.IsError));
                this.Raise(nameof(this.AutomationName));
            }
        }
    }

    /// <summary>Waiting, Running, Done or Failed.</summary>
    public string State => ChatText.ToolState(this.status);

    public ImageMoniker Icon => this.status switch
    {
        "completed" => KnownMonikers.StatusOK,
        "failed" => KnownMonikers.StatusError,
        "in_progress" => KnownMonikers.StatusRunning,
        _ => KnownMonikers.StatusNotStarted,
    };

    public bool IsError => this.status == "failed";

    public string AutomationName => $"{this.title}: {this.State}";

    /// <summary>The tool's output (collapsed under the row).</summary>
    public string Detail
    {
        get => this.detail;
        set
        {
            if (this.Set(ref this.detail, value))
            {
                this.Raise(nameof(this.HasDetail));
            }
        }
    }

    public bool HasDetail => this.detail.Length > 0;

    public bool HasLocation { get => this.hasLocation; set => this.Set(ref this.hasLocation, value); }

    public ICommand OpenCommand { get; }
}

/// <summary>One button of an approval card: the label carries an access key ("_Allow once").</summary>
public sealed record ApprovalButton(string Label, string Tooltip, bool IsAllow, ICommand Command)
{
    public string AutomationName => this.Label.Replace("_", string.Empty);
}

public sealed class PermissionRowViewModel : RowViewModel
{
    private bool isPending = true;
    private string statusText = ApprovalChoices.StatusText(PermissionState.Pending, null);

    public PermissionRowViewModel(int id, string title, string? detail, IReadOnlyList<ApprovalButton> buttons)
        : base(id)
    {
        this.Title = title;
        this.Detail = detail ?? string.Empty;
        this.Buttons = buttons;
    }

    public string Title { get; }

    public string Detail { get; }

    public bool HasDetail => this.Detail.Length > 0;

    public IReadOnlyList<ApprovalButton> Buttons { get; }

    public bool IsPending { get => this.isPending; set => this.Set(ref this.isPending, value); }

    public string StatusText { get => this.statusText; set => this.Set(ref this.statusText, value); }
}

/// <summary>
/// A markdown block of an answer: text, a rule, or code with Copy, Insert (at the query window's cursor) and Apply (to
/// the file the block names, or the active query window, after a diff).
/// </summary>
public sealed class BlockViewModel
{
    public BlockViewModel(MarkdownBlock block, ICommand copy, ICommand insert, ICommand apply)
    {
        this.Text = block.Text;
        this.IsCode = block.Kind is MarkdownBlockKind.Code or MarkdownBlockKind.Table;
        this.IsRule = block.Kind == MarkdownBlockKind.Rule;
        this.IsHeading = block.Kind == MarkdownBlockKind.Heading;
        this.Language = block.Language ?? string.Empty;
        this.FilePath = block.FilePath ?? string.Empty;
        this.IsClosed = block.IsClosed;
        this.CanApply = block.Kind == MarkdownBlockKind.Code;
        this.Prefix = block.Kind switch
        {
            MarkdownBlockKind.ListItem => new string(' ', block.Level * 2) + (block.Marker ?? "•") + " ",
            MarkdownBlockKind.Quote => "> ",
            _ => string.Empty,
        };
        this.CopyCommand = copy;
        this.InsertCommand = insert;
        this.ApplyCommand = apply;
    }

    public string Text { get; }

    public string Prefix { get; }

    public bool IsCode { get; }

    public bool IsRule { get; }

    public bool IsText => !this.IsCode && !this.IsRule;

    public bool IsHeading { get; }

    public string Language { get; }

    /// <summary>The file the block names (fence, the line before, or a first-line comment); empty when none.</summary>
    public string FilePath { get; }

    /// <summary>The closing fence arrived: Apply waits for the whole block.</summary>
    public bool IsClosed { get; }

    /// <summary>A code block (a table can be copied, not applied).</summary>
    public bool CanApply { get; }

    /// <summary>"Apply to report.sql", or "Apply…" when the block names no file.</summary>
    public string ApplyLabel => this.FilePath.Length > 0 ? $"Apply to {Path.GetFileName(this.FilePath)}" : "Apply…";

    public ICommand CopyCommand { get; }

    public ICommand InsertCommand { get; }

    public ICommand ApplyCommand { get; }

    public bool SameAs(BlockViewModel other) =>
        other.Text == this.Text && other.IsCode == this.IsCode && other.IsRule == this.IsRule && other.Prefix == this.Prefix
        && other.IsHeading == this.IsHeading && other.FilePath == this.FilePath && other.IsClosed == this.IsClosed && other.Language == this.Language;
}

public sealed class AssistantRowViewModel : RowViewModel
{
    private readonly ICommand copy;
    private readonly ICommand insert;
    private readonly ICommand apply;
    private string text = string.Empty;
    private bool isStreaming = true;
    private bool isError;
    private ICommand? retryCommand;

    public AssistantRowViewModel(int id, ICommand copy, ICommand insert, ICommand apply)
        : base(id)
    {
        this.copy = copy;
        this.insert = insert;
        this.apply = apply;
    }

    public ObservableCollection<BlockViewModel> Blocks { get; } = new();

    public bool IsStreaming { get => this.isStreaming; set => this.Set(ref this.isStreaming, value); }

    /// <summary>The answer is the agent's error report.</summary>
    public bool IsError { get => this.isError; set => this.Set(ref this.isError, value); }

    public ICommand? RetryCommand
    {
        get => this.retryCommand;
        set
        {
            if (this.Set(ref this.retryCommand, value))
            {
                this.Raise(nameof(this.HasRetry));
            }
        }
    }

    public bool HasRetry => this.retryCommand is not null;

    public string Text => this.text;

    /// <summary>Re-parses the answer; only the blocks that changed are replaced, so a streaming answer does not flicker.</summary>
    public void Update(string markdown)
    {
        if (markdown == this.text)
        {
            return;
        }

        this.text = markdown;
        var blocks = MarkdownBlocks.Parse(markdown);
        for (int i = 0; i < blocks.Count; i++)
        {
            var vm = new BlockViewModel(blocks[i], this.copy, this.insert, this.apply);
            if (i < this.Blocks.Count)
            {
                if (!this.Blocks[i].SameAs(vm))
                {
                    this.Blocks[i] = vm;
                }
            }
            else
            {
                this.Blocks.Add(vm);
            }
        }

        while (this.Blocks.Count > blocks.Count)
        {
            this.Blocks.RemoveAt(this.Blocks.Count - 1);
        }

        this.Raise(nameof(this.Text));
    }
}

/// <summary>A context chip of the composer (a file or a query), with its remove button.</summary>
public sealed class AttachmentViewModel
{
    public AttachmentViewModel(ChatAttachment attachment, ICommand remove)
    {
        this.Attachment = attachment;
        this.RemoveCommand = remove;
    }

    public ChatAttachment Attachment { get; }

    public string Label => this.Attachment.Label;

    public string Tooltip => this.Attachment.Text is null ? this.Attachment.Path : $"{this.Attachment.Label} (its text goes with the message)";

    public ICommand RemoveCommand { get; }
}

/// <summary>A saved chat in the Chats list.</summary>
public sealed class ThreadViewModel
{
    public ThreadViewModel(string title, string when, bool isCurrent, bool canManage, ICommand open, ICommand rename, ICommand delete)
    {
        this.Title = title;
        this.When = when;
        this.IsCurrent = isCurrent;
        this.CanManage = canManage;
        this.OpenCommand = open;
        this.RenameCommand = rename;
        this.DeleteCommand = delete;
    }

    public string Title { get; }

    public string When { get; }

    public bool IsCurrent { get; }

    public bool CanManage { get; }

    public string AutomationName => $"{this.Title}, {this.When}{(this.IsCurrent ? ", open" : string.Empty)}";

    public ICommand OpenCommand { get; }

    public ICommand RenameCommand { get; }

    public ICommand DeleteCommand { get; }
}

/// <summary>A file in Changes to review: Diff, Keep and Undo.</summary>
public sealed class ChangedFileViewModel : Observable
{
    private string summary = string.Empty;

    public ChangedFileViewModel(string path, string folder, ICommand diff, ICommand open, ICommand keep, ICommand undo)
    {
        this.Path = path;
        this.Name = System.IO.Path.GetFileName(path);
        this.Folder = folder;
        this.DiffCommand = diff;
        this.OpenCommand = open;
        this.KeepCommand = keep;
        this.UndoCommand = undo;
    }

    public string Path { get; }

    public string Name { get; }

    public string Folder { get; }

    public string Summary { get => this.summary; set => this.Set(ref this.summary, value); }

    public ICommand DiffCommand { get; }

    public ICommand OpenCommand { get; }

    public ICommand KeepCommand { get; }

    public ICommand UndoCommand { get; }
}

/// <summary>An entry of the slash-command list.</summary>
public sealed class SlashItemViewModel : Observable
{
    private bool isSelected;

    public SlashItemViewModel(LocalPilot.Acp.Protocol.SlashCommand command, ICommand pick)
    {
        this.Command = command;
        this.PickCommand = pick;
    }

    public LocalPilot.Acp.Protocol.SlashCommand Command { get; }

    public string Name => $"/{this.Command.Name}";

    public string Hint => this.Command.Hint ?? string.Empty;

    public string Description => this.Command.Description;

    public string AutomationName => $"{this.Name} {this.Description}";

    public bool IsSelected { get => this.isSelected; set => this.Set(ref this.isSelected, value); }

    public ICommand PickCommand { get; }
}

/// <summary>A ready prompt of the welcome screen.</summary>
public sealed class SuggestionViewModel
{
    public SuggestionViewModel(Suggestion suggestion, ICommand command)
    {
        this.Title = suggestion.Title;
        this.Detail = suggestion.Detail;
        this.Icon = Monikers.Get(suggestion.Icon);
        this.Command = command;
    }

    public string Title { get; }

    public string Detail { get; }

    public ImageMoniker Icon { get; }

    public ICommand Command { get; }
}

public sealed record PlanEntryViewModel(string Glyph, string Content);
