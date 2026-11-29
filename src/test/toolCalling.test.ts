import * as assert from 'assert';
import * as fsp from 'fs/promises';
import * as http from 'http';
import * as path from 'path';
import { AddressInfo } from 'net';
import * as vscode from 'vscode';
import { sanitizeToolSchema, sanitizeTools, openAiCompatFamily } from '../tools/schemaSanitize';
import { OpenAICompatProvider } from '../providers/openaiCompat';
import { OllamaProvider } from '../providers/ollama';
import { toAnthropicMessages } from '../providers/anthropic';
import { pairToolCalls } from '../providers/toolPairing';
import { applyModelOverrides, cleanModelOverrides } from '../providers/providerOptions';
import { forgetProtocol, learnedProtocol, ToolProtocolTracker, TEXT_CALLS_TO_SWITCH } from '../providers/toolProtocol';
import { ProviderRegistry } from '../providers/registry';
import { SkillManager } from '../agent/skills';
import { WorkspaceContext } from '../context/workspaceContext';
import { createToolSearchTool, planToolDeferral, providerToolCap, searchTools, TOOL_SEARCH } from '../agent/toolSearch';
import { AgentRunner, extractTextToolCalls } from '../agent/agentLoop';
import { extractLeakedToolCalls } from '../agent/leakedToolCalls';
import { applyTextEdits, editFileTool, readFileTool, writeFileTool } from '../tools/fs';
import { forgetSeen } from '../tools/readState';
import { commandOutputTool, killCommandTool } from '../tools/terminal';
import { CommandRun, formatCommandOutcome } from '../terminal/commandRun';
import { raceToolCall, ToolRegistry } from '../tools/registry';
import { grepOptions, grepSearchTool, rgModeArgs } from '../tools/search';
import { ChatMessage, ChatRequestOptions, LLMProvider, ModelInfo, Session, StreamEvent, Tool, ToolContext, ToolDefinition } from '../types';

const root = (): string => vscode.workspace.workspaceFolders?.[0]?.uri.fsPath ?? '';

function ctx(sessionId = 'tc-test', o: Partial<ToolContext> = {}): ToolContext {
  return { sessionId, signal: new AbortController().signal, depth: 0, requestApproval: async () => true, progress() {}, trackChange: async () => {}, ...o };
}

/** A server that answers every request with `reply(body, n)` and keeps the request bodies. */
async function fakeServer(reply: (body: Record<string, unknown>, n: number, res: http.ServerResponse) => void): Promise<{ url: string; bodies: Record<string, unknown>[]; close(): void }> {
  const bodies: Record<string, unknown>[] = [];
  const srv = http.createServer((req, res) => {
    let raw = '';
    req.on('data', (c) => (raw += c));
    req.on('end', () => {
      const body = raw ? (JSON.parse(raw) as Record<string, unknown>) : {};
      bodies.push(body);
      reply(body, bodies.length, res);
    });
  });
  await new Promise<void>((r) => srv.listen(0, '127.0.0.1', () => r()));
  return { url: `http://127.0.0.1:${(srv.address() as AddressInfo).port}`, bodies, close: () => srv.close() };
}

const sse = (res: http.ServerResponse, chunks: unknown[]) => {
  res.writeHead(200, { 'content-type': 'text/event-stream' });
  res.end(`${chunks.map((c) => `data: ${JSON.stringify(c)}\n\n`).join('')}data: [DONE]\n\n`);
};

async function collect(it: AsyncIterable<StreamEvent>): Promise<StreamEvent[]> {
  const out: StreamEvent[] = [];
  for await (const e of it) {
    out.push(e);
  }
  return out;
}
const callsOf = (evs: StreamEvent[]) => evs.flatMap((e) => (e.type === 'tool_call' ? [{ name: e.call.name, args: e.call.arguments }] : []));

const def = (name: string, parameters: unknown, description = name): ToolDefinition => ({ name, description, parameters: parameters as ToolDefinition['parameters'] });
const tool = (name: string, extra: Partial<Tool> = {}): Tool => ({ definition: def(name, { type: 'object', properties: { q: { type: 'string' } } }, `${name} tool`), execute: async () => ({ content: name }), ...extra });

