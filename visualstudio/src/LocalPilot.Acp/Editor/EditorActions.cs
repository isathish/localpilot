namespace LocalPilot.Acp.Editor;

/// <summary>What an editor action on code asks the agent (the editor context menu and the CodeLens popup).</summary>
public enum EditorAction
{
    Explain,
    Fix,
    Refactor,
    Tests,
    Docs,
}

/// <summary>
/// The editor actions' prompts, word for word VS Code's (localpilot.explainSelection, fixSelection, refactorSelection,
/// generateTests, generateDocs in src/extension.ts), so both editors ask the agent the same thing.
/// </summary>
public static class EditorActions
{
    /// <summary>The task the agent gets, for code in <paramref name="language"/> (VS Code's languageId).</summary>
    public static string Prompt(EditorAction action, string language) => action switch
    {
        EditorAction.Explain => "Explain what this code does, how it fits into the codebase, and point out anything surprising.",
        EditorAction.Fix => "Find and fix bugs or problems in this code. Apply the fix with edit_file and explain the change.",
        EditorAction.Refactor => "Refactor this code for clarity and maintainability without changing behaviour. Apply the changes with edit_file.",
        EditorAction.Tests => $"Write thorough unit tests for this {language} code using the test framework already used in this project (check first). Create the test file with write_file.",
        EditorAction.Docs => "Add concise documentation comments to this code (only where they add information). Apply with edit_file.",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    /// <summary>The chat row's title ("Explain: Program.cs").</summary>
    public static string Title(EditorAction action, string fileName) => action switch
    {
        EditorAction.Explain => "Explain",
        EditorAction.Fix => "Fix",
        EditorAction.Refactor => "Refactor",
        EditorAction.Tests => "Tests",
        _ => "Docs",
    } + ": " + fileName;

    /// <summary>Whether the action changes files (VS Code runs it in Agent mode; Explain runs in Ask mode).</summary>
    public static bool Changes(EditorAction action) => action != EditorAction.Explain;
}
