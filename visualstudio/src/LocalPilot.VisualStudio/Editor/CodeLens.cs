using System.Runtime.Serialization;
using LocalPilot.Acp.Editor;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.Extensibility.UI;
using Microsoft.VisualStudio.RpcContracts.RemoteUI;

#pragma warning disable VSEXTPREVIEW_CODELENS // CodeLens is experimental in the 17.14 SDK (stable in 18.x); it works in both.

namespace LocalPilot.VisualStudio.Editor;

/// <summary>
/// A "LocalPilot" CodeLens above each method, constructor and function, in the languages whose CodeLens lists code
/// elements (C#, Visual Basic). Clicking it opens a popup with VS Code's light-bulb actions on that code: Explain, Fix,
/// Edit…, Generate Tests, Generate Docs and Add to Chat. VisualStudio.Extensibility has no light-bulb (code action) API
/// for out-of-process extensions; CodeLens is the per-code-element entry point it does have. "Show the LocalPilot
/// CodeLens" in Tools > Options turns it off.
/// </summary>
[VisualStudioContribution]
internal sealed class LocalPilotCodeLensProvider(LocalPilotService service) : ExtensionPart, ICodeLensProvider
{
    public TextViewExtensionConfiguration TextViewExtensionConfiguration => new()
    {
        AppliesTo = [DocumentFilter.FromDocumentType(DocumentType.KnownValues.Code)],
    };

    public CodeLensProviderConfiguration CodeLensProviderConfiguration => new("%LocalPilot.CodeLens%")
    {
        Priority = 900,
    };

    public async Task<CodeLens?> TryCreateCodeLensAsync(CodeElement codeElement, CodeElementContext codeElementContext, CancellationToken token)
    {
        var kind = codeElement.Kind;
        bool callable = kind.IsOfKind(CodeElementKind.KnownValues.Method) || kind.IsOfKind(CodeElementKind.KnownValues.Constructor) || kind.IsOfKind(CodeElementKind.KnownValues.Function);
        // The actions work on files on disk (the chat attaches them and Edit writes them).
        bool onDisk = codeElementContext.Range.Document.Uri is { IsFile: true };
        if (!callable || !onDisk || !await service.ShowCodeLensAsync(token))
        {
            return null;
        }

        return new LocalPilotCodeLens(service, codeElement.Description);
    }
}

/// <summary>The lens: a label, and the actions popup for the code element it sits on.</summary>
internal sealed class LocalPilotCodeLens(LocalPilotService service, string? description) : VisualCodeLens
{
    public override Task<CodeLensLabel> GetLabelAsync(CodeElementContext codeElementContext, CancellationToken token) =>
        Task.FromResult(new CodeLensLabel
        {
            Text = "LocalPilot",
            Tooltip = "Explain, fix, edit, test or document this with LocalPilot",
        });

    public override Task<IRemoteUserControl> GetVisualizationAsync(CodeElementContext codeElementContext, IClientContext clientContext, CancellationToken token)
    {
        var range = codeElementContext.Range;
        var doc = range.Document;
        string? path = doc.Uri is { IsFile: true } u ? u.LocalPath : null;
        var target = new CodeLensTarget(
            doc,
            path,
            range.Start,
            range.End,
            range.CopyToString(),
            doc.GetLineNumberFromPosition(range.Start) + 1,
            doc.GetLineNumberFromPosition(range.End) + 1);
        return Task.FromResult<IRemoteUserControl>(new CodeLensActionsControl(new CodeLensActions(service, target, description), service.UiContext));
    }

    public override void Dispose()
    {
    }
}

/// <summary>The code element a popup acts on, as it was when the popup opened.</summary>
internal sealed record CodeLensTarget(ITextDocumentSnapshot Document, string? Path, int Start, int End, string Code, int FirstLine, int LastLine);

/// <summary>The popup's data context (CodeLensActionsControl.xaml).</summary>
[DataContract]
internal sealed class CodeLensActions : NotifyPropertyChangedObject
{
    public CodeLensActions(LocalPilotService service, CodeLensTarget target, string? description)
    {
        string name = target.Path is null ? "this code" : System.IO.Path.GetFileName(target.Path);
        this.Title = string.IsNullOrWhiteSpace(description) ? $"{name}, lines {target.FirstLine}-{target.LastLine}" : description!;
        AsyncCommand Action(EditorAction action) => new((_, ct) => target.Path is null ? Task.CompletedTask : service.RunEditorActionAsync(action, target.Path, target.Code, target.FirstLine, target.LastLine, ct));
        this.ExplainCommand = Action(EditorAction.Explain);
        this.FixCommand = Action(EditorAction.Fix);
        this.TestsCommand = Action(EditorAction.Tests);
        this.DocsCommand = Action(EditorAction.Docs);
        this.EditCommand = new AsyncCommand((_, ct) => service.EditCodeAsync(target.Document, target.Path, target.Start, target.End, ct));
        this.AddToChatCommand = new AsyncCommand((_, ct) => target.Path is null
            ? Task.CompletedTask
            : service.AttachAsync($"{name}:{target.FirstLine}-{target.LastLine}", target.Path, $"// {name}, lines {target.FirstLine}-{target.LastLine}\n{target.Code}", ct, activate: true));
    }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public AsyncCommand ExplainCommand { get; }

    [DataMember]
    public AsyncCommand FixCommand { get; }

    [DataMember]
    public AsyncCommand EditCommand { get; }

    [DataMember]
    public AsyncCommand TestsCommand { get; }

    [DataMember]
    public AsyncCommand DocsCommand { get; }

    [DataMember]
    public AsyncCommand AddToChatCommand { get; }
}

/// <summary>The CodeLens popup's Remote UI control (CodeLensActionsControl.xaml).</summary>
internal sealed class CodeLensActionsControl(object? dataContext, SynchronizationContext synchronizationContext) : RemoteUserControl(dataContext, synchronizationContext)
{
}
