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
    }

    /// <summary>Re-renders <paramref name="markdown"/> into <paramref name="blocks"/>, updating rows in place (cheap while streaming).</summary>
    public static void Render(ObservableList<BlockViewModel> blocks, string markdown)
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
    }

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

    /// <summary>Opens the tool call's first file (if any) in the editor.</summary>
    [DataMember]
    public IAsyncCommand? OpenCommand { get; set; }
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

    public ChangedFileViewModel(string path, IAsyncCommand openDiff, IAsyncCommand open)
    {
        this.Path = path;
        this.Name = System.IO.Path.GetFileName(path);
        this.OpenDiffCommand = openDiff;
        this.OpenCommand = open;
    }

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
