/**
 * Smoke checks (bundled into scripts/smoke.ts) for the editor integrations: the notebook_edit JSON fallback the CLI
 * uses, the cell context of the notebook commands, and the one-shot commit message prompt.
 */
import { applyNotebookJsonEdit, describeCells, emptyNotebook, parseNotebookEditArgs } from '../src/tools/notebookCells';
import { notebookToCompactText } from '../src/context/extractors';
import { cleanCommitMessage, commitMessagePrompt, commitRules, truncateDiff } from '../src/ui/commitMessage';
import * as cp from 'child_process';
import * as nodeFs from 'fs';
import * as nodeOs from 'os';
import * as nodePath from 'path';
import { ACP_EDITOR, displayPath, editorMethods, firstLines, lastLines, untrackedFiles } from '../src/cli/acpEditor';
import { inlineEditMessages } from '../src/ui/inlineEdit';
import type { ProviderRegistry } from '../src/providers/registry';
import type { ModelInfo, StreamEvent } from '../src/types';

type Check = (name: string, cond: boolean, detail?: unknown) => void;

export function editorIntegration(check: Check): void {
  console.log('\n[notebook_edit / cell context / commit message]');
  const nb = JSON.stringify({ cells: [{ cell_type: 'code', execution_count: 1, metadata: {}, outputs: [{ output_type: 'stream', text: 'x' }], source: ['a = 1'] }], metadata: {}, nbformat: 4, nbformat_minor: 4 }, null, 1);
  const ins = applyNotebookJsonEdit(nb, { action: 'insert', cell: 1, cellType: 'markdown', source: '# Head\ntext' });
  const view = notebookToCompactText(ins.json).text;
  check('notebook JSON insert: new cell first, read_file numbering follows', /^# \[markdown\] cell 1\n# Head\ntext\n# \[code\] cell 2 \(exec 1\)/.test(view), view);
  check('notebook JSON: no ids before nbformat 4.5', !/"id"/.test(ins.json));
  const rep = applyNotebookJsonEdit(ins.json, { action: 'replace', cell: 2, source: 'a = 2' });
  check('notebook JSON replace: outputs and exec count cleared', /"execution_count": null/.test(rep.json) && /"outputs": \[\]/.test(rep.json) && rep.before === 'a = 1');
  let threw = '';
  try {
    applyNotebookJsonEdit(nb, { action: 'delete', cell: 5 });
  } catch (e) {
    threw = String(e);
  }
  check('notebook JSON: out-of-range cell is refused', /out of range/.test(threw), threw);
  const fresh = applyNotebookJsonEdit(emptyNotebook(), { action: 'insert', cell: 1, source: 'print(1)' });
  check('notebook JSON: a new notebook gets nbformat 4.5 cell ids', fresh.cells === 1 && /"id": "[0-9a-f]{8}"/.test(fresh.json));
  check('notebook_edit args: string cell numbers accepted, bad action refused', typeof parseNotebookEditArgs({ action: 'delete', cell: '3' }) === 'object' && typeof parseNotebookEditArgs({ action: 'nope', cell: 1 }) === 'string');
  const ctx = describeCells([{ kind: 'markdown', source: '# t', outputs: [] }, { kind: 'code', language: 'python', source: 'plot()', executionCount: 2, outputs: ['[image output]'] }], 1);
  check('cell context: header, fenced source, outputs', ctx.includes('### Cell 2 (code, python, exec 2) <- target') && ctx.includes('```python\nplot()\n```') && ctx.includes('Output:\n[image output]'), ctx);

  check('commit diff truncated at 5,000 characters with a note', /diff truncated/.test(truncateDiff('x\n'.repeat(4000))) && truncateDiff('abc') === 'abc');
  check('commit rules: only commit-related lines', commitRules('# Style\nTabs.\n- Use conventional commits.') === '- Use conventional commits.');
  const msgs = commitMessagePrompt('+a', { notes: 'draft', staged: false });
  check('commit prompt: notes and unstaged label', /draft/.test(msgs[1].content) && /nothing is staged/.test(msgs[1].content));
  check('commit message cleaned of think tags and fences', cleanCommitMessage('<think>x</think>\n```text\nfix: a\n```') === 'fix: a');
}

/** The editor methods the CLI serves over ACP (Visual Studio's Complete Here, Edit with LocalPilot, commit message). */
export async function acpEditorSmoke(check: Check): Promise<void> {
  console.log('\n[ACP editor methods: complete / edit / commit message]');
  check('lastLines keeps the last n lines', lastLines('a\nb\nc\nd', 2) === 'c\nd' && lastLines('a', 5) === 'a' && lastLines('a\nb\n', 1) === '');
  check('firstLines keeps the first n lines', firstLines('a\nb\nc', 2) === 'a\nb' && firstLines('a', 3) === 'a');
  const root = nodePath.resolve('/ws');
  check('displayPath: relative inside the folder, the name outside it', displayPath(nodePath.join(root, 'src', 'a.cs'), root) === 'src/a.cs' && displayPath(nodePath.resolve('/elsewhere/b.cs'), root) === 'b.cs' && displayPath(undefined, root) === 'untitled');
  check('untracked files from git status -z', JSON.stringify(untrackedFiles('?? new.txt\0 M old.txt\0?? dir/x.cs\0')) === '["new.txt","dir/x.cs"]');
  const em = inlineEditMessages({ language: 'csharp', file: 'a.cs', before: 'B', after: 'A', target: 'T', instruction: 'do it', rules: 'R', editor: 'Visual Studio' });
  check('inline edit prompt: editor, rules, the tagged parts and the instruction', /inside Visual Studio/.test(em[0].content) && /Project rules:\nR/.test(em[0].content) && em[1].content.includes('<edit>\nT\n</edit>') && em[1].content.endsWith('Instruction: do it'));

  // A provider stub: FIM answers with an echo of the suffix (post-processing must cut it), chat answers with a fenced block.
  const prompts: { prompt: string; suffix?: string }[] = [];
  const model = { id: 'stub/coder', name: 'coder', providerId: 'stub', modelId: 'coder' } as unknown as ModelInfo;
  const provider = {
    id: 'stub',
    complete: async (o: { prompt: string; suffix?: string }) => {
      prompts.push(o);
      return 'value + 1);';
    },
    chat: async function* (o: { messages: { content: string }[] }) {
      const sys = o.messages[0].content;
      yield { type: 'text', text: /commit messages/.test(sys) ? '```\nfeat: add the thing\n```' : '```csharp\nint Add(int a, int b) => a + b;\n```' } as StreamEvent;
      yield { type: 'done', finishReason: 'stop' } as StreamEvent;
    },
  };
  const providers = { route: async () => ({ provider, model }), resolve: async () => ({ provider, model }) } as unknown as ProviderRegistry;
  const methods = editorMethods({ providers, cwd: () => root });
  check('editor methods are ACP extensions (underscore names)', Object.keys(methods).every((m) => m.startsWith('_localpilot/')) && !!methods[ACP_EDITOR.complete] && !!methods[ACP_EDITOR.edit] && !!methods[ACP_EDITOR.commitMessage]);
  const longPrefix = Array.from({ length: 200 }, (_, i) => `line ${i}`).join('\n') + '\n  Foo(';
  const done = (await methods[ACP_EDITOR.complete]({ prefix: longPrefix, suffix: ');\nnext', path: nodePath.join(root, 'p.cs'), language: 'csharp' })) as { text: string; model?: string };
  check('complete: the mid-line answer stops before the text after the cursor', done.text === 'value + 1' && done.model === 'stub/coder', done);
  check('complete: header with the relative path, prefix cut to 120 lines', prompts[0]?.prompt.startsWith('// File: p.cs (csharp)\n') && prompts[0].prompt.split('\n').length === 121 && prompts[0].suffix === ');\nnext', prompts[0]);
  let refused = '';
  try {
    await methods[ACP_EDITOR.complete]({});
  } catch (e) {
    refused = `${(e as { code?: number }).code} ${String(e)}`;
  }
  check('complete without a prefix is invalid params', /^-32602 .*prefix/.test(refused), refused);
  const edited = (await methods[ACP_EDITOR.edit]({ target: 'int Add(int a, int b) { return a - b; }', instruction: 'fix the bug', language: 'csharp', path: 'p.cs', editor: 'Visual Studio' })) as { code: string };
  check('edit: the fenced block of the reply', edited.code === 'int Add(int a, int b) => a + b;', edited);
  let noInstruction = '';
  try {
    await methods[ACP_EDITOR.edit]({ target: 'x', instruction: ' ' });
  } catch (e) {
    noInstruction = String(e);
  }
  check('edit without an instruction is refused', /instruction is required/.test(noInstruction), noInstruction);

  // A throwaway repository: an unstaged change and an untracked file, then nothing.
  const repo = nodeFs.mkdtempSync(nodePath.join(nodeOs.tmpdir(), 'lp-acp-commit-'));
  const git = (...a: string[]) => cp.execFileSync('git', a, { cwd: repo, stdio: 'pipe' });
  try {
    git('init', '-q');
    git('config', 'user.email', 'smoke@example.invalid');
    git('config', 'user.name', 'smoke');
    nodeFs.writeFileSync(nodePath.join(repo, 'a.txt'), 'one\n');
    git('add', 'a.txt');
    git('commit', '-q', '-m', 'init');
    nodeFs.writeFileSync(nodePath.join(repo, 'a.txt'), 'two\n');
    nodeFs.writeFileSync(nodePath.join(repo, 'new.txt'), 'n\n');
    const msg = (await methods[ACP_EDITOR.commitMessage]({ cwd: repo })) as { message: string; staged: boolean; empty?: boolean };
    check('commit message: cleaned reply for the unstaged changes', msg.message === 'feat: add the thing' && msg.staged === false && !msg.empty, msg);
    git('add', '-A');
    git('commit', '-q', '-m', 'second');
    const none = (await methods[ACP_EDITOR.commitMessage]({ cwd: repo })) as { empty?: boolean };
    check('commit message: nothing to describe in a clean tree', none.empty === true, none);
  } finally {
    nodeFs.rmSync(repo, { recursive: true, force: true });
  }
  let notRepo = '';
  try {
    await methods[ACP_EDITOR.commitMessage]({ cwd: nodeOs.tmpdir() });
  } catch (e) {
    notRepo = String(e);
  }
  check('commit message outside a repository says so', /not in a Git repository/.test(notRepo), notRepo);
}
