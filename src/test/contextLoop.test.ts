import * as assert from 'assert';
import * as fs from 'fs';
import * as path from 'path';
import * as vscode from 'vscode';
import { AgentRunner } from '../agent/agentLoop';
import { SkillManager } from '../agent/skills';
import { tokenCalibration } from '../context/contextManager';
import { WorkspaceContext } from '../context/workspaceContext';
import { HttpError } from '../providers/http';
import { ProviderRegistry } from '../providers/registry';
import { restoreOriginals } from '../sessions/transcriptArchive';
import { readFileTool } from '../tools/fs';
import { ToolRegistry } from '../tools/registry';
import { AgentEvent, ChatMessage, ChatRequestOptions, LLMProvider, ModelInfo, Session, StreamEvent, Tool } from '../types';

// Context management through the real agent loop, with a scripted provider: compaction mid-run, overflow recovery,
// a smaller model, the cloud window, the transcript archive, the turn context, re-read dedupe and silent truncation.

const log = vscode.window.createOutputChannel('LocalPilot context loop test', { log: true });
let seq = 0;
const mkModel = (o: Partial<ModelInfo> = {}): ModelInfo => {
  const id = `ctxloop${++seq}`;
  return { id: `fake/${id}`, providerId: 'fake', modelId: id, name: id, contextWindow: 16384, maxOutputTokens: 4096, supportsTools: true, supportsVision: false, ...o };
};

const SUMMARISER = /^You are compressing/;
const isSummary = (o: ChatRequestOptions) => SUMMARISER.test(String(o.messages[0]?.content ?? ''));

type Script = (opts: ChatRequestOptions, call: number) => AsyncIterable<StreamEvent>;

function provider(script: Script, type: LLMProvider['type'] = 'openai'): LLMProvider & { calls: ChatRequestOptions[] } {
  const calls: ChatRequestOptions[] = [];
  return {
    calls,
    id: 'fake',
    type,
    displayName: 'Fake',
    baseUrl: 'http://127.0.0.1:9',
    listModels: async () => [],
    complete: async () => '',
    healthCheck: async () => true,
    chat(opts: ChatRequestOptions) {
      calls.push({ ...opts, messages: opts.messages.map((m) => ({ ...m })) });
      if (isSummary(opts)) {
        return (async function* (): AsyncIterable<StreamEvent> {
          yield { type: 'text', text: '## Task & goals\n- summarised for the test' };
          yield { type: 'done', finishReason: 'stop' };
        })();
      }
      return script(opts, calls.filter((c) => !isSummary(c)).length);
    },
  };
}

function newSession(messages: ChatMessage[] = [], extra: Partial<Session> = {}): Session {
  const now = Date.now();
  return { id: `cl-${now.toString(36)}-${Math.random().toString(36).slice(2, 6)}`, title: 'test', createdAt: now, updatedAt: now, model: 'fake/x', mode: 'agent', messageCount: 0, messages, contextTokens: 0, compactions: 0, attachments: [], todos: [], workingSet: [], ...extra };
}

interface Harness {
  runner: AgentRunner;
  archived: ChatMessage[];
  turn(session: Session, text: string, opts?: { scratch?: boolean }): Promise<{ events: AgentEvent[]; error?: unknown }>;
  dispose(): void;
}

function harness(p: LLMProvider, model: ModelInfo, tools: Tool[] = []): Harness {
  const registry = new ToolRegistry();
  registry.registerAll(tools);
  const providers = new ProviderRegistry(log);
  Object.assign(providers, { route: async () => ({ provider: p, model }), residentModels: async () => new Set<string>(), markUnresponsive: () => undefined });
  const runner = new AgentRunner(providers, registry, new SkillManager(log), new WorkspaceContext(log), log);
  const archived: ChatMessage[] = [];
  let next = 0;
  // A transcript archive like the SessionStore's: numbers each message and keeps the original.
  runner.archive = {
    archive(_id, messages) {
      for (const m of messages) {
        m.meta = { ...m.meta, archived: next++ };
        archived.push(structuredClone(m));
      }
    },
  };
  return {
    runner,
    archived,
    async turn(session, text, opts = {}) {
      const events: AgentEvent[] = [];
      let error: unknown;
      try {
        await runner.run({ session, userMessage: { role: 'user', content: text }, emit: (e) => events.push(e), signal: new AbortController().signal, requestApproval: async () => true, unattended: true, scratch: opts.scratch ?? true });
      } catch (e) {
        error = e;
      }
      return { events, error };
    },
    dispose() {
      providers.dispose();
      registry.dispose();
    },
  };
}