suite('Tool calling: schema sanitizer', () => {
  test('normalizes the top level, drops meta keywords, inlines $ref and gives arrays items', () => {
    const r = sanitizeToolSchema(
      {
        $schema: 'http://json-schema.org/draft-07/schema#',
        $id: 'x',
        properties: { item: { $ref: '#/$defs/Item' }, tags: { type: 'array' }, mode: { type: ['string', 'null'] } },
        required: ['item', 'missing'],
        $defs: { Item: { type: 'object', properties: { id: { type: 'integer' } }, required: ['id'] } },
      },
      'openai'
    );
    assert.ok(!r.error);
    const s = r.schema as unknown as Record<string, any>;
    assert.strictEqual(s.type, 'object');
    assert.ok(!('$schema' in s) && !('$id' in s) && !('$defs' in s));
    assert.deepStrictEqual(s.properties.item, { type: 'object', properties: { id: { type: 'integer' } }, required: ['id'] });
    assert.deepStrictEqual(s.properties.tags, { type: 'array', items: {} });
    assert.strictEqual(s.properties.mode.type, 'string');
    assert.deepStrictEqual(s.required, ['item']);
  });

  test('recursive and remote $refs become open schemas; deep nesting is capped', () => {
    const r = sanitizeToolSchema({ type: 'object', properties: { node: { $ref: '#/definitions/Node' }, ext: { $ref: 'https://example.com/s.json' } }, definitions: { Node: { type: 'object', properties: { child: { $ref: '#/definitions/Node' } } } } }, 'anthropic');
    const s = r.schema as unknown as Record<string, any>;
    assert.deepStrictEqual(s.properties.node.properties.child, {});
    assert.deepStrictEqual(s.properties.ext, {});
    let deep: Record<string, unknown> = { type: 'string' };
    for (let i = 0; i < 20; i++) {
      deep = { type: 'object', properties: { x: deep } };
    }
    const d = JSON.stringify(sanitizeToolSchema(deep, 'openai').schema);
    assert.ok((d.match(/"properties"/g) ?? []).length <= 10, 'nesting capped');
  });

  test('Gemini keeps only its subset: no additionalProperties/default/examples, string enums, nullable', () => {
    const r = sanitizeToolSchema(
      { type: 'object', additionalProperties: false, properties: { n: { type: 'integer', enum: [1, 2], default: 1 }, when: { type: 'string', format: 'date-time' }, url: { type: 'string', format: 'uri', examples: ['x'] }, opt: { type: ['number', 'null'] }, map: { type: 'object', patternProperties: { '.*': { type: 'string' } } }, c: { const: 'fixed' } } },
      'gemini'
    );
    const s = r.schema as unknown as Record<string, any>;
    assert.ok(!('additionalProperties' in s));
    assert.deepStrictEqual(s.properties.n, { type: 'string', enum: ['1', '2'] });
    assert.strictEqual(s.properties.when.format, 'date-time');
    assert.deepStrictEqual(s.properties.url, { type: 'string' });
    assert.deepStrictEqual(s.properties.opt, { type: 'number', nullable: true });
    assert.ok(!('patternProperties' in s.properties.map));
    assert.deepStrictEqual(s.properties.c, { type: 'string', enum: ['fixed'] });
  });

  test('local servers get one type per property (anyOf → first branch); allOf merges', () => {
    const r = sanitizeToolSchema({ type: 'object', properties: { v: { anyOf: [{ type: 'null' }, { type: 'string', description: 'text' }, { type: 'number' }] } }, allOf: [{ properties: { a: { type: 'string' } }, required: ['a'] }] }, 'local');
    const s = r.schema as unknown as Record<string, any>;
    assert.strictEqual(s.properties.v.type, 'string');
    assert.ok(!('anyOf' in s.properties.v));
    assert.deepStrictEqual(s.properties.a, { type: 'string' });
    assert.deepStrictEqual(s.required, ['a']);
  });

  test('unrepairable schemas are reported; an absent schema means no parameters', () => {
    assert.ok(sanitizeToolSchema({ type: 'string' }, 'openai').error);
    assert.ok(sanitizeToolSchema('nope', 'openai').error);
    assert.deepStrictEqual(sanitizeToolSchema(undefined, 'openai').schema, { type: 'object', properties: {} });
    assert.ok(!sanitizeToolSchema({ properties: { a: { type: 'string' } } }, 'openai').error, 'missing top-level type is added');
  });

  test('sanitizeTools is memoized per definition and family; the family follows URL and model', () => {
    const d = def('t', { type: 'object', properties: { a: { type: ['string', 'null'] } } });
    assert.strictEqual(sanitizeTools([d], 'openai')[0], sanitizeTools([d], 'openai')[0]);
    assert.notStrictEqual(sanitizeTools([d], 'openai')[0], sanitizeTools([d], 'gemini')[0]);
    assert.strictEqual(openAiCompatFamily('https://generativelanguage.googleapis.com/v1beta/openai', 'x', true), 'gemini');
    assert.strictEqual(openAiCompatFamily('https://openrouter.ai/api/v1', 'google/gemini-2.5-pro', true), 'gemini');
    assert.strictEqual(openAiCompatFamily('http://localhost:8080/v1', 'qwen3', false), 'local');
    assert.strictEqual(openAiCompatFamily('https://api.openai.com/v1', 'gpt-5', true), 'openai');
  });
});

