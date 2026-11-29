using System.Collections.Concurrent;
using System.Text;

namespace LocalPilot.Acp.FileSystem;

/// <summary>
/// The client side of ACP's <c>fs/read_text_file</c> and <c>fs/write_text_file</c>. Visual Studio implements it with
/// the editor (unsaved buffers, undoable edits); <see cref="DiskFileSystem"/> is the plain fallback.
/// </summary>
public interface IAcpFileSystem
{
    /// <summary>The file's current text (the editor's buffer when it has unsaved changes).</summary>
    Task<string> ReadTextFileAsync(string path, CancellationToken cancellationToken);

    /// <summary>Replaces the file's text (creating it when missing).</summary>
    Task WriteTextFileAsync(string path, string content, CancellationToken cancellationToken);
}

/// <summary>Reads and writes files on disk as UTF-8 (keeping a BOM a file already has).</summary>
public sealed class DiskFileSystem : IAcpFileSystem
{
    public async Task<string> ReadTextFileAsync(string path, CancellationToken cancellationToken) =>
        await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);

    public async Task WriteTextFileAsync(string path, string content, CancellationToken cancellationToken)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        bool bom = false;
        if (File.Exists(path))
        {
            var head = new byte[3];
            await using var f = File.OpenRead(path);
            bom = await f.ReadAsync(head, cancellationToken).ConfigureAwait(false) == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
        }

        await File.WriteAllTextAsync(path, content, new UTF8Encoding(bom), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>A file the agent changed in this chat: its text before the first write and after the last.</summary>
public sealed record ChangedFile(string Path, string? Before, string After, int Writes)
{
    public bool IsNew => this.Before is null;
}

/// <summary>
/// Wraps a file system and remembers what the agent wrote, so the chat can list the changed files and open a diff
/// against the text from before the agent's first write. A read just before a write supplies the "before" text, so an
/// unsaved buffer is what the diff starts from.
/// </summary>
public sealed class TrackingFileSystem : IAcpFileSystem
{
    private readonly IAcpFileSystem inner;
    private readonly ConcurrentDictionary<string, ChangedFile> changes = new(StringComparer.OrdinalIgnoreCase);

    public TrackingFileSystem(IAcpFileSystem inner)
    {
        this.inner = inner;
    }

    /// <summary>A file was written (raised after the write).</summary>
    public event Action<ChangedFile>? FileChanged;

    public IReadOnlyList<ChangedFile> Changes => this.changes.Values.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase).ToList();

    public Task<string> ReadTextFileAsync(string path, CancellationToken cancellationToken) => this.inner.ReadTextFileAsync(path, cancellationToken);

    public async Task WriteTextFileAsync(string path, string content, CancellationToken cancellationToken)
    {
        string? before = null;
        bool known = this.changes.TryGetValue(path, out var prior);
        if (!known)
        {
            try
            {
                before = await this.inner.ReadTextFileAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                before = null;
            }
        }

        await this.inner.WriteTextFileAsync(path, content, cancellationToken).ConfigureAwait(false);
        var change = known ? prior! with { After = content, Writes = prior!.Writes + 1 } : new ChangedFile(path, before, content, 1);
        this.changes[path] = change;
        this.FileChanged?.Invoke(change);
    }

    /// <summary>Forgets the changes (a new chat).</summary>
    public void Clear() => this.changes.Clear();
}
