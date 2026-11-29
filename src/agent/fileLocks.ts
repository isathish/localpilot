import * as path from 'path';

/**
 * Per-file write locks for parallel workers. Subagents started together (run_parallel_subagents, run_todos_parallel)
 * share the workspace, and two of them editing the same file overwrite each other's changes without either noticing.
 * The first worker to write a file holds it until its run ends; another worker of the same chat that tries to write it
 * meanwhile is refused with a clear tool error (nothing is written), so it can leave the file to its owner and report.
 *
 * Chosen over per-worker git worktrees for parallel writers: no copy of the repository per worker, results land in the
 * user's checkout directly (no merge step), and the conflict the prompt already warns about ("never give two parallel
 * items the same file") becomes enforced instead of silent. Workers in an isolated worktree have their own paths, so
 * they never contend. The main agent (depth 0) never runs concurrently with its own workers and is not locked.
 */
export class FileLocks {
  /** Root chat → file path → owning worker session. */
  private readonly owners = new Map<string, Map<string, { session: string; label: string }>>();

  private static key(fsPath: string): string {
    const p = path.resolve(fsPath);
    return process.platform === 'win32' || process.platform === 'darwin' ? p.toLowerCase() : p;
  }

  /**
   * Claims `fsPath` for the worker `session` of chat `root`. Returns undefined when the worker may write, or the label
   * of the worker that holds the file.
   */
  claim(root: string, fsPath: string, session: string, label = session): string | undefined {
    let files = this.owners.get(root);
    if (!files) {
      files = new Map();
      this.owners.set(root, files);
    }
    const k = FileLocks.key(fsPath);
    const held = files.get(k);
    if (held && held.session !== session) {
      return held.label;
    }
    files.set(k, { session, label });
    return undefined;
  }

  /** Releases every file the worker `session` holds (its run ended). */
  release(session: string): void {
    for (const [root, files] of this.owners) {
      for (const [k, v] of files) {
        if (v.session === session) {
          files.delete(k);
        }
      }
      if (!files.size) {
        this.owners.delete(root);
      }
    }
  }

  /** Files currently held (tests and diagnostics). */
  held(root: string): string[] {
    return [...(this.owners.get(root)?.keys() ?? [])];
  }
}

/** One table for the process: workers of one chat may be started by different tool calls. */
export const fileLocks = new FileLocks();

/** The refusal a worker gets for a file another worker holds. */
export function lockedMessage(fsPath: string, owner: string): string {
  return `${fsPath} is being edited by another parallel worker (${owner}). Nothing was written. Leave this file to that worker: finish your other changes and say in your report that this file needs a follow-up.`;
}
