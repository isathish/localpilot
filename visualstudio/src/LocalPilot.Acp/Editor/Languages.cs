namespace LocalPilot.Acp.Editor;

/// <summary>
/// The language a file is written in, as VS Code names it (its <c>languageId</c>), from the file's extension: the model
/// is told "an expert csharp programmer" and the completion header says "(csharp)" in both editors.
/// </summary>
public static class Languages
{
    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp", [".csx"] = "csharp", [".vb"] = "vb", [".fs"] = "fsharp", [".fsx"] = "fsharp",
        [".c"] = "c", [".h"] = "cpp", [".cpp"] = "cpp", [".cc"] = "cpp", [".cxx"] = "cpp", [".hpp"] = "cpp", [".hxx"] = "cpp",
        [".ts"] = "typescript", [".tsx"] = "typescriptreact", [".js"] = "javascript", [".jsx"] = "javascriptreact", [".mjs"] = "javascript", [".cjs"] = "javascript",
        [".py"] = "python", [".java"] = "java", [".go"] = "go", [".rs"] = "rust", [".rb"] = "ruby", [".php"] = "php", [".swift"] = "swift", [".kt"] = "kotlin",
        [".sql"] = "sql", [".ps1"] = "powershell", [".psm1"] = "powershell", [".sh"] = "shellscript", [".bat"] = "bat", [".cmd"] = "bat",
        [".json"] = "json", [".xml"] = "xml", [".xaml"] = "xml", [".csproj"] = "xml", [".vbproj"] = "xml", [".props"] = "xml", [".targets"] = "xml", [".config"] = "xml",
        [".yml"] = "yaml", [".yaml"] = "yaml", [".md"] = "markdown", [".html"] = "html", [".htm"] = "html", [".cshtml"] = "razor", [".razor"] = "razor",
        [".css"] = "css", [".scss"] = "scss", [".less"] = "less", [".txt"] = "plaintext",
    };

    public static string FromPath(string? path)
    {
        string ext = Path.GetExtension(path ?? string.Empty);
        return ext.Length == 0 ? "plaintext" : ByExtension.TryGetValue(ext, out var id) ? id : ext.Substring(1).ToLowerInvariant();
    }
}