suite('Tool calling: providers', () => {
  const history: ChatMessage[] = [
    { role: 'user', content: 'go' },
    { role: 'assistant', content: '', toolCalls: [{ id: 'a1', name: 'read_file', arguments: '{"path":"a"}' }, { id: 'orphan', name: 'list_dir', arguments: '{}' }] },
    { role: 'tool', content: 'A', toolCallId: 'a1', toolName: 'read_file', meta: { failed: true } },
    { role: 'tool', content: 'stray', toolCallId: 'gone', toolName: 'x' },
  ];

  test('pairToolCalls: unanswered calls become text, stray results user messages', () => {
    const out = pairToolCalls(history);
    assert.deepStrictEqual(out[1].toolCalls?.map((c) => c.id), ['a1']);
    assert.match(out[1].content, /<tool_call>.*list_dir/);
    assert.strictEqual(out[3].role, 'user');
  });

  test('Anthropic: paired history, and a failed result is sent with is_error', () => {
    const { messages } = toAnthropicMessages(history);
    const results = messages.flatMap((t) => t.content).filter((b) => b.type === 'tool_result') as { tool_use_id: string; is_error?: boolean }[];
    assert.deepStrictEqual(results.map((r) => [r.tool_use_id, r.is_error]), [['a1', true]]);
    const uses = messages.flatMap((t) => t.content).filter((b) => b.type === 'tool_use');
    assert.strictEqual(uses.length, 1);
  });

  test('OpenAI-compatible: paired history, sanitized tools, parallel_tool_calls; dropped when rejected', async () => {
    const srv = await fakeServer((body, n, res) => {
      if (n === 1 && body.parallel_tool_calls !== undefined) {
        res.writeHead(400, { 'content-type': 'application/json' });
        res.end(JSON.stringify({ error: { message: 'Unrecognized request argument: parallel_tool_calls' } }));
        return;
      }
      sse(res, [{ choices: [{ delta: { content: 'ok' }, finish_reason: 'stop' }] }]);
    });
    try {
      const p = new OpenAICompatProvider({ id: 'f', type: 'openai', baseUrl: `${srv.url}/v1` });
      await collect(p.chat({ model: 'm', messages: history, tools: [def('read_file', { $schema: 'x', properties: { path: { type: 'string' } } })] }));
      const first = srv.bodies[0] as { messages: { role: string; tool_calls?: unknown[] }[]; tools: { function: { parameters: Record<string, unknown> } }[]; parallel_tool_calls?: boolean };
      assert.strictEqual(first.parallel_tool_calls, true);
      assert.strictEqual(first.tools[0].function.parameters.type, 'object');
      assert.ok(!('$schema' in first.tools[0].function.parameters));
      assert.strictEqual(first.messages[1].tool_calls?.length, 1, 'the unanswered call is not replayed natively');
      assert.ok(!('parallel_tool_calls' in srv.bodies[1]), 'retried without parallel_tool_calls');
      assert.ok('tools' in srv.bodies[1]);
    } finally {
      srv.close();
    }
  });

  test('OpenAI-compatible: a server that refuses tools gets the request without them and says so', async () => {
    const srv = await fakeServer((body, _n, res) => {
      if (body.tools) {
        res.writeHead(400, { 'content-type': 'application/json' });
        res.end(JSON.stringify({ error: { message: '"auto" tool choice requires --enable-auto-tool-choice and --tool-call-parser to be set' } }));
        return;
      }
      sse(res, [{ choices: [{ delta: { content: 'hello' }, finish_reason: 'stop' }] }]);
    });
    try {
      const p = new OpenAICompatProvider({ id: 'f', type: 'openai', baseUrl: `${srv.url}/v1` });
      const evs = await collect(p.chat({ model: 'm', messages: [{ role: 'user', content: 'hi' }], tools: [def('read_file', { type: 'object', properties: {} })] }));
      const ev = evs.find((e) => e.type === 'tools_unsupported') as { reason: string } | undefined;
      assert.ok(ev, 'tools_unsupported event');
      assert.match(ev!.reason, /enable-auto-tool-choice/);
      assert.ok(!('tools' in srv.bodies[1]) && !('tool_choice' in srv.bodies[1]));
    } finally {
      srv.close();
    }
  });

  test('OpenAI-compatible: a gateway that reuses index 0 for parallel calls with fragmented arguments', async () => {
    const srv = await fakeServer((_b, _n, res) =>
      sse(res, [
        { choices: [{ delta: { tool_calls: [{ index: 0, id: 'c1', function: { name: 'read_file', arguments: '' } }] } }] },
        { choices: [{ delta: { tool_calls: [{ index: 0, function: { arguments: '{"path":' } }] } }] },
        { choices: [{ delta: { tool_calls: [{ index: 0, function: { arguments: '"a.ts"}' } }] } }] },
        { choices: [{ delta: { tool_calls: [{ index: 0, id: 'c2', function: { name: 'list_dir', arguments: '{"pa' } }] } }] },
        { choices: [{ delta: { tool_calls: [{ index: 0, function: { arguments: 'th":"src"}' } }] } }] },
        { choices: [{ delta: { tool_calls: [{ index: 0, function: { name: 'grep_search', arguments: '' } }] } }] },
        { choices: [{ delta: { tool_calls: [{ index: 0, function: { arguments: '{"query":"x"}' } }] } }], finish_reason: 'tool_calls' },
      ])
    );
    try {
      const p = new OpenAICompatProvider({ id: 'f', type: 'openai', baseUrl: `${srv.url}/v1` });
      const evs = await collect(p.chat({ model: 'm', messages: [{ role: 'user', content: 'hi' }] }));
      assert.deepStrictEqual(callsOf(evs), [
        { name: 'read_file', args: '{"path":"a.ts"}' },
        { name: 'list_dir', args: '{"path":"src"}' },
        { name: 'grep_search', args: '{"query":"x"}' },
      ]);
    } finally {
      srv.close();
    }
  });

  test('Ollama: tool_calls in the stream, paired history and sanitized tools in the request', async () => {
    const srv = await fakeServer((_b, _n, res) => {
      res.writeHead(200, { 'content-type': 'application/x-ndjson' });
      res.write(`${JSON.stringify({ message: { role: 'assistant', content: '', tool_calls: [{ function: { name: 'read_file', arguments: { path: 'a.ts' } } }, { function: { name: 'list_dir', arguments: { path: '.' } } }] }, done: false })}\n`);
      res.end(`${JSON.stringify({ message: { role: 'assistant', content: '' }, done: true, done_reason: 'stop', prompt_eval_count: 5, eval_count: 2 })}\n`);
    });
    try {
      const p = new OllamaProvider({ id: 'o', type: 'ollama', baseUrl: srv.url });
      const evs = await collect(p.chat({ model: 'm', messages: history, tools: [def('read_file', { type: 'object', properties: { p: { type: ['string', 'null'] } } })] }));
      assert.deepStrictEqual(callsOf(evs), [
        { name: 'read_file', args: '{"path":"a.ts"}' },
        { name: 'list_dir', args: '{"path":"."}' },
      ]);
      const body = srv.bodies[0] as { messages: { role: string; tool_calls?: unknown[]; content: string }[]; tools: { function: { parameters: { properties: { p: { type: unknown } } } } }[] };
      assert.strictEqual(body.messages[1].tool_calls?.length, 1, 'only the answered call is native');
      assert.match(body.messages[1].content, /list_dir/);
      assert.strictEqual(body.messages[3].role, 'user', 'the stray result is a user message');
      assert.strictEqual(body.tools[0].function.parameters.properties.p.type, 'string');
    } finally {
      srv.close();
    }
  });

  test('modelOverrides protocol switches native tools off or on', () => {
    const m = { id: 'p/x', providerId: 'p', modelId: 'x', name: 'x', contextWindow: 8000, maxOutputTokens: 1000, supportsTools: true, supportsVision: false } as ModelInfo;
    const clean = cleanModelOverrides({ x: { protocol: 'text' }, y: { protocol: 'bogus' } });
    assert.deepStrictEqual(clean, { x: { protocol: 'text' } });
    assert.strictEqual(applyModelOverrides([m], clean)[0].supportsTools, false);
    assert.strictEqual(applyModelOverrides([{ ...m, supportsTools: false }], { x: { protocol: 'native' } })[0].supportsTools, true);
  });

  test('a model that keeps writing text calls crosses the threshold once', () => {
    const t = new ToolProtocolTracker();
    let crossed = 0;
    for (let i = 0; i < TEXT_CALLS_TO_SWITCH + 2; i++) {
      crossed += t.record('m', 0, 1) ? 1 : 0;
    }
    assert.strictEqual(crossed, 1);
    const u = new ToolProtocolTracker();
    u.record('n', 1, 0);
    for (let i = 0; i < 10; i++) {
      assert.strictEqual(u.record('n', 0, 1), false, 'a model that also calls natively is left alone');
    }
  });
});

