using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using LocalPilot.Acp.Chat;
using LocalPilot.Acp.Text;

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
    public UserRowViewModel(int id, string text)
        : base(id) => this.Text = text;

    public string Text { get; }
}

public sealed class NoticeRowViewModel : RowViewModel
{
    public NoticeRowViewModel(int id, string text, bool isError)
        : base(id)
    {
        this.Text = text;
        this.IsError = isError;
    }

    public string Text { get; }

    public bool IsError { get; }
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

public sealed class ToolRowViewModel : RowViewModel
{
    private string title = "Tool";
    private string status = "pending";

    public ToolRowViewModel(int id)
        : base(id)
    {
    }

    public string Title { get => this.title; set => this.Set(ref this.title, value); }

    public string Status { get => this.status; set => this.Set(ref this.status, value); }
}

/// <summary>One button of an approval card.</summary>
public sealed record ApprovalButton(string Label, string Tooltip, bool IsAllow, ICommand Command);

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

/// <summary>A markdown block of an answer: text, or code with Copy and Insert into the query window.</summary>
public sealed class BlockViewModel
{
    public BlockViewModel(MarkdownBlock block, ICommand copy, ICommand insert)
    {
        this.Text = block.Text;
        this.IsCode = block.Kind is MarkdownBlockKind.Code or MarkdownBlockKind.Table;
        this.IsHeading = block.Kind == MarkdownBlockKind.Heading;
        this.Language = block.Language ?? string.Empty;
        this.Prefix = block.Kind switch
        {
            MarkdownBlockKind.ListItem => new string(' ', block.Level * 2) + (block.Marker ?? "•") + " ",
            MarkdownBlockKind.Quote => "> ",
            _ => string.Empty,
        };
        this.CopyCommand = copy;
        this.InsertCommand = insert;
    }

    public string Text { get; }

    public string Prefix { get; }

    public bool IsCode { get; }

    public bool IsText => !this.IsCode;

    public bool IsHeading { get; }

    public string Language { get; }

    public ICommand CopyCommand { get; }

    public ICommand InsertCommand { get; }
}

public sealed class AssistantRowViewModel : RowViewModel
{
    private readonly ICommand copy;
    private readonly ICommand insert;
    private string text = string.Empty;
    private bool isStreaming = true;

    public AssistantRowViewModel(int id, ICommand copy, ICommand insert)
        : base(id)
    {
        this.copy = copy;
        this.insert = insert;
    }

    public ObservableCollection<BlockViewModel> Blocks { get; } = new();

    public bool IsStreaming { get => this.isStreaming; set => this.Set(ref this.isStreaming, value); }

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
            var vm = new BlockViewModel(blocks[i], this.copy, this.insert);
            if (i < this.Blocks.Count)
            {
                var old = this.Blocks[i];
                if (old.Text != vm.Text || old.IsCode != vm.IsCode || old.Prefix != vm.Prefix || old.IsHeading != vm.IsHeading)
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
