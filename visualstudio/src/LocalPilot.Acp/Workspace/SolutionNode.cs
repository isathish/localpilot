namespace LocalPilot.Acp.Workspace;

/// <summary>What a Solution Explorer node is.</summary>
public enum SolutionNodeKind
{
    File,
    Folder,
    Project,
    Solution,
}

/// <summary>
/// A Solution Explorer node as the chat attaches it: <see cref="Path"/> is what the agent reads (a project's or a
/// solution's folder, a folder, or a file), <see cref="Label"/> the chip's text.
/// </summary>
public sealed record SolutionNode(SolutionNodeKind Kind, string Path, string Label, string Name)
{
    private static readonly string[] SolutionExtensions = [".sln", ".slnx", ".slnf"];

    private static readonly string[] ProjectExtensions =
    [
        ".csproj", ".vbproj", ".fsproj", ".vcxproj", ".sqlproj", ".esproj", ".pyproj", ".njsproj", ".shproj", ".wapproj", ".proj", ".dcproj",
    ];

    /// <summary>
    /// Classifies the path Visual Studio gives for the selected node (a <c>.sln</c> for the solution, a project file for
    /// a project, a directory for a folder, else a file); null for an empty path.
    /// </summary>
    public static SolutionNode? FromPath(string? path, Func<string, bool> directoryExists)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string p = path!.TrimEnd('/', '\\');
        if (p.Length == 0)
        {
            return null;
        }

        string name = System.IO.Path.GetFileName(p);
        if (directoryExists(p))
        {
            return new(SolutionNodeKind.Folder, p, name + "/", name);
        }

        string ext = System.IO.Path.GetExtension(p);
        string dir = System.IO.Path.GetDirectoryName(p) ?? p;
        string stem = System.IO.Path.GetFileNameWithoutExtension(p);
        if (SolutionExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
        {
            return new(SolutionNodeKind.Solution, dir, $"Solution {stem}", stem);
        }

        if (ProjectExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
        {
            return new(SolutionNodeKind.Project, dir, $"Project {stem}", stem);
        }

        return new(SolutionNodeKind.File, p, name, name);
    }

    /// <summary>The prompt of "Explain with LocalPilot" on this node (Ask mode: nothing is changed).</summary>
    public string ExplainPrompt => this.Kind switch
    {
        SolutionNodeKind.Solution => $"Give an overview of the solution {this.Name} in this folder: its projects, what each is for, how they depend on each other, and where to start reading. Ask mode: do not change anything.",
        SolutionNodeKind.Project => $"Explain the project {this.Name} in this folder: what it is for, its main parts and entry points, its dependencies, and how it fits into the solution. Ask mode: do not change anything.",
        SolutionNodeKind.Folder => $"Explain the folder {this.Name}: what the files in it do and how they fit together. Ask mode: do not change anything.",
        _ => $"Explain {this.Name}: what it is for, how it works, and how it fits into the rest of the project. Ask mode: do not change anything.",
    };

    /// <summary>The chat's short title of the explain request ("Explain project Api").</summary>
    public string ExplainDisplay => this.Kind switch
    {
        SolutionNodeKind.Solution => $"Explain solution {this.Name}",
        SolutionNodeKind.Project => $"Explain project {this.Name}",
        SolutionNodeKind.Folder => $"Explain folder {this.Name}",
        _ => $"Explain {this.Name}",
    };
}