suite('Tool calling: deferred tools (tool_search)', () => {
  const builtins = ['read_file', 'edit_file', 'run_command'].map((n) => tool(n));
  const mcp = Array.from({ length: 60 }, (_, i) => tool(`mcp_srv__tool_${i}`));
  const github = tool('mcp_github__create_issue', { definition: def('mcp_github__create_issue', { type: 'object', properties: { title: { type: 'string' } } }, '[MCP github] Create a new issue in a repository') });

  test('auto defers MCP tools past 40; never keeps them; always defers any', () => {
    const auto = planToolDeferral([...builtins, ...mcp], { mode: 'auto', contextWindow: 1_000_000, cap: Infinity, loaded: new Set() });
    assert.ok(auto.search);
    assert.strictEqual(auto.deferred.length, 60);
    assert.deepStrictEqual(auto.offered.map((t) => t.definition.name), ['read_file', 'edit_file', 'run_command']);
    const few = planToolDeferral([...builtins, ...mcp.slice(0, 5)], { mode: 'auto', contextWindow: 1_000_000, cap: Infinity, loaded: new Set() });
    assert.ok(!few.search, 'a few small MCP tools stay');
    const small = planToolDeferral([...builtins, ...mcp.slice(0, 5)], { mode: 'auto', contextWindow: 500, cap: Infinity, loaded: new Set() });
    assert.ok(small.search, 'deferred when the schemas exceed 10% of the window');
    assert.ok(!planToolDeferral([...builtins, ...mcp], { mode: 'never', contextWindow: 1000, cap: Infinity, loaded: new Set() }).search);
    assert.ok(planToolDeferral([...builtins, github], { mode: 'always', contextWindow: 1_000_000, cap: Infinity, loaded: new Set() }).search);
  });

  test('loaded tools stay offered; the provider cap defers the rest', () => {
    const loaded = new Set(['mcp_srv__tool_3']);
    const plan = planToolDeferral([...builtins, ...mcp], { mode: 'auto', contextWindow: 1_000_000, cap: Infinity, loaded });
    assert.ok(plan.offered.some((t) => t.definition.name === 'mcp_srv__tool_3'));
    const capped = planToolDeferral([...builtins, ...mcp], { mode: 'never', contextWindow: 1_000_000, cap: 20, loaded: new Set() });
    assert.strictEqual(capped.offered.length, 19, 'room for tool_search');
    assert.ok(capped.search);
    assert.ok(['read_file', 'edit_file', 'run_command'].every((n) => capped.offered.some((t) => t.definition.name === n)), 'built-ins kept');
    assert.strictEqual(providerToolCap('openai'), 128);
  });

  test('searchTools ranks by name and description; select: picks by name', () => {
    const catalog = [...mcp, github].map((t) => t.definition);
    assert.strictEqual(searchTools(catalog, 'github issue')[0].name, 'mcp_github__create_issue');
    assert.deepStrictEqual(searchTools(catalog, 'select:mcp_srv__tool_7,create_issue').map((t) => t.name), ['mcp_srv__tool_7', 'mcp_github__create_issue']);
    assert.deepStrictEqual(searchTools(catalog, 'zzz'), []);
  });

  test('tool_search loads the matches and returns their schemas; the catalog shrinks', async () => {
    const deferred = [...mcp, github];
    const loaded: string[] = [];
    const ts = createToolSearchTool(
      () => deferred.map((t) => t.definition),
      (names) => {
        for (const n of names) {
          deferred.splice(deferred.findIndex((t) => t.definition.name === n), 1);
          loaded.push(n);
        }
        return names;
      }
    );
    assert.strictEqual(ts.definition.name, TOOL_SEARCH);
    assert.match(ts.definition.description, /mcp_github__create_issue/);
    const r = await ts.execute({ query: 'create issue' }, ctx());
    assert.ok(!r.isError);
    assert.match(r.content, /Loaded 1 tool/);
    assert.match(r.content, /"title"/);
    assert.deepStrictEqual(loaded, ['mcp_github__create_issue']);
    assert.ok(!deferred.some((t) => t.definition.name === 'mcp_github__create_issue'));
    assert.match((await ts.execute({ query: 'nothing-like-this' }, ctx())).content, /No deferred tool matches/);
    assert.ok((await ts.execute({}, ctx())).isError);
  });
});

