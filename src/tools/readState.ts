import * as vscode from 'vscode';
import * as fsp from 'fs/promises';
import { createHash } from 'crypto';
import { ToolResult } from '../types';

/**
 * Read-before-edit: per chat, what the agent last saw of each file (by read_file, or by writing it itself). Edits to
 * an existing file (edit_file, write_file, apply_patch) need such a record, and are refused when the file changed since
 * (another chat, a command, the user typing): the model would otherwise edit from a stale picture and clobber the change.
 * New files are exempt.
 */
interface Seen {
  mtimeMs: number;
  size: number;
  hash: string;
  at: number;
}

/** Above this the content is not hashed; modification time and size decide. */
const HASH_LIMIT_BYTES = 8 * 1024 * 1024;

const bySession = new Map<string, Map<string, Seen>>();

const key = (fsPath: string) => (process.platform === 'win32' ? fsPath.toLowerCase() : fsPath);
const hashOf = (text: string) => createHash('sha1').update(text).digest('hex');

function sessionMap(sessionId: string): Map<string, Seen> {
  let m = bySession.get(sessionId);
  if (!m) {
    m = new Map();
    bySession.set(sessionId, m);
    // Most recently used chats only.
    if (bySession.size > 200) {
      bySession.delete(bySession.keys().next().value!);
    }
  }
  return m;
}

/** The file as the tools see it: an open editor's text (maybe unsaved), else the disk. Undefined when it does not exist. */
async function snapshot(fsPath: string): Promise<{ mtimeMs: number; size: number; hash: string } | undefined> {
  let st: { mtimeMs: number; size: number; isFile(): boolean };
  try {
    st = await fsp.stat(fsPath);
  } catch {
    return undefined;
  }
  if (!st.isFile()) {
    return undefined;
  }
  const open = (vscode.workspace.textDocuments ?? []).find((d) => d.uri.scheme === 'file' && key(d.uri.fsPath) === key(fsPath));
  if (open?.isDirty) {
    return { mtimeMs: st.mtimeMs, size: st.size, hash: hashOf(open.getText()) };
  }
  if (st.size > HASH_LIMIT_BYTES) {
    return { mtimeMs: st.mtimeMs, size: st.size, hash: '' };
  }
  try {
    return { mtimeMs: st.mtimeMs, size: st.size, hash: hashOf(await fsp.readFile(fsPath, 'utf8')) };
  } catch {
    return undefined;
  }
}

/** Records that the agent of `sessionId` has seen `fsPath` as it is now (after a read or its own write). */
export async function recordSeen(sessionId: string, fsPath: string): Promise<void> {
  const snap = await snapshot(fsPath);
  if (snap) {
    sessionMap(sessionId).set(key(fsPath), { ...snap, at: Date.now() });
  } else {
    bySession.get(sessionId)?.delete(key(fsPath));
  }
}

/** Forgets a chat's records (tests, a deleted chat). */
export function forgetSeen(sessionId?: string): void {
  if (sessionId) {
    bySession.delete(sessionId);
  } else {
    bySession.clear();
  }
}

function ago(ms: number): string {
  const s = Math.max(0, Math.round(ms / 1000));
  return s < 60 ? `${s}s ago` : s < 3600 ? `${Math.round(s / 60)} min ago` : `${Math.round(s / 3600)} h ago`;
}

/**
 * Undefined when `fsPath` may be edited by `sessionId`'s agent: it does not exist (a new file), or the agent read it
 * and it has not changed since. Otherwise the refusal to return (nothing was changed).
 */
export async function staleRefusal(sessionId: string, fsPath: string, shown: string): Promise<ToolResult | undefined> {
  const now = await snapshot(fsPath);
  if (!now) {
    return undefined;
  }
  const seen = bySession.get(sessionId)?.get(key(fsPath));
  if (!seen) {
    return { content: `${shown} exists but you have not read it in this chat. Read it first with read_file (the part you change is enough), then make the edit. Nothing was changed.`, isError: true };
  }
  const same = seen.hash && now.hash ? seen.hash === now.hash : seen.mtimeMs === now.mtimeMs && seen.size === now.size;
  if (!same) {
    return { content: `${shown} changed since you last read it (${ago(Date.now() - seen.at)}): someone or something else edited it. Read it again with read_file and redo the edit on the current text. Nothing was changed.`, isError: true };
  }
  if (seen.mtimeMs !== now.mtimeMs) {
    // Saved again without a change (formatter, touch): still what the agent saw.
    sessionMap(sessionId).set(key(fsPath), { ...now, at: seen.at });
  }
  return undefined;
}
