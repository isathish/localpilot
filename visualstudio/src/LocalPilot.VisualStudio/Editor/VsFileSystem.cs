using LocalPilot.Acp.FileSystem;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.RpcContracts.Documents;

namespace LocalPilot.VisualStudio.Editor;

/// <summary>
/// ACP's client file system on Visual Studio's documents. <c>fs/read_text_file</c> returns the editor's buffer when the
/// file is open with unsaved changes (else the disk); <c>fs/write_text_file</c> replaces the text through the editor
/// (one undo step, seen by source control and the solution) and saves. A file that is not open is opened first (unless
/// "Open edited files" is off); a new file is created on disk.
/// </summary>
internal sealed class VsFileSystem : IAcpFileSystem
{
    private readonly VisualStudioExtensibility extensibility;
    private readonly Func<CancellationToken, Task<bool>> openEditedFiles;
    private readonly DiskFileSystem disk = new();

    public VsFileSystem(VisualStudioExtensibility extensibility, Func<CancellationToken, Task<bool>> openEditedFiles)
    {
        this.extensibility = extensibility;
        this.openEditedFiles = openEditedFiles;
    }

    public async Task<string> ReadTextFileAsync(string path, CancellationToken cancellationToken)
    {
        var open = await this.FindOpenAsync(path, cancellationToken);
        if (open is not null)
        {
            var doc = await this.extensibility.Documents().GetTextDocumentSnapshotAsync(open, cancellationToken);
            if (doc is not null && doc.IsDirty)
            {
                return doc.Text.CopyToString();
            }
        }

        return await this.disk.ReadTextFileAsync(path, cancellationToken);
    }

    public async Task WriteTextFileAsync(string path, string content, CancellationToken cancellationToken)
    {
        var open = await this.FindOpenAsync(path, cancellationToken);
        if (open is null && (!File.Exists(path) || !await this.openEditedFiles(cancellationToken)))
        {
            bool created = !File.Exists(path);
            await this.disk.WriteTextFileAsync(path, content, cancellationToken);
            if (created && await this.openEditedFiles(cancellationToken))
            {
                await this.extensibility.Documents().OpenDocumentAsync(new Uri(path), cancellationToken);
            }

            return;
        }

        var uri = new Uri(path);
        for (int attempt = 0; ; attempt++)
        {
            ITextDocumentSnapshot doc = open is not null
                ? await this.extensibility.Documents().GetTextDocumentSnapshotAsync(open, cancellationToken) ?? throw new IOException($"{path} is not a text document.")
                : await this.extensibility.Documents().OpenTextDocumentAsync(uri, cancellationToken);
            if (doc.Text.CopyToString() == content)
            {
                break;
            }

            try
            {
                await this.extensibility.Editor().EditAsync(batch => doc.AsEditable(batch).Replace(doc.Text, content), cancellationToken);
                break;
            }
            catch (InvalidOperationException) when (attempt < 2)
            {
                // The buffer changed between the snapshot and the edit (the user typed): take a new snapshot.
                open = await this.FindOpenAsync(path, cancellationToken);
            }
        }

        await this.extensibility.Documents().SaveDocumentAsync(uri, cancellationToken);
    }

    private async Task<DocumentSnapshot?> FindOpenAsync(string path, CancellationToken cancellationToken)
    {
        var docs = await this.extensibility.Documents().GetOpenDocumentsAsync(cancellationToken);
        string full = Path.GetFullPath(path);
        return docs.FirstOrDefault(d => d.Moniker.IsFile && string.Equals(Path.GetFullPath(d.Moniker.LocalPath), full, StringComparison.OrdinalIgnoreCase));
    }
}
