// LocalPilot's editor features over the Agent Client Protocol, for editors that host the CLI as their agent and cannot
// run VS Code's providers themselves (the Visual Studio extension): a completion at the cursor, an in-place edit of a
// selection and a commit message for the folder's changes. Each method calls the code VS Code uses for the same
// feature (completeFim, inlineEditMessages + quickPrompt + extractCode, commitMessagePrompt + cleanCommitMessage), so
// the prompts, the model routing and the post-processing are the same in every editor. Editors find them in
// `agentCapabilities._meta.localpilot.methods` (`initialize`).
import * as path from 'path';
import type { WorkspaceContext } from '../context/workspaceContext';
import { buildInstructions } from '../context/instructions';
import type { ProviderRegistry } from '../providers/registry';
import { runCmd } from '../tools/git';
import { cleanCommitMessage, commitMessagePrompt, commitRules } from '../ui/commitMessage';
import { completeFim } from '../ui/inlineCompletion';
import { extractCode, inlineEditMessages, quickPrompt } from '../ui/inlineEdit';

type Json = Record<string, unknown>;
export type EditorHandler = (params: Json) => Promise<unknown>;

export const ACP_EDITOR = {
  /** Fill in the middle at the cursor: `{ prefix, suffix, path?, language? }` → `{ text, model? }`. */
  complete: '_localpilot/complete',
  /** Rewrite code as told: `{ target, instruction, before?, after?, path?, language? }` → `{ code }`. */
  edit: '_localpilot/edit',
  /** A commit message for a folder's staged (else unstaged) changes: `{ cwd?, notes? }` → `{ message, staged, empty? }`. */
  commitMessage: '_localpilot/commitMessage',
} as const;

/** What the editor methods need from the running CLI. */
export interface EditorDeps {
  providers: ProviderRegistry;
  /** Project rules for the edited file (the same as the agent's). */
  workspace?: WorkspaceContext;
  /** The agent's folder (relative paths and the default repository). */
  cwd(): string;
}

/** JSON-RPC invalid params, as the ACP server reports it. */
function invalid(message: string): never {
  throw Object.assign(new Error(message), { code: -32602 });
}

const str = (v: unknown): string | undefined => (typeof v === 'string' ? v : undefined);

/** Pure: the last `n` lines of a text (the whole text when it has fewer). */
export function lastLines(text: string, n: number): string {
  let at = text.length;
  for (let i = 0; i < n; i++) {
    const nl = text.lastIndexOf('\n', at - 1);
    if (nl < 0) {
      return text;
    }
    at = nl;
  }
  return text.slice(at + 1);
}

/** Pure: the first `n` lines of a text (the whole text when it has fewer), without the line break after the last one. */
export function firstLines(text: string, n: number): string {
  let at = -1;
  for (let i = 0; i < n; i++) {
    const nl = text.indexOf('\n', at + 1);
    if (nl < 0) {
      return text;
    }
    at = nl;
  }
  return text.slice(0, at);
}

/** Pure: the workspace-relative path the model sees (forward slashes), or the name when the file is outside `root`. */
export function displayPath(file: string | undefined, root: string): string {
  if (!file) {
    return 'untitled';
  }
  const rel = path.isAbsolute(file) ? path.relative(root, file) : file;
  return (rel && !rel.startsWith('..') && !path.isAbsolute(rel) ? rel : path.basename(file)).split(path.sep).join('/');
}

/** Pure: the files `git status --porcelain -z` lists as untracked (`?? path`). */
export function untrackedFiles(porcelainZ: string): string[] {
  return porcelainZ
    .split('\0')
    .filter((e) => e.startsWith('?? '))
    .map((e) => e.slice(3));
}

/** The methods, by name (merged into the ACP host's `extensions`). */
export function editorMethods(deps: EditorDeps): Record<string, EditorHandler> {
  const complete: EditorHandler = async (p) => {
    const prefix = str(p.prefix);
    const suffix = str(p.suffix) ?? '';
    if (prefix === undefined) {
      invalid('prefix is required.');
    }
    // The same window VS Code's ghost text sends: 120 lines before the cursor and 40 after.
    const before = lastLines(prefix, 120);
    const after = firstLines(suffix, 40);
    const lineSuffix = suffix.split('\n')[0].replace(/\r$/, '');
    let model: string | undefined;
    const text = await completeFim(deps.providers, {
      file: displayPath(str(p.path), deps.cwd()),
      language: str(p.language) || 'text',
      prefix: before,
      suffix: after,
      lineSuffix,
      // A command the user ran: one request, so the model routing picks serves it even when it is a cloud model.
      explicit: true,
      onModel: (id) => (model = id),
    });
    return { text: text ?? '', ...(model ? { model } : {}) };
  };

  const edit: EditorHandler = async (p) => {
    const target = str(p.target);
    const instruction = str(p.instruction)?.trim();
    if (target === undefined || !target.trim()) {
      invalid('target (the code to edit) is required.');
    }
    if (!instruction) {
      invalid('instruction is required.');
    }
    const file = displayPath(str(p.path), deps.cwd());
    // The edited file brings in its conditional rules (`paths:` / `globs:` front matter), as in VS Code.
    const rules = deps.workspace ? await deps.workspace.loadInstructions(4000, deps.workspace.contextPaths('', [file])).catch(() => '') : '';
    const messages = inlineEditMessages({
      language: str(p.language) || 'text',
      file,
      before: lastLines(str(p.before) ?? '', 40),
      after: firstLines(str(p.after) ?? '', 40),
      target,
      instruction,
      rules,
      editor: str(p.editor) || 'the editor',
    });
    let finish: string | undefined;
    const raw = await quickPrompt(deps.providers, messages, { onFinish: (r) => (finish = r) });
    const code = extractCode(raw);
    if (finish === 'length' || code === undefined) {
      throw new Error('The reply was cut off: select less code, or raise maxOutputTokens in LocalPilot Settings.');
    }
    if (!code.trim()) {
      throw new Error('LocalPilot returned no code.');
    }
    return { code };
  };

  const commitMessage: EditorHandler = async (p) => {
    const cwd = str(p.cwd) ?? deps.cwd();
    if (!path.isAbsolute(cwd)) {
      invalid('cwd must be an absolute path.');
    }
    const top = await runCmd('git', ['rev-parse', '--show-toplevel'], cwd);
    if (top.code !== 0) {
      throw new Error(`${cwd} is not in a Git repository.`);
    }
    const root = top.out.trim();
    let diff = (await runCmd('git', ['diff', '--cached', '--no-color', '--no-ext-diff'], root)).out;
    const staged = !!diff.trim();
    let untracked: string[] = [];
    if (!staged) {
      diff = (await runCmd('git', ['diff', '--no-color', '--no-ext-diff'], root)).out;
      untracked = untrackedFiles((await runCmd('git', ['status', '--porcelain', '-z', '--untracked-files=all'], root)).out).slice(0, 50);
    }
    if (!diff.trim() && !untracked.length) {
      return { message: '', staged: false, empty: true };
    }
    const rules = commitRules(await buildInstructions([root]).then((r) => r.text, () => ''));
    const messages = commitMessagePrompt(diff, { notes: str(p.notes), rules, untracked, staged });
    const raw = await quickPrompt(deps.providers, messages, { maxTokens: 400, temperature: 0.2 });
    return { message: cleanCommitMessage(raw), staged };
  };

  return { [ACP_EDITOR.complete]: complete, [ACP_EDITOR.edit]: edit, [ACP_EDITOR.commitMessage]: commitMessage };
}
