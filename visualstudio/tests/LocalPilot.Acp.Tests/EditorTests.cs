using System.Text.Json.Nodes;
using LocalPilot.Acp.Editor;
using LocalPilot.Acp.FileSystem;
using LocalPilot.Acp.Hosting;
using Xunit;

namespace LocalPilot.Acp.Tests;

/// <summary>The editor features' pure parts: the text a request sends, where an edit lands, which lines changed.</summary>
public class EditorTests
{
    private static string Numbered(int count, string eol = "\n") => string.Join(eol, Enumerable.Range(0, count).Select(i => $"line {i}"));

    [Fact]
    public void CompletionSendsVsCodesWindowAroundTheCaret()
    {
        string text = Numbered(300);
        int caret = text.IndexOf("line 200", StringComparison.Ordinal) + "line 2".Length;
        var at = CompletionContext.At(text, caret);
        Assert.StartsWith("line 80\n", at.Prefix, StringComparison.Ordinal);
        Assert.EndsWith("\nline 2", at.Prefix, StringComparison.Ordinal);
        Assert.Equal(121, at.Prefix.Split('\n').Length);
        Assert.StartsWith("00\nline 201", at.Suffix, StringComparison.Ordinal);
        Assert.EndsWith("\nline 240", at.Suffix, StringComparison.Ordinal);
        Assert.Equal(41, at.Suffix.Split('\n').Length);
    }

    [Fact]
    public void CompletionNearTheEdgesAndWithCrLf()
    {
        var start = CompletionContext.At("abc\r\ndef", 0);
        Assert.Equal(string.Empty, start.Prefix);
        Assert.Equal("abc\r\ndef", start.Suffix);

        var end = CompletionContext.At("abc\r\ndef", 8);
        Assert.Equal("abc\r\ndef", end.Prefix);
        Assert.Equal(string.Empty, end.Suffix);

        // The suffix ends before the \r of the 40th line after the caret's.
        var crlf = CompletionContext.At(Numbered(60, "\r\n"), 0);
        Assert.EndsWith("line 40", crlf.Suffix, StringComparison.Ordinal);

        var clamped = CompletionContext.At("x", 99);
        Assert.Equal("x", clamped.Prefix);
    }

    [Fact]
    public void EditRegionTakesTheSelectionsWholeLines()
    {
        string text = "a\nbb\nccc\ndddd\n";
        // From the middle of "bb" to the middle of "ccc".
        var r = EditRegion.For(text, 3, 7);
        Assert.Equal("bb\nccc", r.Target);
        Assert.Equal((2, 3), (r.FirstLine, r.LastLine));
        Assert.Equal("a\n", r.Before);
        Assert.Equal("\ndddd\n", r.After);

        // A selection of whole lines ends at the start of the next one: that line is left out.
        var lines = EditRegion.For(text, 2, 9);
        Assert.Equal("bb\nccc", lines.Target);
    }

