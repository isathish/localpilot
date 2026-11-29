import * as vscode from 'vscode'; // → src/cli/vscodeShim.ts in the CLI bundle

/**
 * ACP client file system: when the editor advertises `fs.readTextFile` / `fs.writeTextFile` in `initialize`, the agent's
 * text documents are read from and saved through the editor (`fs/read_text_file`, `fs/write_text_file`), so a file the
 * user has open with unsaved changes is what the agent sees, and its edits land in the editor's buffer (undo, source
 * control and the editor's own file watchers see them). Works by wrapping the CLI's `vscode` shim: `openTextDocument`
 * refreshes a clean document with the editor's text and `TextDocument.save` hands the text to the editor. Inert outside
 * the CLI (the real `vscode` module, the smoke tests' stub).
 */

export interface ClientFiles {
  /** The editor's text of an absolute path, or undefined to keep the text on disk. */
  read?(path: string): Promise<string | undefined>;
  /** Writes through the editor; false when there is no session to ask (the CLI writes the disk itself). */
  write?(path: string, content: string): Promise<boolean>;
}

interface ShimDoc {
  readonly uri: { fsPath: string; scheme: string };
  isDirty: boolean;
  getText(): string;
  _reset(text: string): void;
  save(): Promise<boolean>;
}

interface ShimLike {
  TextDocument?: { prototype: ShimDoc };
  workspace: { openTextDocument(arg: unknown): Promise<ShimDoc> };
}

let current: ClientFiles | undefined;
let installed = false;

/** Routes document reads and saves through `files` (undefined stops). False when this process does not run the shim. */
export function useClientFiles(files: ClientFiles | undefined): boolean {
  current = files;
  if (installed || !files) {
    return installed;
  }
  const shim = vscode as unknown as ShimLike;
  const proto = shim.TextDocument?.prototype;
  if (!proto || typeof proto._reset !== 'function' || typeof proto.save !== 'function' || typeof shim.workspace?.openTextDocument !== 'function') {
    return false;
  }
  installed = true;
  const open = shim.workspace.openTextDocument.bind(shim.workspace);
  shim.workspace.openTextDocument = async (arg: unknown) => {
    const doc = await open(arg);
    const read = current?.read;
    if (read && !doc.isDirty && doc.uri.scheme === 'file') {
      const text = await read(doc.uri.fsPath).catch(() => undefined);
      if (typeof text === 'string' && text !== doc.getText()) {
        doc._reset(text);
      }
    }
    return doc;
  };
  const save = proto.save;
  proto.save = async function (this: ShimDoc): Promise<boolean> {
    const write = current?.write;
    if (!write || this.uri.scheme !== 'file' || !(await write(this.uri.fsPath, this.getText()))) {
      return save.call(this);
    }
    this.isDirty = false;
    return true;
  };
  return true;
}