suite('Tool calling: leaked native formats', () => {
  const known = new Set(['read_file', 'edit_file', 'list_dir']);
  const tools = [def('read_file', { type: 'object', properties: { path: { type: 'string' }, start_line: { type: 'integer' } } }), def('edit_file', { type: 'object', properties: { path: { type: 'string' }, old_text: { type: 'string' }, new_text: { type: 'string' } } }), def('list_dir', { type: 'object', properties: { path: { type: 'string' } } })];
  const parse = (t: string) => extractTextToolCalls(t, known, tools);

  test('Qwen3-Coder XML with typed and multi-line parameters', () => {
    const r = parse('I will read it.\n<tool_call>\n<function=read_file>\n<parameter=path>\nsrc/a.ts\n</parameter>\n<parameter=start_line>\n10\n</parameter>\n</function>\n</tool_call>\n<tool_call>\n<function=edit_file>\n<parameter=path>\nb.ts\n</parameter>\n<parameter=old_text>\nconst a = 1;\n  return a;\n</parameter>\n<parameter=new_text>\n42\n</parameter>\n</function>\n</tool_call>');
    assert.deepStrictEqual(r.calls.map((c) => [c.name, JSON.parse(c.arguments)]), [
      ['read_file', { path: 'src/a.ts', start_line: 10 }],
      ['edit_file', { path: 'b.ts', old_text: 'const a = 1;\n  return a;', new_text: '42' }],
    ]);
    assert.strictEqual(r.remainder, 'I will read it.');
  });

  test('Mistral [TOOL_CALLS] list and the v11 name[ARGS] form', () => {
    const a = parse('[TOOL_CALLS][{"name": "read_file", "arguments": {"path": "a.ts"}}, {"name": "list_dir", "arguments": {"path": "src"}}]');
    assert.deepStrictEqual(a.calls.map((c) => c.name), ['read_file', 'list_dir']);
    const b = parse('[TOOL_CALLS]read_file[ARGS]{"path": "a.ts"}');
    assert.deepStrictEqual(b.calls.map((c) => [c.name, JSON.parse(c.arguments)]), [['read_file', { path: 'a.ts' }]]);
  });

  test('Llama 3.x python_tag and bare name/parameters JSON', () => {
    const a = parse('<|python_tag|>{"name": "read_file", "parameters": {"path": "a.ts"}}; {"name": "list_dir", "parameters": {"path": "."}}<|eom_id|>');
    assert.deepStrictEqual(a.calls.map((c) => [c.name, JSON.parse(c.arguments)]), [['read_file', { path: 'a.ts' }], ['list_dir', { path: '.' }]]);
    const b = parse('{"name": "list_dir", "parameters": {"path": "src"}}');
    assert.deepStrictEqual(b.calls.map((c) => c.name), ['list_dir']);
  });

  test('DeepSeek V3 and V3.1 tool-call tokens', () => {
    const v3 = parse('<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>read_file\n```json\n{"path": "a.ts"}\n```<｜tool▁call▁end｜><｜tool▁calls▁end｜>');
    assert.deepStrictEqual(v3.calls.map((c) => [c.name, JSON.parse(c.arguments)]), [['read_file', { path: 'a.ts' }]]);
    assert.strictEqual(v3.remainder, '');
    const v31 = parse('<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>list_dir<｜tool▁sep｜>{"path": "src"}<｜tool▁call▁end｜><｜tool▁calls▁end｜>');
    assert.deepStrictEqual(v31.calls.map((c) => c.name), ['list_dir']);
  });

  test('Hermes <tool_call> JSON; broken arguments in leaked formats are repaired; unknown tools ignored', () => {
    assert.deepStrictEqual(parse('<tool_call>\n{"name": "read_file", "arguments": {"path": "a.ts"}}\n</tool_call>').calls.map((c) => c.name), ['read_file']);
    const repaired = extractLeakedToolCalls("[TOOL_CALLS]read_file[ARGS]{'path': 'a.ts',}", known, tools);
    assert.deepStrictEqual(repaired.calls.map((c) => JSON.parse(c.arguments)), [{ path: 'a.ts' }]);
    assert.strictEqual(parse('<function=rm_rf><parameter=path>/</parameter></function>').calls.length, 0);
  });
});

