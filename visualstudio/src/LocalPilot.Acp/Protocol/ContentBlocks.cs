using System.Text.Json.Nodes;

namespace LocalPilot.Acp.Protocol;

/// <summary>Builds the content blocks of a <c>session/prompt</c>.</summary>
public static class ContentBlocks
{
    public static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    /// <summary>A file's text embedded in the prompt (a selection, or a whole small file).</summary>
    public static JsonObject Resource(string path, string text, string? mimeType = null)
    {
        var resource = new JsonObject { ["uri"] = FileUri(path), ["text"] = text };
        if (mimeType is not null)
        {
            resource["mimeType"] = mimeType;
        }

        return new JsonObject { ["type"] = "resource", ["resource"] = resource };
    }

    /// <summary>An image (base64 data), for models that see images.</summary>
    public static JsonObject Image(string mimeType, string base64) => new() { ["type"] = "image", ["mimeType"] = mimeType, ["data"] = base64 };

    /// <summary>A link to a file the agent reads itself.</summary>
    public static JsonObject Link(string path) => new()
    {
        ["type"] = "resource_link",
        ["uri"] = FileUri(path),
        ["name"] = Path.GetFileName(path.TrimEnd('/', '\\')),
    };

    /// <summary><c>file:///C:/a%20b/c.cs</c> for <c>C:\a b\c.cs</c>; <c>file:///home/x</c> for <c>/home/x</c>.</summary>
    public static string FileUri(string path)
    {
        string p = path.Replace('\\', '/');
        if (!p.StartsWith('/'))
        {
            p = "/" + p;
        }

        return "file://" + string.Join("/", p.Split('/').Select(Uri.EscapeDataString)).Replace("%3A", ":", StringComparison.Ordinal);
    }
}
