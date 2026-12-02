using System.Runtime.Serialization;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;

namespace LocalPilot.VisualStudio.Editor;

/// <summary>
/// The review bar: in a file LocalPilot changed (still in Changes to review), the editor's bottom bar says how many lines
/// changed, next to the line and column, with Diff, Keep and Undo (VS Code's Keep/Undo in the editor title). It is hidden
/// in every other file, and when "Show the review bar in edited files" is off.
/// </summary>
[VisualStudioContribution]
internal sealed class ReviewBarProvider : ExtensionPart, ITextViewMarginProvider, ITextViewOpenClosedListener, ITextViewChangedListener
{
    private readonly LocalPilotService service;
    private readonly object gate = new();
    private readonly Dictionary<Uri, List<ReviewBar>> bars = new();

    public ReviewBarProvider(LocalPilotService service)
    {
        this.service = service;
        service.Changes.FileChanged += change => this.Refresh(change.Path);
        service.Changes.FileForgotten += this.Refresh;
        service.Changes.Cleared += () => this.Refresh(null);
    }

    public TextViewExtensionConfiguration TextViewExtensionConfiguration => new()
    {
        AppliesTo = [DocumentFilter.FromDocumentType(DocumentType.KnownValues.Text)],
    };

    public TextViewMarginProviderConfiguration TextViewMarginProviderConfiguration => new(marginContainer: ContainerMarginPlacement.KnownValues.BottomRightCorner)
    {
        Before = [MarginPlacement.KnownValues.RowMargin],
    };

    public async Task<IRemoteUserControl> CreateVisualElementAsync(ITextViewSnapshot textView, CancellationToken cancellationToken)
    {
        var bar = new ReviewBar(this.service, LocalPilotService.PathOf(textView));
        lock (this.gate)
        {
            if (!this.bars.TryGetValue(textView.Uri, out var list))
            {
                this.bars[textView.Uri] = list = new();
            }

            list.Add(bar);
        }

        await bar.UpdateAsync(textView.Document.Text.CopyToString());
        return new ReviewBarControl(bar, this.service.UiContext);
    }

    public Task TextViewChangedAsync(TextViewChangedArgs args, CancellationToken cancellationToken)
    {
        if (args.Edits.Count == 0)
        {
            return Task.CompletedTask;
        }

        string text = args.AfterTextView.Document.Text.CopyToString();
        return Task.WhenAll(this.BarsOf(args.AfterTextView.Uri).Select(b => b.UpdateAsync(text)));
    }

    public Task TextViewOpenedAsync(ITextViewSnapshot textView, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task TextViewClosedAsync(ITextViewSnapshot textView, CancellationToken cancellationToken)
    {
        lock (this.gate)
        {
            // Views of one document share a URI: one bar goes with each view.
            if (this.bars.TryGetValue(textView.Uri, out var list))
            {
                list.RemoveAt(list.Count - 1);
                if (list.Count == 0)
                {
                    this.bars.Remove(textView.Uri);
                }
            }
        }

        return Task.CompletedTask;
    }

    private void Refresh(string? path)
    {
        List<ReviewBar> targets;
        lock (this.gate)
        {
            targets = this.bars
                .Where(kv => path is null || (kv.Key.IsFile && string.Equals(Path.GetFullPath(kv.Key.LocalPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)))
                .SelectMany(kv => kv.Value)
                .ToList();
        }

        foreach (var bar in targets)
        {
            _ = bar.RefreshAsync();
        }
    }

    private List<ReviewBar> BarsOf(Uri uri)
    {
        lock (this.gate)
        {
            return this.bars.TryGetValue(uri, out var list) ? list.ToList() : new();
        }
    }
}

/// <summary>One editor's review bar (ReviewBarControl.xaml).</summary>
[DataContract]
internal sealed class ReviewBar : NotifyPropertyChangedObject
{
    private readonly LocalPilotService service;
    private readonly string? path;
    private readonly SemaphoreSlim updates = new(1, 1);
    private string? lastText;
    private bool isVisible;
    private string summary = string.Empty;

    public ReviewBar(LocalPilotService service, string? path)
    {
        this.service = service;
        this.path = path;
        this.DiffCommand = new AsyncCommand((_, _) => path is null ? Task.CompletedTask : service.OpenDiffAsync(path));
        this.KeepCommand = new AsyncCommand((_, _) => path is null ? Task.CompletedTask : service.KeepAsync(path));
        this.UndoCommand = new AsyncCommand((_, ct) => path is null ? Task.CompletedTask : service.UndoAsync(path, ct));
    }

    [DataMember]
    public bool IsVisible
    {
        get => this.isVisible;
        private set => this.SetProperty(ref this.isVisible, value);
    }

    [DataMember]
    public string Summary
    {
        get => this.summary;
        private set => this.SetProperty(ref this.summary, value);
    }

    [DataMember]
    public AsyncCommand DiffCommand { get; }

    [DataMember]
    public AsyncCommand KeepCommand { get; }

    [DataMember]
    public AsyncCommand UndoCommand { get; }

    public Task RefreshAsync() => this.lastText is { } text ? this.UpdateAsync(text) : Task.CompletedTask;

    public async Task UpdateAsync(string text)
    {
        await this.updates.WaitAsync();
        try
        {
            this.lastText = text;
            var change = this.path is null ? null : this.service.Changes.Find(this.path);
            if (change is null || !await this.service.ShowReviewBarAsync(CancellationToken.None))
            {
                this.IsVisible = false;
                return;
            }

            int lines = this.service.ChangedLinesOf(this.path, text).Lines.Count;
            this.Summary = change.IsNew ? "LocalPilot created this file" : lines == 1 ? "LocalPilot changed 1 line" : $"LocalPilot changed {lines} lines";
            this.IsVisible = true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            this.service.Trace($"Review bar update failed: {e.Message}");
        }
        finally
        {
            this.updates.Release();
        }
    }
}

/// <summary>The review bar's Remote UI control.</summary>
internal sealed class ReviewBarControl(object? dataContext, SynchronizationContext synchronizationContext) : RemoteUserControl(dataContext, synchronizationContext)
{
}