suite('Tool calling: file edits', () => {
  const file = (name: string) => path.join(root(), 'tc-tests', name);
  suiteSetup(async () => {
    await fsp.mkdir(path.join(root(), 'tc-tests'), { recursive: true });
  });
  suiteTeardown(async () => {
    await fsp.rm(path.join(root(), 'tc-tests'), { recursive: true, force: true });
  });

  test('applyTextEdits: in order, replace_all, unique match required, all or nothing', () => {
    const text = 'let a = 1;\nlet b = a + a;\nreturn a;\n';
    const r = applyTextEdits(text, [{ oldText: 'a', newText: 'x', replaceAll: true }, { oldText: 'let b', newText: 'const b' }]);
    assert.ok(typeof r !== 'string');
    assert.strictEqual((r as { text: string }).text, 'let x = 1;\nconst b = x + x;\nreturn x;\n');
    assert.deepStrictEqual((r as { counts: number[] }).counts, [4, 1]);
    assert.match(applyTextEdits(text, [{ oldText: 'let', newText: 'var' }]) as string, /matches 2 times.*replace_all/);
    assert.match(applyTextEdits(text, [{ oldText: 'let a', newText: 'x' }, { oldText: 'nope', newText: 'y' }]) as string, /^edit 2: old_text not found/);
    const crlf = applyTextEdits('a\r\nb\r\n', [{ oldText: 'a\nb', newText: 'c\nd' }]);
    assert.strictEqual((crlf as { text: string }).text, 'c\r\nd\r\n');
  });

  test('read-before-edit: an existing file needs a read; a changed file needs a fresh one; new files are exempt', async () => {
    forgetSeen();
    const p = file('rbe.ts');
    await fsp.writeFile(p, 'const x = 1;\n');
    const c = ctx('rbe');
    const unread = await editFileTool.execute({ path: p, old_text: 'x = 1', new_text: 'x = 2' }, c);
    assert.ok(unread.isError);
    assert.match(unread.content, /not read it in this chat/);
    assert.ok(!(await readFileTool.execute({ path: p }, c)).isError);
    const ok = await editFileTool.execute({ path: p, old_text: 'x = 1', new_text: 'x = 2' }, c);
    assert.ok(!ok.isError, ok.content);
    // Its own edit counts as seen: a second edit needs no new read.
    assert.ok(!(await editFileTool.execute({ path: p, old_text: 'x = 2', new_text: 'x = 3' }, c)).isError);
    await new Promise((r) => setTimeout(r, 20));
    await fsp.writeFile(p, 'const x = 99;\n');
    const stale = await editFileTool.execute({ path: p, old_text: 'x = 99', new_text: 'x = 4' }, c);
    assert.ok(stale.isError);
    assert.match(stale.content, /changed since you last read it/);
    const other = await writeFileTool.execute({ path: p, content: 'overwrite' }, ctx('rbe-other'));
    assert.ok(other.isError, 'another chat has not read it');
    const created = await writeFileTool.execute({ path: file('fresh.ts'), content: 'new\n' }, ctx('rbe-other'));
    assert.ok(!created.isError, created.content);
  });

  test('edit_file edits[] and replace_all: one approval, applied atomically', async () => {
    forgetSeen();
    const p = file('multi.ts');
    await fsp.writeFile(p, 'foo();\nfoo();\nbar();\n');
    let approvals = 0;
    const c = ctx('multi', { requestApproval: async () => (approvals++, true) });
    await readFileTool.execute({ path: p }, c);
    const r = await editFileTool.execute({ path: p, edits: [{ old_text: 'foo', new_text: 'baz', replace_all: true }, { old_text: 'bar();', new_text: 'qux();' }] }, c);
    assert.ok(!r.isError, r.content);
    assert.strictEqual(approvals, 1);
    assert.strictEqual(await fsp.readFile(p, 'utf8'), 'baz();\nbaz();\nqux();\n');
    const failed = await editFileTool.execute({ path: p, edits: [{ old_text: 'baz', new_text: 'x', replace_all: true }, { old_text: 'missing', new_text: 'y' }] }, c);
    assert.ok(failed.isError);
    assert.strictEqual(await fsp.readFile(p, 'utf8'), 'baz();\nbaz();\nqux();\n', 'nothing applied');
    const all = await editFileTool.execute({ path: p, old_text: 'baz', new_text: 'z', replace_all: true }, c);
    assert.ok(!all.isError, all.content);
    assert.strictEqual(await fsp.readFile(p, 'utf8'), 'z();\nz();\nqux();\n');
  });

  test('grep_search: files_with_matches, count and context lines', async () => {
    await fsp.writeFile(file('grep.txt'), 'alpha\nneedle one\nbeta\nneedle two\ngamma\n');
    const files = await grepSearchTool.execute({ query: 'needle', output_mode: 'files_with_matches', include_pattern: 'tc-tests/**' }, ctx());
    assert.strictEqual(files.content.trim(), path.join('tc-tests', 'grep.txt'));
    const count = await grepSearchTool.execute({ query: 'needle', output_mode: 'count', include_pattern: 'tc-tests/**' }, ctx());
    assert.match(count.content, /grep\.txt:2/);
    const around = await grepSearchTool.execute({ query: 'needle one', context_lines: 1, include_pattern: 'tc-tests/**' }, ctx());
    assert.match(around.content, /alpha/);
    assert.match(around.content, /beta/);
  });
});

