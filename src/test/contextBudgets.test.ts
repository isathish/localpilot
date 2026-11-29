import * as assert from 'assert';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import * as vscode from 'vscode';
import { clampReport, reportShare } from '../agent/subagents';
import { imageKindFor, InstructionScout, outputTokensFor, supersededReads, withInstructionBudget } from '../agent/contextSupport';
import { attachmentBudgetChars, budgetAttachments, trimmedNotice } from '../context/attachmentBudget';
import { ContextManager, effectiveContextWindow, recentlyReadFiles, requestOutputTokens, stepToolCap, summaryLimits, TokenCalibration, toolOutputCap, toolSchemaTokens } from '../context/contextManager';
import { formatBreakdown } from '../context/contextBreakdown';
import { instructionChars, subfolderInstructionFiles } from '../context/instructions';
import { ReadTracker } from '../context/readTracker';
import { estimateImageTokens, estimateMessageTokens, estimateToolsTokens } from '../context/tokenizer';
import { WorkspaceContext } from '../context/workspaceContext';
import { SessionStore } from '../sessions/sessionStore';
import { archiveReplaced, fullTranscript } from '../sessions/transcriptArchive';
import { ChatMessage, LLMProvider, ModelInfo, StreamEvent } from '../types';

const log = vscode.window.createOutputChannel('LocalPilot context budgets test', { log: true });
const model: ModelInfo = { id: 'p/m', providerId: 'p', modelId: 'm', name: 'm', contextWindow: 32768, maxOutputTokens: 8192, supportsTools: true, supportsVision: false };

function summariser(reply = '## Task & goals\n- s'): LLMProvider & { prompts: string[]; maxTokens: number[] } {
  const p = {
    id: 'p', type: 'ollama' as const, displayName: 'p', baseUrl: 'http://x', prompts: [] as string[], maxTokens: [] as number[],
    listModels: async () => [], complete: async () => '', healthCheck: async () => true,
    async *chat(o: { messages: ChatMessage[]; maxTokens?: number }): AsyncIterable<StreamEvent> {
      p.prompts.push(o.messages.map((m) => m.content).join('\n---\n'));
      p.maxTokens.push(o.maxTokens ?? 0);
      yield { type: 'text', text: reply };
    },
  };
  return p;
}

/** A PNG header of the given size (enough for the dimension reader). */
function png(w: number, h: number): string {
  const b = Buffer.alloc(33);
  Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]).copy(b, 0);
  b.writeUInt32BE(13, 8);
  b.write('IHDR', 12, 'latin1');
  b.writeUInt32BE(w, 16);
  b.writeUInt32BE(h, 20);
  return b.toString('base64');
}

