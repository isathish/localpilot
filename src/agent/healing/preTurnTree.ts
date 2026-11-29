import * as cp from 'child_process';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { git } from '../checkpoints';
import type { CheckSpec, ExecResult } from './types';

/**
 * The workspace as it was before the turn, rebuilt from the turn's git checkpoint in a temporary folder, so a check
 * that failed after the turn can be run again where the turn's changes do not exist (the lazy test baseline). Nothing
 * here touches the user's working tree, index or stash: files are written through a private index file into a folder
 * under the OS temp dir, which `dispose` removes.
 */

/** The turn's git checkpoint: a stash-shaped commit (untracked files in its third parent) or a clean HEAD. */
export interface PreTurnSource {
  /** Git top level the checkpoint was taken in. */
  root: string;
  sha: string;
  kind: 'stash' | 'commit';
}

export interface PreTurnTree {
  /** The folder that stands for the workspace root (the git top level, or a subfolder of it). */
  root: string;
  dispose(): Promise<void>;
}

/** Runs a check command in `cwd` (absolute); injected in tests. */
export type PreTurnExec = (spec: CheckSpec, cwd: string, signal: AbortSignal) => Promise<ExecResult>;

/** Ignored dependency folders linked into the copy so the check can run; never build outputs (a run there would write into them). */
const LINKED_DIRS = ['node_modules', '.venv', 'venv'];
const MAX_OUTPUT = 512 * 1024;

/**
 * Writes the checkpoint's tree into a new temporary folder; undefined when git cannot produce it or `workspaceRoot`
 * is not inside the checkpoint's repository.
 */
export async function materialisePreTurnTree(src: PreTurnSource, workspaceRoot: string, depFolders: readonly string[] = ['']): Promise<PreTurnTree | undefined> {
  if (!/^[0-9a-f]{7,64}$/i.test(src.sha)) {
    return undefined;
  }
  const rel = path.relative(realpath(src.root), realpath(workspaceRoot));
  if (rel.startsWith('..') || path.isAbsolute(rel)) {
    return undefined;
  }
  const dir = realpath(await fs.promises.mkdtemp(path.join(os.tmpdir(), 'lp-preturn-')));
  const dispose = () => fs.promises.rm(dir, { recursive: true, force: true }).catch(() => undefined);
  try {
    const tree = path.join(dir, 'tree');
    await fs.promises.mkdir(tree);
    const commits = src.kind === 'stash' ? [src.sha, `${src.sha}^3`] : [src.sha];
    for (const [i, commit] of commits.entries()) {
      const exists = await git(['rev-parse', '--verify', '-q', `${commit}^{commit}`], src.root);
      if (exists.code !== 0) {
        if (i === 0) {
          await dispose();
          return undefined;
        }
        continue; // a stash without untracked files has no third parent
      }
      // A private index: the user's index is never read or written.
      const env = { GIT_INDEX_FILE: path.join(dir, `index${i}`) };
      const read = await git(['read-tree', commit], src.root, { env });
      const out = read.code === 0 ? await git(['checkout-index', '-a', '-f', `--prefix=${tree}${path.sep}`], src.root, { env }) : read;
      if (out.code !== 0) {
        await dispose();
        return undefined;
      }
    }
    const root = path.join(tree, rel);
    if (!fs.existsSync(root)) {
      await dispose();
      return undefined;
    }
    for (const folder of new Set(['', ...depFolders])) {
      for (const d of LINKED_DIRS) {
        const from = path.join(workspaceRoot, folder, d);
        const to = path.join(root, folder, d);
        if (isDir(from) && !fs.existsSync(to) && fs.existsSync(path.dirname(to))) {
          await fs.promises.symlink(from, to, process.platform === 'win32' ? 'junction' : 'dir').catch(() => undefined);
        }
      }
    }
    return { root, dispose };
  } catch {
    await dispose();
    return undefined;
  }
}

/** The check command in a shell, killed (with its process group) on abort; output is the combined stdout/stderr tail. */
export const runInFolder: PreTurnExec = (spec, cwd, signal) =>
  new Promise<ExecResult>((resolve) => {
    if (signal.aborted) {
      resolve({ exitCode: null, output: '', timedOut: true });
      return;
    }
    let child: cp.ChildProcess;
    try {
      child = cp.spawn(spec.command, { cwd, shell: true, detached: process.platform !== 'win32', windowsHide: true, env: { ...process.env, CI: '1', FORCE_COLOR: '0', NO_COLOR: '1' } });
    } catch (e) {
      resolve({ exitCode: null, output: e instanceof Error ? e.message : String(e) });
      return;
    }
    let output = '';
    const add = (d: Buffer) => {
      output += d.toString('utf8');
      if (output.length > MAX_OUTPUT) {
        output = output.slice(-MAX_OUTPUT);
      }
    };
    child.stdout?.on('data', add);
    child.stderr?.on('data', add);
    let killed = false;
    const kill = () => {
      killed = true;
      try {
        if (process.platform !== 'win32' && child.pid) {
          process.kill(-child.pid, 'SIGKILL');
        } else {
          child.kill('SIGKILL');
        }
      } catch {
        // already gone
      }
    };
    signal.addEventListener('abort', kill, { once: true });
    child.stdin?.end();
    child.on('error', (e) => {
      signal.removeEventListener('abort', kill);
      resolve({ exitCode: null, output: output || e.message });
    });
    child.on('close', (code) => {
      signal.removeEventListener('abort', kill);
      resolve(killed ? { exitCode: null, output, timedOut: true } : { exitCode: code ?? null, output });
    });
  });

function realpath(p: string): string {
  try {
    return fs.realpathSync(p);
  } catch {
    return path.resolve(p);
  }
}

function isDir(p: string): boolean {
  try {
    return fs.statSync(p).isDirectory();
  } catch {
    return false;
  }
}