suite('Tool calling: background commands, abort and timeouts', () => {
  test('command_output reports new output and the exit; kill_command stops a background command', async () => {
    let killed = 0;
    const run: CommandRun = new CommandRun({ id: 'tc-bg', sessionId: 'tc', command: 'npm run dev', kill: () => (killed++, setTimeout(() => run.finish(137), 10)) });
    run.push('starting\n');
    assert.ok(run.detach());
    const detached = formatCommandOutcome('npm run dev', await run.result);
    assert.match(detached.content, /Its id is "tc-bg"/);
    run.push('ready on :3000\n');
    const first = await commandOutputTool.execute({ id: 'tc-bg' }, ctx());
    assert.match(first.content, /still running/);
    assert.match(first.content, /ready on :3000/);
    const again = await commandOutputTool.execute({ id: 'tc-bg' }, ctx());
    assert.match(again.content, /no new output/);
    const stopped = await killCommandTool.execute({ id: 'tc-bg' }, ctx());
    assert.match(stopped.content, /Stopped tc-bg/);
    assert.strictEqual(killed, 1);
    const after = await commandOutputTool.execute({ id: 'tc-bg' }, ctx());
    assert.match(after.content, /exited with code 137/);
    assert.ok((await commandOutputTool.execute({ id: 'nope' }, ctx())).isError);
  });

  test('a tool that ignores Stop is cut off after the grace; a hung tool times out; approval time does not count', async () => {
    const ac = new AbortController();
    const never = () => new Promise<never>(() => undefined);
    const started = Date.now();
    setTimeout(() => ac.abort(), 20);
    const stopped = await raceToolCall('slow', never, ctx('x', { signal: ac.signal }), 0, 50);
    assert.ok(stopped.isError);
    assert.match(stopped.content, /^Stopped/);
    assert.ok(Date.now() - started < 2000);
    const timed = await raceToolCall('hung', never, ctx(), 60);
    assert.ok(timed.isError);
    assert.match(timed.content, /^Timed out after/);
    // 150 ms in an approval prompt, then a quick finish: within a 100 ms limit because waiting for the user is not counted.
    const r = await raceToolCall(
      'asks',
      async (c) => {
        await c.requestApproval('t', 'd', 'write');
        return { content: 'done' };
      },
      ctx('x', { requestApproval: () => new Promise((res) => setTimeout(() => res(true), 150)) }),
      100
    );
    assert.strictEqual(r.content, 'done');
    const thrown = await raceToolCall('boom', async () => {
      throw new Error('bad');
    }, ctx(), 0);
    assert.match(thrown.content, /Tool boom failed: bad/);
  });

  test('grep_search options map onto ripgrep arguments', () => {
    const o = grepOptions({ output_mode: 'content', context_lines: 2, after_lines: 5, multiline: true, type: 'ts', head_limit: 7 });
    assert.deepStrictEqual([o.before, o.after, o.multiline, o.type, o.max], [2, 5, true, 'ts', 7]);
    assert.deepStrictEqual(rgModeArgs(o, 7), ['--line-number', '--max-count', '50', '-B', '2', '-A', '5', '--multiline', '--multiline-dotall', '--type', 'ts']);
    assert.deepStrictEqual(rgModeArgs(grepOptions({ output_mode: 'files_with_matches' }), 100), ['--files-with-matches']);
    assert.deepStrictEqual(rgModeArgs(grepOptions({ output_mode: 'count', type: 'bad type!' }), 100), ['--count']);
  });
});

