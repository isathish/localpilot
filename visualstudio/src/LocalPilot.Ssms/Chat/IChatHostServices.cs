using LocalPilot.Acp.Chat;
using LocalPilot.Acp.FileSystem;

namespace LocalPilot.Ssms.Chat;

/// <summary>The active query window (or other text editor): its name, its file when it has one, and its text.</summary>
public sealed record ActiveDocumentInfo(string Name, string? Path, string Text);

/// <summary>
/// What the chat needs from SSMS: settings, the folder to work in, the query window, dialogs, the diff viewer, files and
/// the Settings page. Members marked "UI thread" must be called on SSMS's UI thread.
/// </summary>
public interface IChatHostServices
{
    SsmsOptions Options { get; }

    /// <summary>The open solution's or folder's directory, if any (SSMS usually has none).</summary>
    Task<string?> GetSolutionDirectoryAsync();

    /// <summary>Inserts text at the caret of the active query window (replacing its selection); false if there is none.</summary>
    Task<bool> InsertIntoQueryWindowAsync(string text);

    /// <summary>Copies to the clipboard; false when another program holds it.</summary>
    bool CopyToClipboard(string text);

    void Log(string line);

    /// <summary>The current query window as a context chip (its text with the connection it shows), or null. UI thread.</summary>
    ChatAttachment? CurrentQuery();

    /// <summary>The active query window's name, file and full text, or null. UI thread.</summary>
    ActiveDocumentInfo? ActiveDocument();

    /// <summary>Replaces the active query window's text as one Undo step; false when it is gone or read-only. UI thread.</summary>
    bool ReplaceActiveDocument(string text);

    /// <summary>OK / Cancel. UI thread.</summary>
    bool Confirm(string question);

    /// <summary>A line of text, or null when cancelled. UI thread.</summary>
    string? Prompt(string question, string initial);

    /// <summary>The index of the picked choice, or -1 when cancelled. UI thread.</summary>
    int Choose(string question, IReadOnlyList<string> choices);

    /// <summary>Files to add to the message (empty when cancelled). UI thread.</summary>
    IReadOnlyList<string> PickFiles(string? folder, bool multiple);

    /// <summary>Opens the shell's diff viewer for a changed file; false when SSMS has no diff service. UI thread.</summary>
    bool ShowDiff(ChangedFile change);

    /// <summary>Shows what Apply would write; false when SSMS has no diff service. UI thread.</summary>
    bool ShowProposedDiff(string name, string current, string proposed);

    /// <summary>Opens a file in SSMS. UI thread.</summary>
    void OpenFile(string path);

    /// <summary>Opens a folder in File Explorer or a web page in the browser.</summary>
    void OpenExternal(string pathOrUrl);

    /// <summary>Opens the LocalPilot Settings page, on a section ("providers") or the last one.</summary>
    void ShowSettings(string? section);
}
