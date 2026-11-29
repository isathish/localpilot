using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;

namespace LocalPilot.VisualStudio.Editor;

/// <summary>
/// Follows the editor the user last worked in (opened, typed or moved the caret), so the chat can offer the current
/// file as context and "Insert at cursor" knows where the cursor is. A tool window command has no client context to
/// ask for the active view, so the editor's own change notifications are the source.
/// </summary>
[VisualStudioContribution]
internal sealed class ActiveEditorTracker(LocalPilotService service) : ExtensionPart, ITextViewOpenClosedListener, ITextViewChangedListener
{
    public TextViewExtensionConfiguration TextViewExtensionConfiguration => new()
    {
        AppliesTo = [DocumentFilter.FromDocumentType(DocumentType.KnownValues.Text)],
    };

    public Task TextViewOpenedAsync(ITextViewSnapshot textView, CancellationToken cancellationToken)
    {
        service.Editors.Activated(textView);
        return Task.CompletedTask;
    }

    public Task TextViewChangedAsync(TextViewChangedArgs args, CancellationToken cancellationToken)
    {
        service.Editors.Activated(args.AfterTextView);
        return Task.CompletedTask;
    }

    public Task TextViewClosedAsync(ITextViewSnapshot textView, CancellationToken cancellationToken)
    {
        service.Editors.Closed(textView);
        return Task.CompletedTask;
    }
}

/// <summary>The last active text view, shared by the tracker and the chat.</summary>
internal sealed class EditorState
{
    private readonly object gate = new();
    private ITextViewSnapshot? last;

    /// <summary>The current file changed (path or null).</summary>
    public event Action<string?>? CurrentFileChanged;

    public ITextViewSnapshot? Last
    {
        get
        {
            lock (this.gate)
            {
                return this.last;
            }
        }
    }

    public string? CurrentFile => PathOf(this.Last);

    public void Activated(ITextViewSnapshot view)
    {
        string? before;
        lock (this.gate)
        {
            before = PathOf(this.last);
            this.last = view;
        }

        string? now = PathOf(view);
        if (!string.Equals(before, now, StringComparison.OrdinalIgnoreCase))
        {
            this.CurrentFileChanged?.Invoke(now);
        }
    }

    public void Closed(ITextViewSnapshot view)
    {
        bool cleared = false;
        lock (this.gate)
        {
            if (this.last is not null && this.last.Uri == view.Uri)
            {
                this.last = null;
                cleared = true;
            }
        }

        if (cleared)
        {
            this.CurrentFileChanged?.Invoke(null);
        }
    }

    private static string? PathOf(ITextViewSnapshot? view)
    {
        if (view is null)
        {
            return null;
        }

        string? path = view.FilePath ?? (view.Document.Uri is { IsFile: true } u ? u.LocalPath : null);
        return path is not null && File.Exists(path) ? path : null;
    }
}