suite('Tool calling: agent loop (protocol switch, tool_search)', function () {
  this.timeout(60_000);
  const log = vscode.window.createOutputChannel('LocalPilot tool calling test', { log: true });
  const model: ModelInfo = { id: 'tcfake/m', providerId: 'tcfake', modelId: 'm', name: 'm', contextWindow: 32768, maxOutputTokens: 1024, supportsTools: true, supportsVision: false };
  const cfg = () => vscode.workspace.getConfiguration('localpilot');
  let prev: { healing: unknown; defer: unknown };
  suiteSetup(async () => {
    prev = { healing: cfg().inspect('healing.enabled')?.globalValue, defer: cfg().inspect('mcp.deferTools')?.globalValue };
    await cfg().update('healing.enabled', false, vscode.ConfigurationTarget.Global);
  });
  suiteTeardown(async () => {
    await cfg().update('healing.enabled', prev.healing, vscode.ConfigurationTarget.Global);
    await cfg().update('mcp.deferTools', prev.defer, vscode.ConfigurationTarget.Global);
    forgetProtocol(model.id);
  });

  async function* events(...evs: StreamEvent[]): AsyncIterable<StreamEvent> {
    yield* evs;
  }
  async function run(chat: (opts: ChatRequestOptions, n: number) => AsyncIterable<StreamEvent>, tools: Tool[]): Promise<{ calls: ChatRequestOptions[]; session: Session }> {
    const calls: ChatRequestOptions[] = [];
    const p: LLMProvider = { id: 'tcfake', type: 'openai', displayName: 'Fake', baseUrl: 'http://127.0.0.1:9', listModels: async () => [model], complete: async () => '', healthCheck: async () => true, chat: (opts) => (calls.push({ ...opts, messages: opts.messages.slice(), tools: opts.tools?.slice() }), chat(opts, calls.length)) };
    const registry = new ToolRegistry();
    registry.registerAll(tools);
    const providers = new ProviderRegistry(log);
    Object.assign(providers, { route: async () => ({ provider: p, model }), residentModels: async () => new Set<string>(), markUnresponsive: () => undefined });
    const runner = new AgentRunner(providers, registry, new SkillManager(log), new WorkspaceContext(log), log);
    const now = Date.now();
    const session: Session = { id: `tc-${now.toString(36)}-${Math.random().toString(36).slice(2, 6)}`, title: 't', createdAt: now, updatedAt: now, model: model.id, mode: 'agent', messageCount: 0, messages: [], contextTokens: 0, compactions: 0, attachments: [], todos: [], workingSet: [] };
    try {
      await runner.run({ session, userMessage: { role: 'user', content: 'Use the tool.' }, emit: () => undefined, signal: new AbortController().signal, requestApproval: async () => true, unattended: true, scratch: true });
    } finally {
      providers.dispose();
      registry.dispose();
    }
    return { calls, session };
  }

  test('a server that refuses native tools: the turn continues in the text protocol, and the model is remembered', async () => {
    forgetProtocol(model.id);
    let ran = 0;
    const echo = tool('echo_tool', { execute: async () => (ran++, { content: 'echoed' }) });
    const { calls } = await run((_o, n) =>
      n === 1 ? events({ type: 'tools_unsupported', reason: 'requires --jinja' }, { type: 'text', text: 'ignored' }, { type: 'done' })
      : n === 2 ? events({ type: 'text', text: '```tool_call\n{"name": "echo_tool", "arguments": {"q": "hi"}}\n```' }, { type: 'done', finishReason: 'stop' })
      : events({ type: 'text', text: 'Done: the tool said echoed.' }, { type: 'done', finishReason: 'stop' }), [echo]);
    assert.ok(calls[0].tools?.length, 'first request with native tools');
    assert.strictEqual(calls[1].tools, undefined, 'then without');
    assert.match(String(calls[1].messages[0].content), /# Tools\n[\s\S]*echo_tool/);
    assert.strictEqual(ran, 1);
    assert.strictEqual(learnedProtocol(model.id)?.protocol, 'text');
  });

  test('deferred MCP tools: tool_search loads one, and it is offered and callable from the next step', async () => {
    forgetProtocol(model.id);
    await cfg().update('mcp.deferTools', 'always', vscode.ConfigurationTarget.Global);
    let ran = 0;
    const alpha = tool('mcp_srv__alpha', { execute: async () => (ran++, { content: 'alpha done' }) });
    const { calls, session } = await run((_o, n) =>
      n === 1 ? events({ type: 'tool_call', call: { id: 's1', name: 'tool_search', arguments: '{"query":"select:mcp_srv__alpha"}' } }, { type: 'done', finishReason: 'tool_calls' })
      : n === 2 ? events({ type: 'tool_call', call: { id: 'a1', name: 'mcp_srv__alpha', arguments: '{"q":"x"}' } }, { type: 'done', finishReason: 'tool_calls' })
      : events({ type: 'text', text: 'Done: alpha ran.' }, { type: 'done', finishReason: 'stop' }), [tool('read_file'), alpha]);
    const names = (i: number) => (calls[i].tools ?? []).map((t) => t.name);
    assert.ok(names(0).includes('tool_search') && !names(0).includes('mcp_srv__alpha'), names(0).join(','));
    assert.ok(names(1).includes('mcp_srv__alpha'), 'loaded for the next step');
    assert.strictEqual(ran, 1);
    const result = session.messages.find((m) => m.role === 'tool' && m.toolCallId === 's1');
    assert.match(result?.content ?? '', /Loaded 1 tool/);
  });
});