    [Fact]
    public void EditRegionWithoutASelectionIsFifteenLinesEachSide()
    {
        string text = Numbered(100, "\r\n");
        int caret = text.IndexOf("line 50", StringComparison.Ordinal);
        var r = EditRegion.For(text, caret, caret);
        Assert.Equal((36, 66), (r.FirstLine, r.LastLine));
        Assert.StartsWith("line 35\r\n", r.Target, StringComparison.Ordinal);
        Assert.EndsWith("\r\nline 65", r.Target, StringComparison.Ordinal);
        // 40 lines of context before and after.
        Assert.StartsWith("line 0\r\n", r.Before, StringComparison.Ordinal);
        Assert.EndsWith("line 34\r\n", r.Before, StringComparison.Ordinal);
        Assert.EndsWith("line 99", r.After, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyReplacesTheTargetEvenAfterTheUserTyped()
    {
        string text = "head\r\nint a = 1;\r\ntail\r\n";
        var r = EditRegion.For(text, 6, 8);
        Assert.Equal("int a = 1;", r.Target);
        Assert.Equal("head\r\nint a = 2;\r\nint b = 3;\r\ntail\r\n", r.Apply(text, text, "int a = 2;\nint b = 3;"));

        // The user added a line above while the model was writing: the target is found again.
        string typed = "// new\r\n" + text;
        Assert.Equal("// new\r\nhead\r\nint a = 2;\r\ntail\r\n", r.Apply(text, typed, "int a = 2;"));

        // Gone, or there twice: nothing is applied.
        Assert.Null(r.Apply(text, "head\r\ntail\r\n", "x"));
        Assert.Null(r.Apply(text, "int a = 1;\r\n" + text, "x"));
    }

    [Fact]
    public void ChangedLinesAreTheAddedAndModifiedOnes()
    {
        Assert.Empty(LineDiff.ChangedLines("a\nb\n", "a\r\nb\r\n"));
        Assert.Equal(new[] { 1 }, LineDiff.ChangedLines("a\nb\nc\n", "a\nB\nc\n"));
        Assert.Equal(new[] { 1, 2 }, LineDiff.ChangedLines("a\nd\n", "a\nb\nc\nd\n"));
        // A deletion changes no remaining line.
        Assert.Empty(LineDiff.ChangedLines("a\nb\nc\n", "a\nc\n"));
        // Moved lines: the common subsequence stays, the rest is new.
        Assert.Equal(new[] { 0 }, LineDiff.ChangedLines("a\nb\nc\n", "c\na\nb\n"));
        // A new file: every line.
        Assert.Equal(new[] { 0, 1 }, LineDiff.ChangedLines(null, "x\ny"));
        Assert.Empty(LineDiff.ChangedLines(null, string.Empty));
    }

    [Fact]
    public void AHugeRewriteMarksTheMiddleWithoutMatching()
    {
        string before = "head\n" + Numbered(1200) + "\ntail\n";
        string after = "head\n" + string.Join("\n", Enumerable.Range(0, 1000).Select(i => $"new {i}")) + "\ntail\n";
        var changed = LineDiff.ChangedLines(before, after);
        Assert.Equal(1000, changed.Count);
        Assert.Equal(1, changed[0]);
        Assert.Equal(1000, changed[^1]);
    }

    [Fact]
    public void ResultsParse()
    {
        var c = CompletionResult.Parse(JsonNode.Parse("""{"text":"x + 1","model":"ollama/qwen"}"""));
        Assert.Equal(("x + 1", "ollama/qwen"), (c.Text, c.Model));
        Assert.Equal(string.Empty, CompletionResult.Parse(null).Text);

        var m = CommitMessageResult.Parse(JsonNode.Parse("""{"message":"fix: a","staged":true}"""));
        Assert.Equal(("fix: a", true, false), (m.Message, m.Staged, m.Empty));
        Assert.True(CommitMessageResult.Parse(JsonNode.Parse("""{"message":"","staged":false,"empty":true}""")).Empty);
        Assert.True(CommitMessageResult.Parse(JsonNode.Parse("""{"message":"  "}""")).Empty);
    }

    [Fact]
    public void LanguagesAndActionPromptsMatchVsCode()
    {
        Assert.Equal("csharp", Languages.FromPath(@"C:\src\Program.CS"));
        Assert.Equal("typescriptreact", Languages.FromPath("/a/b.tsx"));
        Assert.Equal("toml", Languages.FromPath("Cargo.toml"));
        Assert.Equal("plaintext", Languages.FromPath("Makefile"));
        Assert.Equal("plaintext", Languages.FromPath(null));

        Assert.Contains("unit tests for this csharp code", EditorActions.Prompt(EditorAction.Tests, "csharp"), StringComparison.Ordinal);
        Assert.Contains("edit_file", EditorActions.Prompt(EditorAction.Fix, "csharp"), StringComparison.Ordinal);
        Assert.DoesNotContain("edit_file", EditorActions.Prompt(EditorAction.Explain, "csharp"), StringComparison.Ordinal);
        Assert.False(EditorActions.Changes(EditorAction.Explain));
        Assert.True(EditorActions.Changes(EditorAction.Docs));
        Assert.Equal("Refactor: a.cs, lines 3-9", EditorActions.Title(EditorAction.Refactor, "a.cs, lines 3-9"));
    }

    [Fact]
    public async Task AnAgentWithoutTheMethodsSaysToUpdate()
    {
        await using var host = new AgentHost(() => throw new InvalidOperationException("not started"), new DiskFileSystem(), "0.0.0-test");
        var e = await Assert.ThrowsAsync<NotSupportedException>(() => host.CompleteAsync(new CompletionContext("a", "b"), null, null));
        Assert.Contains("Update LocalPilot", e.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<NotSupportedException>(() => host.EditAsync(EditRegion.For("x", 0, 1), "do", null, null));
        await Assert.ThrowsAsync<NotSupportedException>(() => host.CommitMessageAsync(Path.GetTempPath(), null));
    }

    [Fact]
    public async Task ReviewListTellsWhenItIsClearedAndFindsAChange()
    {
        string dir = Directory.CreateTempSubdirectory("lp-vs-review-").FullName;
        try
        {
            var files = new TrackingFileSystem(new DiskFileSystem());
            string path = Path.Combine(dir, "a.txt");
            await File.WriteAllTextAsync(path, "one\n");
            await files.WriteTextFileAsync(path, "two\n", CancellationToken.None);
            Assert.Equal("one\n", files.Find(path.ToUpperInvariant())?.Before);
            int cleared = 0;
            files.Cleared += () => cleared++;
            files.Clear();
            Assert.Equal(1, cleared);
            Assert.Null(files.Find(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