const done = async function* (text = 'Done.'): AsyncIterable<StreamEvent> {
  yield { type: 'text', text };
  yield { type: 'done', finishReason: 'stop' };
};

/** One earlier turn with a tool output of `chars` characters. */
function oldTurn(i: number, chars: number): ChatMessage[] {
  return [
    { role: 'user', content: `old request ${i}` },
    { role: 'assistant', content: '', toolCalls: [{ id: `old${i}`, name: 'big', arguments: JSON.stringify({ n: i }) }] },
    { role: 'tool', toolCallId: `old${i}`, toolName: 'big', content: `output ${i}\n${'o'.repeat(chars)}` },
    { role: 'assistant', content: `done with ${i}` },
  ];
}

const bigTool = (chars: number): Tool => ({ readOnly: true, parallelSafe: false, definition: { name: 'big', description: 'returns a lot', parameters: { type: 'object', properties: { n: { type: 'number' } } } }, execute: async (a) => ({ content: `big ${String(a.n)}\n${'R'.repeat(chars)}` }) });

suite('Context management in the agent loop', function () {
  this.timeout(120_000);
  const cfg = () => vscode.workspace.getConfiguration('localpilot');
  let prevHealing: unknown;
  suiteSetup(async () => {
    prevHealing = cfg().inspect('healing.enabled')?.globalValue;
    await cfg().update('healing.enabled', false, vscode.ConfigurationTarget.Global);
  });
  suiteTeardown(async () => {
    await cfg().update('healing.enabled', prevHealing, vscode.ConfigurationTarget.Global);
  });

  test('a cloud model gets its native window; localpilot.contextWindow limits only local models', async () => {
    const cloud = mkModel({ contextWindow: 200_000, remote: true });
    const local = mkModel({ contextWindow: 131_072 });
    for (const [model, want] of [[cloud, 200_000], [local, 32_768]] as const) {
      const p = provider(() => done());
      const h = harness(p, model);
      try {
        const { error } = await h.turn(newSession(), 'hello');
        assert.strictEqual(error, undefined, String(error));
        assert.strictEqual(p.calls[0].contextWindow, want, `${model.remote ? 'cloud' : 'local'} window`);
      } finally {
        h.dispose();
      }
    }
  });

  test('the conversation is compacted mid-run when it outgrows the window, and the run goes on', async () => {
    const model = mkModel({ contextWindow: 16384 });
    const p = provider(async function* (_o, call) {
      if (call <= 14) {
        // Long replies are never pruned: only a summary makes room.
        yield { type: 'text', text: `Step ${call}: ${'thinking out loud '.repeat(120)}` };
        yield { type: 'tool_call', call: { id: `c${call}`, name: 'big', arguments: JSON.stringify({ n: call }) } };
        yield { type: 'done', finishReason: 'tool_calls' };
        return;
      }
      yield* done('All steps done.');
    });
    const h = harness(p, model, [bigTool(1500)]);
    const session = newSession();
    try {
      const { events, error } = await h.turn(session, 'Run the big tool many times.');
      assert.strictEqual(error, undefined, String(error));
      assert.ok(events.some((e) => e.type === 'compaction'), 'a compaction happened during the run');
      assert.ok(p.calls.some(isSummary), 'the model was asked for a summary');
      assert.ok(session.messages.some((m) => m.meta?.summary), 'the summary stands in for the older part');
      assert.strictEqual(session.messages[session.messages.length - 1].content, 'All steps done.');
      assert.ok(h.archived.length > 0, 'the compacted messages were archived');
    } finally {
      h.dispose();
    }
  });

  test('prune-only: stubbed tool outputs are archived first, and the archive brings them back', async () => {
    const model = mkModel({ contextWindow: 32768 });
    const history = Array.from({ length: 10 }, (_, i) => oldTurn(i, 7000)).flat();
    const p = provider(() => done());
    const h = harness(p, model);
    const session = newSession(history);
    try {
      const { events, error } = await h.turn(session, 'next');
      assert.strictEqual(error, undefined, String(error));
      assert.ok(!events.some((e) => e.type === 'compaction'), 'pruning alone was enough');
      const stubs = session.messages.filter((m) => m.role === 'tool' && m.meta?.pruned);
      assert.ok(stubs.length > 0, 'old tool outputs were stubbed');
      assert.ok(stubs.every((m) => m.meta?.archived !== undefined), 'each stub carries its archive number');
      const original = h.archived.find((m) => m.toolCallId === stubs[0].toolCallId);
      assert.ok(original && original.content.length > 7000, 'the archive holds the full output');
      const records = h.archived.map((message) => ({ seq: message.meta!.archived!, compaction: 0, at: 0, message }));
      const restored = restoreOriginals(session.messages, records);
      assert.ok(restored.filter((m) => m.role === 'tool').every((m) => m.content.length > 7000), 'rewind/export restore every full output');
    } finally {
      h.dispose();
    }
  });

  test('overflow: the server refuses the prompt → older outputs pruned, the unseen results clamped (not stubbed), retried', async () => {
    const model = mkModel({ contextWindow: 16384 });
    const p = provider(async function* (_o, call) {
      if (call === 1) {
        yield { type: 'tool_call', call: { id: 'fresh', name: 'big', arguments: '{"n":1}' } };
        yield { type: 'done', finishReason: 'tool_calls' };
        return;
      }
      if (call === 2) {
        throw new HttpError(400, '{"error":"maximum context length exceeded"}', 'http://127.0.0.1:9/v1/chat/completions');
      }
      yield* done('Recovered.');
    });
    const h = harness(p, model, [bigTool(12_000)]);
    const session = newSession(oldTurn(0, 3000));
    try {
      const { error } = await h.turn(session, 'go');
      assert.strictEqual(error, undefined, String(error));
      const retry = p.calls.filter((c) => !isSummary(c))[2];
      assert.ok(retry, 'the request was sent again');
      const fresh = retry.messages.find((m) => m.role === 'tool' && m.toolCallId === 'fresh');
      assert.ok(fresh && !/pruned to save context/.test(fresh.content), 'the result the model has not seen is not a stub');
      assert.match(fresh!.content, /big 1\nRRRR/, 'its start is kept');
      const old = session.messages.find((m) => m.role === 'tool' && m.toolCallId === 'old0');
      assert.ok(!old || /pruned to save context/.test(old.content) || session.messages.some((m) => m.meta?.summary), 'the older output was pruned or summarised');
      assert.ok(h.archived.some((m) => m.toolCallId === 'old0' && m.content.length > 3000), 'its original was archived');
      assert.strictEqual(session.messages[session.messages.length - 1].content, 'Recovered.');
    } finally {
      h.dispose();
    }
  });

  test('switching to a model with a smaller window compacts before the first request', async () => {
    const model = mkModel({ contextWindow: 8192 });
    const history: ChatMessage[] = [];
    for (let i = 0; i < 16; i++) {
      history.push({ role: 'user', content: `question ${i}: ${'details '.repeat(150)}` }, { role: 'assistant', content: `answer ${i}: ${'explanation '.repeat(150)}` });
    }
    const p = provider(() => done());
    const h = harness(p, model);
    const session = newSession(history);
    try {
      const { events, error } = await h.turn(session, 'continue on the small model');
      assert.strictEqual(error, undefined, String(error));
      assert.ok(isSummary(p.calls[0]), 'the first call is the summary');
      assert.ok(events.some((e) => e.type === 'compaction'));
      const main = p.calls.find((c) => !isSummary(c))!;
      assert.ok(main.messages.length < history.length, 'the request carries the summary, not the whole history');
      assert.strictEqual(main.contextWindow, 8192);
    } finally {
      h.dispose();
    }
  });

  test('the turn context travels with its user message: earlier turns are re-sent byte-identical', async () => {
    const model = mkModel({ contextWindow: 32768 });
    const p = provider(() => done());
    const h = harness(p, model);
    const session = newSession([], { workingSet: ['src/a.ts'] });
    try {
      assert.strictEqual((await h.turn(session, 'first question')).error, undefined);
      session.workingSet = ['src/a.ts', 'src/b.ts'];
      session.todos = [{ id: '1', title: 'do the thing', status: 'in_progress' }];
      assert.strictEqual((await h.turn(session, 'second question')).error, undefined);
      const [one, two] = p.calls;
      const firstThen = one.messages.find((m) => m.role === 'user' && m.content.endsWith('first question'))!;
      const firstNow = two.messages.find((m) => m.role === 'user' && m.content.endsWith('first question'))!;
      assert.ok(firstThen.content.includes('<turn-context>') && firstThen.content.includes('src/a.ts'), 'the first turn had its context');
      assert.strictEqual(firstNow.content, firstThen.content, 'byte-identical on the next turn');
      assert.strictEqual(two.messages[0].content, one.messages[0].content, 'the system prompt is unchanged');
      const secondNow = two.messages.find((m) => m.role === 'user' && m.content.endsWith('second question'))!;
      assert.ok(secondNow.content.includes('src/b.ts') && secondNow.content.includes('do the thing'), 'the new turn has the new context');
      // Assistant replies are not touched either: the prefix up to the new message is the same bytes.
      assert.deepStrictEqual(two.messages.slice(0, one.messages.length).map((m) => m.content), [...one.messages.map((m) => m.content)].slice(0, one.messages.length));
    } finally {
      h.dispose();
    }
  });

  test('re-reading an unchanged file returns a short note; a re-read after a change stubs the older copy', async () => {
    const root = vscode.workspace.workspaceFolders![0].uri.fsPath;
    const name = `reread-${Date.now()}.txt`;
    const file = path.join(root, name);
    fs.writeFileSync(file, Array.from({ length: 120 }, (_, i) => `line ${i + 1} of the file`).join('\n'));
    const model = mkModel({ contextWindow: 32768 });
    const p = provider(async function* (_o, call) {
      if (call <= 3) {
        if (call === 3) {
          // Changed the way an edit tool changes it: through the open document, then saved.
          const doc = await vscode.workspace.openTextDocument(vscode.Uri.file(file));
          const edit = new vscode.WorkspaceEdit();
          edit.replace(doc.uri, new vscode.Range(0, 0, doc.lineCount, 0), Array.from({ length: 120 }, (_, i) => `changed line ${i + 1}`).join('\n'));
          await vscode.workspace.applyEdit(edit);
          await new Promise((r) => setTimeout(r, 20));
          await doc.save();
        }
        yield { type: 'tool_call', call: { id: `r${call}`, name: 'read_file', arguments: JSON.stringify({ path: name }) } };
        yield { type: 'done', finishReason: 'tool_calls' };
        return;
      }
      yield* done();
    });
    const h = harness(p, model, [readFileTool]);
    const session = newSession();
    try {
      const { error } = await h.turn(session, `read ${name} a few times`);
      assert.strictEqual(error, undefined, String(error));
      const result = (id: string) => session.messages.find((m) => m.role === 'tool' && m.toolCallId === id)!;
      assert.match(result('r2').content, /unchanged since your read at step 1/, result('r2').content.slice(0, 200));
      assert.match(result('r3').content, /changed line 1/, 'the changed file is read in full');
      assert.match(result('r1').content, /superseded/, 'the older copy is stubbed');
      assert.ok(h.archived.some((m) => m.toolCallId === 'r1' && /line 1 of the file/.test(m.content)), 'its original is archived');
    } finally {
      h.dispose();
      fs.rmSync(file, { force: true });
    }
  });

  test('Ollama truncation: a prompt count at the window is treated as an overflow — compacted, retried once, calibration raised', async () => {
    const model = mkModel({ contextWindow: 16384 });
    const history = Array.from({ length: 6 }, (_, i) => oldTurn(i, 200)).flat();
    const p = provider(async function* (_o, call) {
      if (call === 1) {
        yield { type: 'text', text: 'An answer from a truncated prompt.' };
        yield { type: 'usage', promptTokens: 16_200, completionTokens: 10 };
        yield { type: 'done', finishReason: 'stop' };
        return;
      }
      yield { type: 'text', text: 'The real answer.' };
      yield { type: 'usage', promptTokens: 3000, completionTokens: 5 };
      yield { type: 'done', finishReason: 'stop' };
    }, 'ollama');
    const h = harness(p, model);
    const session = newSession(history);
    const before = tokenCalibration.scale(model.id);
    try {
      const { events, error } = await h.turn(session, 'answer please');
      assert.strictEqual(error, undefined, String(error));
      assert.ok(events.some((e) => e.type === 'nudge' && (e.payload as { reason?: string }).reason === 'truncated'), 'the chat is told');
      assert.ok(tokenCalibration.scale(model.id) > before, 'estimates for the model were raised');
      assert.strictEqual(p.calls.filter((c) => !isSummary(c)).length, 2, `asked once more, not again and again: ${JSON.stringify(p.calls.map((c) => (isSummary(c) ? 'summary' : c.messages.length)))} ${JSON.stringify(events.filter((e) => e.type === 'compaction' || e.type === 'nudge' || e.type === 'error').map((e) => e.type))}`);
      const answers = session.messages.filter((m) => m.role === 'assistant' && /answer/i.test(m.content));
      assert.strictEqual(answers[answers.length - 1].content, 'The real answer.');
      assert.ok(!session.messages.some((m) => m.content === 'An answer from a truncated prompt.'), 'the truncated answer is dropped');
    } finally {
      h.dispose();
    }
  });
});