suite('Context budgets', () => {
  test('window: cloud models get their native window, local ones the setting (item 1)', () => {
    assert.strictEqual(effectiveContextWindow({ contextWindow: 200_000, remote: true }, 32768), 200_000);
    assert.strictEqual(effectiveContextWindow({ contextWindow: 200_000 }, 32768), 32768);
    assert.strictEqual(effectiveContextWindow({ contextWindow: 0, remote: true }, 32768), 32768, 'unknown cloud window: 32k');
  });

  test('tool output cap: the setting, at most ~20% of the window; a step splits what is left (item 2)', () => {
    assert.strictEqual(toolOutputCap(24_000, 200_000), 24_000);
    assert.strictEqual(toolOutputCap(24_000, 8192), Math.floor(8192 * 0.2 * 4));
    assert.strictEqual(toolOutputCap(24_000, 2000), 2000, 'never below the floor');
    assert.strictEqual(toolOutputCap(100, 0), 100, 'a smaller setting is honoured');
    assert.strictEqual(stepToolCap(20_000, 8, 10_000), 5000, 'eight reads share 40k characters');
    assert.strictEqual(stepToolCap(20_000, 1, 100_000), 20_000);
    assert.strictEqual(stepToolCap(20_000, 4, -50), 2000, 'a full window still leaves the floor');
    assert.strictEqual(stepToolCap(20_000, 4), 20_000);
    const cm = new ContextManager({ compactionThreshold: 0.75, maxToolOutputChars: 24_000, window: () => 8192 });
    assert.strictEqual(cm.toolOutputCap, 6553);
    assert.ok(cm.clampToolOutput('x'.repeat(20_000)).length < 7000);
  });

  test('overflow pruning protects the results the model has not seen: clamped, not stubbed (item 4)', () => {
    const cm = new ContextManager({ compactionThreshold: 0.75, maxToolOutputChars: 24_000, window: () => 8192 });
    const h: ChatMessage[] = [
      { role: 'user', content: 'q' },
      { role: 'assistant', content: '', toolCalls: [{ id: 'a', name: 'read_file', arguments: '{"path":"a"}' }] },
      { role: 'tool', toolCallId: 'a', content: 'A'.repeat(5000) },
      { role: 'assistant', content: '', toolCalls: [{ id: 'b', name: 'read_file', arguments: '{"path":"b"}' }, { id: 'c', name: 'read_file', arguments: '{"path":"c"}' }] },
      { role: 'tool', toolCallId: 'b', content: 'B'.repeat(9000) },
      { role: 'tool', toolCallId: 'c', content: 'C'.repeat(500) },
    ];
    const { messages, saved } = cm.pruneForOverflow(h);
    assert.ok(saved > 0);
    assert.match(messages[2].content, /pruned to save context/, 'the seen output is stubbed');
    assert.ok(messages[4].content.startsWith('BBBB') && messages[4].content.length < 9000 && !/pruned to save/.test(messages[4].content), 'the unseen one is clamped');
    assert.strictEqual(messages[5].content, h[5].content, 'a small unseen one is kept');
  });

  test('truncation: a count at the window, or far below a full-window estimate, is detected; raise() lifts the scale (item 5)', () => {
    const cal = new TokenCalibration();
    assert.ok(cal.truncated('m', 10_000, 7_900, 8192), '≥95% of the window');
    assert.ok(!cal.truncated('m', 5_000, 5_200, 8192), 'a normal count');
    assert.ok(cal.truncated('m', 12_000, 6_000, 8192), 'estimate over the window, count far below');
    assert.ok(!cal.truncated('m', 12_000, 6_000, undefined));
    const s = cal.raise('m', 6000, 8192);
    assert.ok(s >= (8192 * 1.1) / 6000 - 1e-9 && cal.scale('m') === s);
    assert.ok(cal.raise('m', 100_000, 8192) >= s, 'never lowered');
  });

  test('output reservation equals the max_tokens sent (item 15)', () => {
    assert.strictEqual(requestOutputTokens({ configured: 4096, window: 8192 }), 2048, 'a quarter of a small window');
    assert.strictEqual(requestOutputTokens({ configured: 4096, window: 200_000, providerType: 'anthropic', think: 'high', style: 'adaptive', modelMax: 64_000 }), 16_000);
    assert.strictEqual(requestOutputTokens({ configured: 4096, window: 200_000, providerType: 'anthropic', think: false, style: 'adaptive' }), 4096);
    const claude: ModelInfo = { ...model, modelId: 'claude-sonnet-4-5', contextWindow: 200_000, maxOutputTokens: 64_000, remote: true };
    assert.ok(outputTokensFor({ configured: 4096, model: claude, providerType: 'anthropic', think: 'medium' }) > 4096, 'budget-style thinking needs budget + answer room');
    const cm = new ContextManager({ compactionThreshold: 0.75, maxToolOutputChars: 1000 });
    assert.strictEqual(cm.budget({ ...model, contextWindow: 8192 }, 's', [], [], requestOutputTokens({ configured: 4096, window: 8192 })).reservedForOutput, 2048);
  });

  test('images are counted by provider and size (item 16)', () => {
    assert.strictEqual(estimateImageTokens(png(1000, 1000), 'default'), 768);
    assert.strictEqual(estimateImageTokens(png(1000, 1000), 'anthropic'), Math.ceil((1000 * 1000) / 750));
    assert.strictEqual(estimateImageTokens(png(4000, 4000), 'anthropic'), 1600, 'capped');
    assert.strictEqual(estimateImageTokens(png(1024, 1024), 'openai'), 85 + 170 * 4, '768×768 → 4 tiles');
    assert.strictEqual(estimateImageTokens('not an image', 'anthropic'), 768, 'unknown size → default');
    const m: ChatMessage = { role: 'user', content: 'see', images: [png(300, 300)] };
    assert.ok(estimateMessageTokens(m, 'anthropic') < estimateMessageTokens(m, 'default'), 'a small image is cheap on Claude');
    assert.strictEqual(imageKindFor('anthropic', { modelId: 'claude-x' }), 'anthropic');
    assert.strictEqual(imageKindFor('openai', { modelId: 'gpt-4o', remote: true }), 'openai');
    assert.strictEqual(imageKindFor('ollama', { modelId: 'gemma3' }), 'default');
  });

  test('tool schema tokens are exposed for the budget (item 14)', () => {
    const tools = [{ name: 'a', description: 'x'.repeat(400), parameters: { type: 'object' as const, properties: {} } }];
    assert.strictEqual(toolSchemaTokens(tools), estimateToolsTokens(tools));
    assert.strictEqual(toolSchemaTokens(tools, 2), Math.ceil(estimateToolsTokens(tools) * 2));
  });

  test('turn context stored with a message counts in its estimate (item 7)', () => {
    const plain: ChatMessage = { role: 'user', content: 'hello' };
    const withCtx: ChatMessage = { role: 'user', content: 'hello', meta: { turnContext: '<turn-context>\n# Working set\nsrc/a.ts\n</turn-context>' } };
    assert.ok(estimateMessageTokens(withCtx) > estimateMessageTokens(plain));
  });

  test('/compact focus reaches the summariser; limits scale with the window; files and checklist re-attached (items 12, 13)', async () => {
    const big: ModelInfo = { ...model, contextWindow: 200_000 };
    assert.ok(summaryLimits(200_000).messageChars > summaryLimits(8192).messageChars && summaryLimits(8192).messageChars === 4000);
    assert.ok(summaryLimits(200_000).maxTokens > 1500 && summaryLimits(8192).maxTokens === 1500);
    const reads: string[] = [];
    const cm = new ContextManager({ compactionThreshold: 0.75, maxToolOutputChars: 24_000, reattach: { readFile: async (p) => (reads.push(p), p === 'src/a.ts' ? 'export const a = 1;\n' : undefined), todos: () => [{ id: '1', title: 'finish a', status: 'in_progress' }] } });
    const h: ChatMessage[] = [];
    for (let i = 0; i < 6; i++) {
      h.push({ role: 'user', content: `q${i} ${'w'.repeat(6000)}` }, { role: 'assistant', content: '', toolCalls: [{ id: `c${i}`, name: 'read_file', arguments: JSON.stringify({ path: i === 0 ? 'src/a.ts' : `src/gone${i}.ts`, note: 'n'.repeat(1000) }) }] }, { role: 'tool', toolCallId: `c${i}`, content: 'x' }, { role: 'assistant', content: `a${i}` });
    }
    const p = summariser();
    const res = await cm.compact(h, p, big, undefined, 4, false, { focus: 'the database migration' });
    assert.ok(res.removed > 0);
    assert.match(p.prompts[0], /focus on: the database migration/);
    assert.ok(p.prompts[0].includes('w'.repeat(5000)), 'a 200k window shows the summariser more than 4,000 characters of a message');
    assert.ok(p.prompts[0].includes('n'.repeat(900)), 'and more than 300 characters of tool arguments');
    assert.ok(p.maxTokens[0] > 1500);
    const re = res.messages[1];
    assert.ok(re.meta?.reattached && re.meta.hidden, 'a hidden re-attachment follows the summary');
    assert.match(re.content, /<file path="src\/a.ts">\nexport const a = 1;/);
    assert.match(re.content, /<checklist>[\s\S]*finish a/);
    assert.deepStrictEqual(recentlyReadFiles([re]), ['src/a.ts'], 'a later compaction still knows the file');
  });

  test('attachments share ~40% of the window; the largest are trimmed first, with a note (item 10)', () => {
    const block = (p: string, n: number) => `<attachment path="${p}">\n${'x'.repeat(n)}\n</attachment>`;
    const blocks = [block('small.ts', 1000), block('big.ts', 60_000), undefined, block('mid.ts', 20_000)];
    const max = 30_000;
    const r = budgetAttachments(blocks, max);
    const total = r.blocks.reduce((n, b) => n + (b?.length ?? 0), 0);
    assert.ok(total <= max + 1000, `${total} fits ${max}`);
    assert.strictEqual(r.blocks[0], blocks[0], 'the small one stays whole');
    assert.strictEqual(r.blocks[2], undefined);
    assert.deepStrictEqual(r.trimmed.map((t) => t.label).sort(), ['big.ts', 'mid.ts']);
    assert.match(r.blocks[1]!, /^<attachment path="big.ts">\n/);
    assert.match(r.blocks[1]!, /attachment trimmed to fit the context window[\s\S]*<\/attachment>$/);
    assert.match(trimmedNotice(r.trimmed, 32768), /big\.ts/);
    assert.strictEqual(budgetAttachments(blocks, 1_000_000).trimmed.length, 0);
    assert.strictEqual(attachmentBudgetChars(32768), Math.floor(32768 * 0.4 * 4));
  });

  test('parallel subagent reports each get an equal share (item 11)', () => {
    const reports = ['A', 'B', 'C', 'D'].map((x) => `${x}-start ${x.repeat(20_000)} ${x}-end`);
    const share = reportShare({ maxOutputChars: 24_000 }, reports.length);
    const joined = reports.map((r) => clampReport(r, share)).join('\n\n');
    assert.ok(joined.length <= 24_000, `${joined.length}`);
    for (const x of ['A', 'B', 'C', 'D']) {
      assert.ok(joined.includes(`${x}-start`) && joined.includes(`${x}-end`), `task ${x} keeps its start and end`);
    }
  });

  test('read history: a repeat read of an unchanged visible range gets a note; a changed file marks older copies stale (item 8)', () => {
    const visible = new Set(['c1']);
    const t = new ReadTracker((id) => visible.has(id));
    t.step = 1;
    t.record('/w/a.ts', undefined, undefined, 'm1', 'c1', 1);
    assert.match(t.unchanged('/w/a.ts', undefined, undefined, 'm1', 'a.ts') ?? '', /unchanged since your read at step 1/);
    assert.strictEqual(t.unchanged('/w/a.ts', 1, 10, 'm1', 'a.ts'), undefined, 'another range is read');
    assert.strictEqual(t.unchanged('/w/a.ts', undefined, undefined, 'm2', 'a.ts'), undefined, 'a changed file is read');
    visible.delete('c1');
    assert.strictEqual(t.unchanged('/w/a.ts', undefined, undefined, 'm1', 'a.ts'), undefined, 'the earlier result was pruned: read again');
    t.step = 4;
    t.record('/w/a.ts', undefined, undefined, 'm2', 'c4', 1);
    assert.deepStrictEqual(t.takeStale(), [{ callId: 'c1', file: '/w/a.ts', step: 4 }]);
    assert.deepStrictEqual(t.takeStale(), []);
    const h: ChatMessage[] = [{ role: 'tool', toolCallId: 'c1', content: 'x'.repeat(1000) }, { role: 'tool', toolCallId: 'c4', content: 'y'.repeat(1000) }];
    const out = supersededReads(h, [{ callId: 'c1', file: '/w/a.ts', step: 4 }]);
    assert.match(out[0].content, /superseded: a\.ts changed and was read again at step 4/);
    assert.strictEqual(out[1], h[1]);
  });

  test('instructions: budget scales with the window; subfolder AGENTS.md/CLAUDE.md found once; injected as a hidden note (item 9)', async () => {
    assert.strictEqual(instructionChars(32768), 12_000);
    assert.strictEqual(instructionChars(400_000), 80_000);
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'lp-subrules-'));
    try {
      fs.mkdirSync(path.join(root, 'pkg', 'api', 'src'), { recursive: true });
      fs.writeFileSync(path.join(root, 'AGENTS.md'), 'root rules');
      fs.writeFileSync(path.join(root, 'pkg', 'AGENTS.md'), 'pkg rules');
      fs.writeFileSync(path.join(root, 'pkg', 'api', 'CLAUDE.md'), 'api rules');
      fs.writeFileSync(path.join(root, 'pkg', 'api', 'src', 'x.ts'), 'x');
      const found = await subfolderInstructionFiles(root, 'pkg/api/src/x.ts', new Set());
      assert.deepStrictEqual(found.map((f) => path.relative(root, f).replace(/\\/g, '/')), ['pkg/AGENTS.md', 'pkg/api/CLAUDE.md'], 'farthest first, root excluded');
      assert.deepStrictEqual(await subfolderInstructionFiles(root, '../outside.ts', new Set()), []);
      const scout = new InstructionScout(root, { conditionalRulesFor: () => [] }, 10_000);
      const note = await scout.noteFor([{ id: '1', name: 'read_file', arguments: JSON.stringify({ path: 'pkg/api/src/x.ts' }) }]);
      assert.ok(note && note.message.meta?.hidden && note.message.role === 'user');
      assert.match(note!.message.content, /<instructions source="pkg\/AGENTS.md">\npkg rules/);
      assert.match(note!.message.content, /api rules/);
      assert.ok(!/root rules/.test(note!.message.content), 'the root file is already in the system prompt');
      assert.strictEqual(await scout.noteFor([{ id: '2', name: 'edit_file', arguments: JSON.stringify({ path: 'pkg/api/src/x.ts' }) }]), undefined, 'once per chat');
    } finally {
      fs.rmSync(root, { recursive: true, force: true });
    }
    const ws = new WorkspaceContext(log);
    try {
      const asked: (number | undefined)[] = [];
      const real = ws.loadInstructions.bind(ws);
      (ws as unknown as { loadInstructions: (m?: number, p?: readonly string[]) => Promise<string> }).loadInstructions = (m, p) => (asked.push(m), real(m, p));
      await withInstructionBudget(ws, 40_000).loadInstructions(undefined, []);
      assert.deepStrictEqual(asked, [40_000], 'the prompt builder\'s default is replaced by the window-scaled budget');
      assert.strictEqual(withInstructionBudget(ws, 1).root, ws.root, 'everything else is the workspace itself');
    } finally {
      ws.dispose();
    }
  });

  test('archive after a prune-only pass: rewind and export bring the full outputs back (item 3)', async () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'lp-prunearchive-'));
    const store = new SessionStore({ storageUri: vscode.Uri.file(dir) } as vscode.ExtensionContext, log);
    await store.load();
    try {
      const s = store.create('m');
      for (let i = 0; i < 5; i++) {
        s.messages.push({ role: 'user', content: `request ${i}` }, { role: 'assistant', content: '', toolCalls: [{ id: `c${i}`, name: 'read_file', arguments: '{}' }] }, { role: 'tool', toolCallId: `c${i}`, content: `full output ${i} ${'z'.repeat(3000)}` }, { role: 'assistant', content: `done ${i}` });
      }
      const cm = new ContextManager({ compactionThreshold: 0.5, maxToolOutputChars: 1000 });
      const pruned = cm.pruneToolOutputs(s.messages, 4).messages;
      assert.ok(archiveReplaced(store, s.id, s.compactions, s.messages, pruned));
      s.messages = pruned;
      assert.ok(s.messages[2].meta?.pruned && s.messages[2].meta.archived === 2);
      const md = await store.exportMarkdown(s.id);
      assert.ok(md.includes('full output 0'), 'export has the original');
      const records = await store.loadArchive(s.id);
      assert.strictEqual(fullTranscript(records, s.messages).length, s.messages.length);
      const back = await store.historyBefore(s, 16);
      assert.ok(back[2].content.startsWith('full output 0') && !back[2].meta?.pruned, 'rewind restores the pruned output');
      assert.strictEqual((await store.loadArchive(s.id)).length, 16, 'records from the rewound message on are dropped');
    } finally {
      store.dispose();
      fs.rmSync(dir, { recursive: true, force: true });
    }
  });

  test('CLI /context shows the same breakdown as VS Code (item 17)', () => {
    const b = { system: 1000, rules: 0, memory: 0, tools: 500, mcpTools: 0, conversation: 2000, files: 0, toolResults: 300, summary: 0 };
    assert.match(formatBreakdown(b, 10_000), /Conversation: 2,000 tokens \(20%\)/);
  });
});
