using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;

#pragma warning disable VSEXTPREVIEW_TAGGERS // Taggers are experimental in the 17.14 SDK (stable in 18.x); they work in both.

namespace LocalPilot.VisualStudio.Editor;

/// <summary>
/// Marks the lines LocalPilot added or changed in a file that is still in Changes to review (VS Code's added/modified
/// line decorations), until the user keeps or undoes the change. VisualStudio.Extensibility has no adornment API for
/// out-of-process extensions; a text marker tagger is how it colors text. The color is Visual Studio's "Highlighted
/// Written Reference" (Tools > Options > Fonts and Colors). "Highlight the lines LocalPilot changed" turns it off.
/// </summary>
[VisualStudioContribution]
internal sealed class ChangeHighlightTaggerProvider : ExtensionPart, ITextViewTaggerProvider<TextMarkerTag>, ITextViewChangedListener
{
    private readonly LocalPilotService service;
    private readonly object gate = new();
    private readonly Dictionary<Uri, List<ChangeHighlightTagger>> taggers = new();

    public ChangeHighlightTaggerProvider(LocalPilotService service)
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

    public Task<TextViewTagger<TextMarkerTag>> CreateTaggerAsync(ITextViewSnapshot textView, CancellationToken cancellationToken)
    {
        var uri = textView.Document.Uri;
        var tagger = new ChangeHighlightTagger(this.service, () => this.Remove(uri));
        lock (this.gate)
        {
            if (!this.taggers.TryGetValue(uri, out var list))
            {
                this.taggers[uri] = list = new();
            }

            list.Add(tagger);
        }

        return Task.FromResult<TextViewTagger<TextMarkerTag>>(tagger);
    }

    public Task TextViewChangedAsync(TextViewChangedArgs args, CancellationToken cancellationToken)
    {
        var doc = args.AfterTextView.Document;
        return Task.WhenAll(this.TaggersOf(doc.Uri).Select(t => t.UpdateAsync(doc)));
    }

    /// <summary>The review list changed: retag the file (or every file when the list was cleared).</summary>
    private void Refresh(string? path)
    {
        List<ChangeHighlightTagger> targets;
        lock (this.gate)
        {
            targets = this.taggers
                .Where(kv => path is null || (kv.Key.IsFile && string.Equals(Path.GetFullPath(kv.Key.LocalPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)))
                .SelectMany(kv => kv.Value)
                .ToList();
        }

        foreach (var t in targets)
        {
            _ = t.RefreshAsync();
        }
    }

    private List<ChangeHighlightTagger> TaggersOf(Uri uri)
    {
        lock (this.gate)
        {
            return this.taggers.TryGetValue(uri, out var list) ? list.ToList() : new();
        }
    }

    private void Remove(Uri uri)
    {
        lock (this.gate)
        {
            if (this.taggers.TryGetValue(uri, out var list))
            {
                list.RemoveAll(t => t.IsDisposed);
                if (list.Count == 0)
                {
                    this.taggers.Remove(uri);
                }
            }
        }
    }
}

/// <summary>One view's highlights: the changed lines of the whole document, recomputed on every edit and review change.</summary>
internal sealed class ChangeHighlightTagger(LocalPilotService service, Action removed) : TextViewTagger<TextMarkerTag>
{
    /// <summary>Visual Studio's (Roslyn's) marker for highlighted written references: a soft background in every theme.</summary>
    private static readonly TextMarkerType Marker = "MarkerFormatDefinition/HighlightedWrittenReference";

    private readonly SemaphoreSlim updates = new(1, 1);
    private ITextDocumentSnapshot? last;

    public bool IsDisposed { get; private set; }

    public override void Dispose()
    {
        this.IsDisposed = true;
        removed();
        base.Dispose();
    }

    /// <summary>Tags again for the last document seen (the review list changed, not the text).</summary>
    public Task RefreshAsync() => this.last is { } doc ? this.UpdateAsync(doc) : Task.CompletedTask;

    public async Task UpdateAsync(ITextDocumentSnapshot doc)
    {
        if (this.IsDisposed)
        {
            return;
        }

        // One update at a time, so an older document's tags never land after a newer one's.
        await this.updates.WaitAsync();
        try
        {
            this.last = doc;
            var tags = new List<TaggedTrackingTextRange<TextMarkerTag>>();
            string? path = doc.Uri is { IsFile: true } u ? u.LocalPath : null;
            if (path is not null && service.Changes.Find(path) is not null && await service.HighlightChangesAsync(CancellationToken.None))
            {
                var (_, lines) = service.ChangedLinesOf(path, doc.Text.CopyToString());
                foreach (int n in lines)
                {
                    if (n >= doc.Lines.Count)
                    {
                        break;
                    }

                    var line = doc.Lines[n].Text;
                    if (line.Length > 0)
                    {
                        tags.Add(new(new(doc, line.Start, line.Length, TextRangeTrackingMode.ExtendForwardAndBackward), new TextMarkerTag(Marker)));
                    }
                }
            }

            // The whole document is recomputed: tags outside the new set are removed.
            await this.UpdateTagsAsync([new TextRange(doc, 0, doc.Length)], tags, CancellationToken.None);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            service.Trace($"Change highlights failed: {e.Message}");
        }
        finally
        {
            this.updates.Release();
        }
    }

    protected override Task RequestTagsAsync(NormalizedTextRangeCollection requestedRanges, bool recalculateAll, CancellationToken cancellationToken) =>
        requestedRanges.TextDocumentSnapshot is { } doc ? this.UpdateAsync(doc) : Task.CompletedTask;
}
