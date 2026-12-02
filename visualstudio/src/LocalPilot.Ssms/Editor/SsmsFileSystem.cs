using EnvDTE80;
using LocalPilot.Acp.FileSystem;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace LocalPilot.Ssms.Editor;

/// <summary>
/// ACP's client file system on SSMS's documents. <c>fs/read_text_file</c> returns the buffer of a file open in a query
/// window (unsaved changes included), else the disk; <c>fs/write_text_file</c> replaces an open file's text through the
/// editor as one Undo step (Ctrl+Z in the query window puts it back), and saves it when it had no unsaved changes of the
/// user's. A file that is not open is written on disk, and opened afterwards when "Open edited files" is on.
/// </summary>
internal sealed class SsmsFileSystem : IAcpFileSystem
{
    private readonly JoinableTaskFactory jtf;
    private readonly Func<DTE2?> dte;
    private readonly Func<bool> openEditedFiles;
    private readonly DiskFileSystem disk = new();

    public SsmsFileSystem(JoinableTaskFactory jtf, Func<DTE2?> dte, Func<bool> openEditedFiles)
    {
        this.jtf = jtf;
        this.dte = dte;
        this.openEditedFiles = openEditedFiles;
    }

    public async Task<string> ReadTextFileAsync(string path, CancellationToken cancellationToken)
    {
        await this.jtf.SwitchToMainThreadAsync(cancellationToken);
        if (this.dte() is { } dte && OpenDocuments.FindOpen(dte, path, out _) is { } open)
        {
            return OpenDocuments.Text(open);
        }

        await TaskScheduler.Default;
        return await this.disk.ReadTextFileAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteTextFileAsync(string path, string content, CancellationToken cancellationToken)
    {
        await this.jtf.SwitchToMainThreadAsync(cancellationToken);
        var dte = this.dte();
        if (dte is not null && OpenDocuments.FindOpen(dte, path, out var document) is { } open)
        {
            if (OpenDocuments.Text(open) != content)
            {
                bool clean = document!.Saved;
                OpenDocuments.ReplaceAll(dte, open, content, "LocalPilot edit", crlf: false);
                if (clean)
                {
                    document.Save();
                }
            }

            return;
        }

        bool open2 = this.openEditedFiles();
        await TaskScheduler.Default;
        await this.disk.WriteTextFileAsync(path, content, cancellationToken).ConfigureAwait(false);
        if (open2 && dte is not null)
        {
            await this.jtf.SwitchToMainThreadAsync(cancellationToken);
            OpenDocuments.Open(dte, path);
        }
    }
}
