import * as assert from 'assert';
import * as fs from 'fs';
import * as http from 'http';
import { AddressInfo } from 'net';
import * as path from 'path';
import * as vm from 'vm';
import * as vscode from 'vscode';
import { AgentRunner } from '../agent/agentLoop';
import { budgetCheck } from '../agent/budget';
import { SkillManager } from '../agent/skills';
import { addUsage, sessionUsageOwner, sumUsage, turnUsage } from '../agent/usage';
import { chatCostReport, turnUsageLabel, usageDelta, usagePills, usageReport } from '../agent/usageFormat';
import { exitCodeFor, finishReasonFor } from '../cli/headless';
import { exitSummary, statusLineText } from '../cli/statusLine';
import { ContextManager } from '../context/contextManager';
import { WorkspaceContext } from '../context/workspaceContext';
import { AnthropicProvider } from '../providers/anthropic';
import { completeViaChat } from '../providers/cloud';
import { meteredChat, meteredComplete, mergeUsage, UsageOwner, withUsageOwner } from '../providers/metered';
import { modelFacts, pricingOf } from '../providers/modelFacts';
import { ollamaUsage, OllamaProvider } from '../providers/ollama';
import { OpenAICompatProvider, usageOf } from '../providers/openaiCompat';
import { costLabel, costOf, formatUsd, withCost } from '../providers/pricing';
import { applyModelOverrides } from '../providers/providerOptions';
import { nearlyExhausted, noteRateLimit, parseRateLimit, parseReset, quotaLeftPct, rateLimitOf, resetRateLimits, waitForQuota } from '../providers/rateLimits';
import { ProviderRegistry } from '../providers/registry';
import { lmUsage } from '../providers/vscodeLm';
import { getTelemetryRecorder, setTelemetryRecorder } from '../telemetry/catalog';
import { summarize, TelemetryEvent, TelemetryInput } from '../telemetry/telemetry';
import { ToolRegistry } from '../tools/registry';
import { AgentEvent, ChatRequestOptions, LLMProvider, ModelInfo, ProviderUsage, Session, StreamEvent, Tool } from '../types';

const log = vscode.window.createOutputChannel('LocalPilot usage accounting test', { log: true });

/** A one-shot HTTP server answering every request with `handler`. */
async function serve(handler: (req: http.IncomingMessage, res: http.ServerResponse) => void): Promise<{ url: string; close: () => void }> {
  const srv = http.createServer(handler);
  await new Promise<void>((r) => srv.listen(0, '127.0.0.1', () => r()));
  return { url: `http://127.0.0.1:${(srv.address() as AddressInfo).port}`, close: () => srv.close() };
}

async function collect(it: AsyncIterable<StreamEvent>): Promise<{ events: StreamEvent[]; error?: unknown }> {
  const events: StreamEvent[] = [];
  try {
    for await (const e of it) {
      events.push(e);
    }
  } catch (error) {
    return { events, error };
  }
  return { events };
}

/** Swaps the shared telemetry recorder for one that keeps the events, and puts the old one back. */
async function capture<T>(fn: () => Promise<T>): Promise<{ result: T; events: TelemetryInput[] }> {
  const prev = getTelemetryRecorder();
  const events: TelemetryInput[] = [];
  setTelemetryRecorder({ record: (e) => void events.push(e) });
  try {
    return { result: await fn(), events };
  } finally {
    setTelemetryRecorder(prev);
  }
}

const usagesOf = (events: StreamEvent[]) => events.filter((e): e is Extract<StreamEvent, { type: 'usage' }> => e.type === 'usage');

suite('Usage accounting: provider usage parsers', () => {
  // Table-driven: one row per provider dialect.
  const openai: { name: string; raw: Parameters<typeof usageOf>[0]; want: ProviderUsage }[] = [
    { name: 'plain', raw: { prompt_tokens: 10, completion_tokens: 2 }, want: { promptTokens: 10, completionTokens: 2 } },
    { name: 'cached input (OpenAI)', raw: { prompt_tokens: 900, completion_tokens: 40, prompt_tokens_details: { cached_tokens: 512 } }, want: { promptTokens: 900, completionTokens: 40, cacheReadTokens: 512 } },
    { name: 'reasoning tokens (o-series, GPT-5)', raw: { prompt_tokens: 50, completion_tokens: 300, completion_tokens_details: { reasoning_tokens: 256 } }, want: { promptTokens: 50, completionTokens: 300, reasoningTokens: 256 } },
    { name: 'DeepSeek cache hits', raw: { prompt_tokens: 1000, completion_tokens: 5, prompt_cache_hit_tokens: 640 }, want: { promptTokens: 1000, completionTokens: 5, cacheReadTokens: 640 } },
    { name: 'OpenRouter cost', raw: { prompt_tokens: 9, completion_tokens: 1, cost: 0.0042 }, want: { promptTokens: 9, completionTokens: 1, costUsd: 0.0042, costSource: 'provider' } },
  ];
  for (const row of openai) {
    test(`OpenAI-compatible: ${row.name}`, () => {
      const got = Object.fromEntries(Object.entries(usageOf(row.raw)).filter(([, v]) => v !== undefined));
      assert.deepStrictEqual(got, row.want);
    });
  }

  test('OpenAI-compatible: usage sent on every chunk is reported once, the last one; rate-limit headers become a ratelimit event', async () => {
    const srv = await serve((_req, res) => {
      res.writeHead(200, { 'content-type': 'text/event-stream', 'x-ratelimit-limit-tokens': '10000', 'x-ratelimit-remaining-tokens': '2500', 'x-ratelimit-limit-requests': '100', 'x-ratelimit-remaining-requests': '90', 'x-ratelimit-reset-tokens': '6s' });
      const chunk = (c: unknown) => `data: ${JSON.stringify(c)}\n\n`;
      res.end(
        chunk({ choices: [{ delta: { content: 'He' } }], usage: { prompt_tokens: 100, completion_tokens: 1 } }) +
          chunk({ choices: [{ delta: { content: 'llo' } }], usage: { prompt_tokens: 100, completion_tokens: 2 } }) +
          chunk({ choices: [{ delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 100, completion_tokens: 3 } }) +
          'data: [DONE]\n\n'
      );
    });
    try {
      const p = new OpenAICompatProvider({ id: 'local', type: 'openai', baseUrl: `${srv.url}/v1` });
      const { events, error } = await collect(p.chat({ model: 'm', messages: [{ role: 'user', content: 'hi' }] }));
      assert.ifError(error);
      const usage = usagesOf(events);
      assert.strictEqual(usage.length, 1, 'one usage event per request');
      assert.strictEqual(usage[0].completionTokens, 3, 'the last (complete) count');
      const rl = events.find((e) => e.type === 'ratelimit');
      assert.ok(rl && rl.type === 'ratelimit' && rl.remainingTokens === 2500 && rl.limitTokens === 10000 && rl.remainingRequests === 90, JSON.stringify(rl));
      assert.strictEqual(quotaLeftPct(rl as Extract<StreamEvent, { type: 'ratelimit' }>), 25);
    } finally {
      srv.close();
    }
  });

  test('Anthropic: the input is reported at message_start, merged with the output later, and kept when the stream breaks', async () => {
    const ev = (e: unknown) => `event: x\ndata: ${JSON.stringify(e)}\n\n`;
    const complete = await serve((_req, res) => {
      res.writeHead(200, { 'content-type': 'text/event-stream', 'anthropic-ratelimit-tokens-limit': '400000', 'anthropic-ratelimit-tokens-remaining': '4000', 'anthropic-ratelimit-tokens-reset': new Date(Date.now() + 30_000).toISOString() });
      res.end(
        ev({ type: 'message_start', message: { usage: { input_tokens: 20, cache_read_input_tokens: 3000, cache_creation_input_tokens: 400 } } }) +
          ev({ type: 'content_block_start', index: 0, content_block: { type: 'text', text: 'hi' } }) +
          ev({ type: 'message_delta', delta: { stop_reason: 'end_turn' }, usage: { output_tokens: 7 } }) +
          ev({ type: 'message_stop' })
      );
    });
    const broken = await serve((_req, res) => {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      res.write(ev({ type: 'message_start', message: { usage: { input_tokens: 1500, cache_read_input_tokens: 500 } } }) + ev({ type: 'content_block_start', index: 0, content_block: { type: 'text', text: 'partial answer' } }));
      setTimeout(() => res.destroy(), 30);
    });
    try {
      const ok = await collect(new AnthropicProvider({ id: 'claude', type: 'anthropic', baseUrl: `${complete.url}/v1`, apiKey: 'k' }).chat({ model: 'claude-sonnet-4-5', messages: [{ role: 'user', content: 'hi' }] }));
      const u = usagesOf(ok.events);
      assert.strictEqual(u.length, 2, 'partial at message_start + final at message_delta');
      assert.deepStrictEqual(u[0], { type: 'usage', promptTokens: 3420, cacheReadTokens: 3000, cacheWriteTokens: 400 });
      const merged = u.reduce<ProviderUsage | undefined>((a, e) => mergeUsage(a, e), undefined);
      assert.deepStrictEqual(merged, { promptTokens: 3420, completionTokens: 7, cacheReadTokens: 3000, cacheWriteTokens: 400 });
      const rl = ok.events.find((e) => e.type === 'ratelimit');
      assert.ok(rl && rl.type === 'ratelimit' && rl.remainingTokens === 4000 && rl.resetAt && rl.resetAt > Date.now(), JSON.stringify(rl));

      // A stream that breaks after message_start: the input it was billed for is still booked.
      const owner: UsageOwner & { got: ProviderUsage[] } = { got: [], book: (x) => void owner.got.push(x) };
      const bad = await capture(() => collect(meteredChat(new AnthropicProvider({ id: 'claude', type: 'anthropic', baseUrl: `${broken.url}/v1`, apiKey: 'k' }), { model: 'claude-sonnet-4-5', messages: [{ role: 'user', content: 'hi' }] }, { purpose: 'compaction', model: { modelId: 'claude-sonnet-4-5', providerId: 'claude', remote: true, pricing: pricingOf(modelFacts('claude-sonnet-4-5', 'anthropic'), 'anthropic') }, owner })));
      assert.ok(bad.result.error, 'the broken stream fails');
      assert.strictEqual(owner.got.length, 1);
      assert.strictEqual(owner.got[0].promptTokens, 2000);
      assert.strictEqual(owner.got[0].cacheReadTokens, 500);
      assert.ok((owner.got[0].costUsd ?? 0) > 0, 'priced from the list prices');
      const tm = bad.events.find((e) => e.type === 'model') as Extract<TelemetryEvent, { type: 'model' }> | undefined;
      assert.ok(tm && tm.outcome === 'error' && tm.purpose === 'compaction' && tm.promptTokens === 2000, JSON.stringify(tm));
    } finally {
      complete.close();
      broken.close();
    }
  });

  test('Ollama: counts and server timings (prompt_eval/eval/load durations) are read', async () => {
    assert.deepStrictEqual(ollamaUsage({ prompt_eval_count: 30, eval_count: 120, prompt_eval_duration: 250_000_000, eval_duration: 2_000_000_000, load_duration: 1_500_000_000 }), { promptTokens: 30, completionTokens: 120, genMs: 2000, prefillMs: 250, loadMs: 1500 });
    assert.deepStrictEqual(ollamaUsage({ prompt_eval_count: 3 }), { promptTokens: 3 });
    const srv = await serve((_req, res) => {
      res.writeHead(200, { 'content-type': 'application/x-ndjson' });
      res.end(`${JSON.stringify({ message: { role: 'assistant', content: 'ok' }, done: false })}\n${JSON.stringify({ message: { role: 'assistant', content: '' }, done: true, done_reason: 'stop', prompt_eval_count: 12, eval_count: 40, eval_duration: 800_000_000, prompt_eval_duration: 100_000_000 })}\n`);
    });
    try {
      const { events } = await collect(new OllamaProvider({ id: 'ollama', type: 'ollama', baseUrl: srv.url }).chat({ model: 'qwen', messages: [{ role: 'user', content: 'hi' }] }));
      const u = usagesOf(events);
      assert.strictEqual(u.length, 1);
      assert.strictEqual(u[0].genMs, 800);
      assert.strictEqual(u[0].prefillMs, 100);
    } finally {
      srv.close();
    }
  });

  test('VS Code LM: the model counts the prompt and the answer; without a count the usage is estimated', async () => {
    const counter = { countTokens: async (t: string | vscode.LanguageModelChatMessage) => Math.ceil(String(t).length / 4) };
    const u = await lmUsage(counter, [{ role: 'system', content: 'x'.repeat(400) }, { role: 'user', content: 'y'.repeat(40) }], 'z'.repeat(80));
    assert.deepStrictEqual(u, { promptTokens: 110, completionTokens: 20 });
    assert.strictEqual(await lmUsage({ countTokens: async () => Promise.reject(new Error('no')) }, [{ role: 'user', content: 'q' }], 'a'), undefined);

    // A provider that reports nothing: metered requests get an estimate, marked as such.
    const silent: Pick<LLMProvider, 'chat'> = {
      async *chat() {
        yield { type: 'text', text: 'a'.repeat(400) };
        yield { type: 'done' };
      },
    };
    const booked: ProviderUsage[] = [];
    await collect(meteredChat(silent, { model: 'm', messages: [{ role: 'user', content: 'w '.repeat(200) }] }, { purpose: 'reviewer', model: { modelId: 'm', providerId: 'p' }, owner: { book: (x) => void booked.push(x) } }));
    assert.strictEqual(booked.length, 1);
    assert.strictEqual(booked[0].estimated, true);
    assert.strictEqual(booked[0].completionTokens, 100, 'a quarter of the streamed characters');
    assert.ok((booked[0].promptTokens ?? 0) > 50, 'the prompt estimate');
  });
});

suite('Usage accounting: prices', () => {
  const haiku = pricingOf(modelFacts('claude-haiku-5-5', 'anthropic'), 'anthropic');
  const gemini = pricingOf(modelFacts('gemini-2.5-pro', 'gemini'), 'gemini');

  test('long-context tiers: a prompt above the threshold is billed at the tier price', () => {
    assert.ok(haiku?.tiers?.length, 'claude-haiku-5-5 has a tier');
    // 100K prompt: base price ($0.10 in / $0.50 out per 1M).
    assert.ok(Math.abs(costOf({ promptTokens: 100_000, completionTokens: 1000 }, { pricing: haiku })! - (0.01 + 0.0005)) < 1e-9);
    // 150K prompt: the whole request at $0.50 / $2.50.
    assert.ok(Math.abs(costOf({ promptTokens: 150_000, completionTokens: 1000 }, { pricing: haiku })! - (0.075 + 0.0025)) < 1e-9);
    // Gemini 2.5 Pro above 200K: $2.50 / $15, cache reads at the tier's cache price.
    assert.ok(Math.abs(costOf({ promptTokens: 300_000, completionTokens: 0, cacheReadTokens: 100_000 }, { pricing: gemini })! - (200_000 * 2.5 + 100_000 * 0.25) / 1e6) < 1e-9);
    assert.ok(Math.abs(costOf({ promptTokens: 150_000 }, { pricing: gemini })! - 150_000 * 1.25 / 1e6) < 1e-9);
  });

  test('current Claude models are priced: Fable 5.2 at $8 / $40, cache reads $0.20', () => {
    const f = pricingOf(modelFacts('claude-fable-5-2', 'anthropic'), 'anthropic');
    assert.deepStrictEqual({ input: f?.input, output: f?.output, cacheRead: f?.cacheRead }, { input: 8, output: 40, cacheRead: 0.2 });
    for (const id of ['claude-mythos-5-2', 'claude-mythos-5-1', 'claude-opus-5-5', 'claude-sonnet-5-5']) {
      assert.ok(pricingOf(modelFacts(id, 'anthropic'), 'anthropic'), `${id} has a price`);
    }
  });

  test('overrides: input/output replace the bundled prices and drop the bundled cache prices and tiers unless overridden too', () => {
    const base: ModelInfo = { id: 'a/claude-haiku-5-5', providerId: 'a', modelId: 'claude-haiku-5-5', name: 'h', contextWindow: 1e6, maxOutputTokens: 1000, supportsTools: true, supportsVision: true, remote: true, pricing: haiku };
    const [plain] = applyModelOverrides([base], { 'claude-haiku-5-5': { inputPrice: 1, outputPrice: 2 } });
    assert.deepStrictEqual(plain.pricing, { input: 1, output: 2 });
    // Cache reads now cost the overridden input price, not the bundled $0.01.
    assert.ok(Math.abs(costOf({ promptTokens: 1000, cacheReadTokens: 1000 }, plain)! - 0.001) < 1e-12);
    const [withCache] = applyModelOverrides([base], { 'claude-haiku-5-5': { inputPrice: 1, outputPrice: 2, cacheReadPrice: 0.1, cacheWritePrice: 1.25 } });
    assert.deepStrictEqual(withCache.pricing, { input: 1, output: 2, cacheRead: 0.1, cacheWrite: 1.25 });
    const [cacheOnly] = applyModelOverrides([base], { 'claude-haiku-5-5': { cacheReadPrice: 0.02 } });
    assert.strictEqual(cacheOnly.pricing?.cacheRead, 0.02);
    assert.strictEqual(cacheOnly.pricing?.input, 0.1, 'the bundled base price stays');
  });

  test('cost source and the shared formatter', () => {
    assert.strictEqual(withCost({ promptTokens: 1 }, { pricing: { input: 1, output: 1 } })?.costSource, 'list-price');
    assert.strictEqual(withCost({ promptTokens: 1, costUsd: 0.5 }, { pricing: { input: 1, output: 1 } })?.costSource, 'provider');
    assert.strictEqual(withCost({ promptTokens: 1 }, undefined)?.costSource, undefined);
    assert.strictEqual(formatUsd(0.00004), '<$0.0001');
    assert.strictEqual(formatUsd(0.0123), '$0.0123');
    assert.strictEqual(formatUsd(0.004, true), '<$0.01');
    assert.strictEqual(formatUsd(1.4, true), '$1.40');
    assert.strictEqual(costLabel({ costUsd: 0.0123 }), '$0.0123');
    assert.strictEqual(costLabel({ costUsd: 0.0123, unpriced: 2 }), '≥ $0.0123 · 2 unpriced');
    assert.strictEqual(costLabel({ costUsd: 0.0123, estimated: 1 }), '~$0.0123');
    assert.strictEqual(costLabel({ unpriced: 3 }), 'price unknown');
    assert.strictEqual(costLabel({}), '', 'local only: no cost to tell');
  });
});

suite('Usage accounting: chat totals', () => {
  test('byModel, unpriced and estimated requests, reasoning, subagent cache and cost', () => {
    let u = addUsage(undefined, { promptTokens: 1200, completionTokens: 80, cacheReadTokens: 1000, reasoningTokens: 30, costUsd: 0.01, costSource: 'list-price' }, 'claude-x', 'anthropic', false, { remote: true, durationMs: 1200 });
    u = addUsage(u, { promptTokens: 300, completionTokens: 20 }, 'gpt-unknown', 'gw', false, { remote: true, durationMs: 800 });
    u = addUsage(u, { promptTokens: 100, completionTokens: 10, estimated: true }, 'qwen', 'ollama', false, { remote: false });
    u = addUsage(u, { promptTokens: 500, completionTokens: 5, cacheReadTokens: 400, costUsd: 0.002 }, undefined, undefined, true, { byModelKey: 'anthropic/claude-x', remote: true });
    assert.strictEqual(u.requests, 4);
    assert.strictEqual(u.unpriced, 1, 'the cloud request without a price');
    assert.strictEqual(u.estimated, 1);
    assert.strictEqual(u.reasoningTokens, 30);
    assert.strictEqual(u.apiMs, 2000);
    assert.deepStrictEqual(u.byModel?.['anthropic/claude-x'], { in: 300, out: 85, cacheRead: 1400, cacheWrite: 0, reasoning: 30, requests: 2, unpriced: 0, costUsd: 0.012 });
    assert.strictEqual(u.byModel?.['gw/gpt-unknown']?.unpriced, 1);
    assert.deepStrictEqual(u.subagentTokens, { promptTokens: 100, completionTokens: 5, requests: 1, cacheReadTokens: 400, cacheWriteTokens: 0, costUsd: 0.002 });
    assert.strictEqual(u.model, 'qwen', 'a subagent request does not replace the last model');
    const pills = usagePills(u);
    assert.strictEqual(pills?.cost, '≥ $0.0120 · 1 unpriced');
    assert.ok(pills?.tokens.startsWith('~'), 'estimated counts are marked');
  });

  test('turn usage and the CLI line', () => {
    const before = addUsage(undefined, { promptTokens: 100, completionTokens: 10, costUsd: 0.001 }, 'm', 'p');
    const after = addUsage(JSON.parse(JSON.stringify(before)), { promptTokens: 2000, completionTokens: 300, cacheReadTokens: 1500, costUsd: 0.003 }, 'm', 'p');
    const t = turnUsage(before, after);
    assert.deepStrictEqual(t, { in: 2000, out: 300, cached: 1500, requests: 1, costUsd: 0.003 });
    assert.strictEqual(turnUsage(after, after), undefined);
    const d = usageDelta(before, addUsage(JSON.parse(JSON.stringify(before)), { promptTokens: 10, completionTokens: 1 }, 'x', 'gw', false, { remote: true }));
    assert.strictEqual(turnUsageLabel(d), '(11 tok · ≥ $0.0000 · 1 unpriced)');
  });

  test('status line, exit summary and Agents view show a lower bound for partly priced chats', () => {
    assert.strictEqual(statusLineText({ model: 'm', mode: 'agent', auto: false, costUsd: 0.021, unpriced: 2 }), 'm · agent · auto:off · ≥ $0.02 · 2 unpriced');
    assert.strictEqual(statusLineText({ model: 'm', mode: 'agent', auto: false, unpriced: 1 }), 'm · agent · auto:off · price unknown');
    const plain = { bold: (s: string) => s, dim: (s: string) => s, red: (s: string) => s, green: (s: string) => s, yellow: (s: string) => s, amber: (s: string) => s, cyan: (s: string) => s };
    assert.ok(exitSummary({ id: 'x', messages: [{ role: 'user', content: 'q' }], usage: { promptTokens: 1, completionTokens: 1, cacheReadTokens: 0, cacheWriteTokens: 0, requests: 2, costUsd: 0.5, unpriced: 1 } }, plain).includes('≥ $0.50 · 1 unpriced'));
  });

  test('/cost report: totals, cache, per model, subagents, side requests, team, quota, API vs wall time', () => {
    let u = addUsage(undefined, { promptTokens: 12_000, completionTokens: 900, cacheReadTokens: 8000, cacheWriteTokens: 1000, costUsd: 0.05, costSource: 'list-price' }, 'claude-x', 'anthropic', false, { remote: true, durationMs: 4000 });
    u = addUsage(u, { promptTokens: 2000, completionTokens: 100, costUsd: 0.004 }, undefined, undefined, true, { byModelKey: 'anthropic/claude-h', remote: true });
    u = addUsage(u, { promptTokens: 3000, completionTokens: 300, costUsd: 0.006 }, undefined, undefined, false, { byModelKey: 'anthropic/claude-x', purpose: 'compaction', remote: true });
    u = addUsage(u, { promptTokens: 100, completionTokens: 1 }, 'gpt-x', 'gw', false, { remote: true });
    u.rateLimit = { remainingTokens: 400, limitTokens: 1000, provider: 'anthropic', at: Date.now() };
    const worker = addUsage(undefined, { promptTokens: 500, completionTokens: 50, costUsd: 0.001 }, 'claude-x', 'anthropic');
    const report = chatCostReport({ usage: u, teamUsage: { w1: worker }, messages: [{ role: 'user', content: 'q' }, { role: 'assistant', content: 'a', meta: { durationMs: 65_000 } }] });
    for (const want of ['**Usage of this chat**', 'cache read 8.0k · write 1.0k', '≥ $0.0600 · 1 unpriced', 'estimated from list prices', '`anthropic/claude-x`', '`anthropic/claude-h`', '`gw/gpt-x`', '**Subagents** (part of the total)', 'compaction 1×', '**Team** (1 worker chat', '40% of the quota left at anthropic', 'API 4s', 'wall 1m 5s']) {
      assert.ok(report.includes(want), `${want} in:\n${report}`);
    }
    assert.strictEqual(usageReport(undefined), 'No model requests in this chat yet.');
    assert.strictEqual(sumUsage([worker, worker])?.requests, 2);
  });
});

suite('Usage accounting: side calls are metered', () => {
  const model = { modelId: 'claude-x', providerId: 'anthropic', id: 'anthropic/claude-x', remote: true, pricing: { input: 3, output: 15 } };
  const reporting: Pick<LLMProvider, 'chat'> & { id: string } = {
    id: 'anthropic',
    async *chat() {
      yield { type: 'usage', promptTokens: 1000 };
      yield { type: 'text', text: 'summary' };
      yield { type: 'usage', promptTokens: 1000, completionTokens: 100 };
      yield { type: 'done' };
    },
  };

  test('a side call inside a run is booked to the chat in scope with its purpose, and recorded in telemetry', async () => {
    const session = { id: 'side-1', usage: undefined as Session['usage'] };
    const { events } = await capture(() =>
      withUsageOwner(sessionUsageOwner(session), async () => {
        await collect(meteredChat(reporting, { model: 'claude-x', messages: [{ role: 'user', content: 'x' }] }, { purpose: 'reviewer', model }));
      })
    );
    assert.strictEqual(session.usage?.requests, 1);
    assert.strictEqual(session.usage?.byPurpose?.reviewer?.requests, 1);
    assert.ok(Math.abs((session.usage?.costUsd ?? 0) - (1000 * 3 + 100 * 15) / 1e6) < 1e-12);
    const m = events.find((e) => e.type === 'model') as Extract<TelemetryEvent, { type: 'model' }>;
    assert.strictEqual(m.purpose, 'reviewer');
    assert.strictEqual(m.sid, 'side-1');
    assert.strictEqual(m.completionTokens, 100);
    assert.strictEqual(m.remote, true);
  });

  test('outside any chat only telemetry records it; owner null never books', async () => {
    const owner = { book: () => assert.fail('must not book') };
    const { events } = await capture(() => withUsageOwner(owner, () => collect(meteredChat(reporting, { model: 'claude-x', messages: [] }, { purpose: 'lm-api', model, owner: null }))));
    assert.strictEqual(events.filter((e) => e.type === 'model').length, 1);
  });

  test('compaction summaries made during a run are booked as compaction', async () => {
    const session = { id: 'side-2', usage: undefined as Session['usage'] };
    const cm = new ContextManager({ compactionThreshold: 0, maxToolOutputChars: 4000 });
    const messages = Array.from({ length: 14 }, (_, i) => ({ role: (i % 2 ? 'assistant' : 'user') as 'user' | 'assistant', content: `message ${i} ${'words '.repeat(40)}` }));
    const provider = { ...reporting, type: 'anthropic', displayName: 'a', baseUrl: 'x', listModels: async () => [], complete: async () => '', healthCheck: async () => true } as unknown as LLMProvider;
    await capture(() => withUsageOwner(sessionUsageOwner(session), () => cm.compact(messages, provider, { ...model, name: 'x', contextWindow: 32_000, maxOutputTokens: 1000, supportsTools: true, supportsVision: false } as ModelInfo, undefined, 4, false)));
    assert.strictEqual(session.usage?.byPurpose?.compaction?.requests, 1, JSON.stringify(session.usage));
  });

  test('completions: reported usage passes through completeViaChat, else it is estimated', async () => {
    const booked: ProviderUsage[] = [];
    const viaChat = { complete: (o: Parameters<typeof completeViaChat>[1]) => completeViaChat(reporting, o) };
    await capture(() => meteredComplete(viaChat, { model: 'claude-x', prompt: 'const a = ', suffix: ';' }, { purpose: 'completion', model, owner: { book: (u) => void booked.push(u) } }));
    assert.strictEqual(booked[0].completionTokens, 100);
    assert.ok(!booked[0].estimated);
    const plain = { complete: async () => 'abcdefgh' };
    await capture(() => meteredComplete(plain, { model: 'q', prompt: 'x'.repeat(40) }, { purpose: 'completion', model: { modelId: 'q', providerId: 'ollama' }, owner: { book: (u) => void booked.push(u) } }));
    assert.strictEqual(booked[1].estimated, true);
    assert.strictEqual(booked[1].completionTokens, 2);
  });
});

suite('Usage accounting: dashboard totals', () => {
  const t0 = Date.now();
  const ev = (e: Partial<Extract<TelemetryEvent, { type: 'model' }>>): TelemetryEvent => ({ type: 'model', t: t0, sid: 's', model: 'm', provider: 'p', mode: 'agent', depth: 0, durationMs: 1000, outcome: 'ok', ...e }) as TelemetryEvent;
  const range = { days: 1, from: t0 - 3_600_000, to: t0 + 1000 };

  test('tokens and cost of retried, aborted and failed requests are booked like the chat books them', () => {
    const s = summarize([ev({ promptTokens: 100, completionTokens: 10, costUsd: 0.01 }), ev({ outcome: 'retry', promptTokens: 50, costUsd: 0.005 }), ev({ outcome: 'aborted', promptTokens: 20, completionTokens: 5, costUsd: 0.002 }), ev({ outcome: 'error' })], range);
    assert.strictEqual(s.totals.promptTokens, 170);
    assert.strictEqual(s.totals.completionTokens, 15);
    assert.ok(Math.abs(s.totals.costUsd - 0.017) < 1e-12);
    assert.strictEqual(s.totals.retries, 1);
    assert.strictEqual(s.totals.modelErrors, 1);
  });

  test('free only when local: an unpriced cloud model is counted as unpriced; cache totals and hit rate per model and day', () => {
    const local = summarize([ev({ promptTokens: 100, completionTokens: 10 })], range);
    assert.strictEqual(local.totals.unpricedCalls, 0, 'local calls are free');
    const cloud = summarize([ev({ model: 'c', provider: 'gw', remote: true, promptTokens: 100, completionTokens: 10 }), ev({ model: 'd', provider: 'claude', remote: true, promptTokens: 1000, cacheReadTokens: 600, cacheWriteTokens: 100, costUsd: 0.003 })], range);
    assert.strictEqual(cloud.totals.unpricedCalls, 1);
    const c = cloud.models.find((m) => m.model === 'c')!;
    assert.strictEqual(c.remote, true);
    assert.strictEqual(c.unpricedCalls, 1);
    assert.strictEqual(c.costUsd, undefined);
    const d = cloud.models.find((m) => m.model === 'd')!;
    assert.strictEqual(d.cacheHitRate, 60);
    assert.strictEqual(cloud.totals.cacheReadTokens, 600);
    assert.strictEqual(cloud.series.reduce((a, x) => a + (x.cacheReadTokens ?? 0), 0), 600);
  });

  test('server generation time (Ollama) is preferred for tok/s', () => {
    const s = summarize([ev({ promptTokens: 10, completionTokens: 100, ttftMs: 500, durationMs: 10_500, genMs: 2000 })], range);
    assert.strictEqual(s.totals.tokPerSec, 50);
  });
});

/** A slice of a webview script, from the line starting with `from` up to (not including) `to`. */
function cut(file: string, from: string, to: string): string {
  const src = fs.readFileSync(path.join(__dirname, '..', '..', file), 'utf8');
  const a = src.indexOf(from);
  const b = src.indexOf(to, a);
  assert.ok(a > 0 && b > a, `${from.trim()} … ${to.trim()} not found in ${file}`);
  return src.slice(a, b);
}

suite('Usage accounting: webview mirrors', () => {
  test('Dashboard Cost tile: free only when local, "Price unknown" for unpriced cloud calls, a lower bound when mixed', () => {
    const sb: Record<string, unknown> = {};
    vm.runInNewContext(`${cut('media/settings.js', '  const fmtN = (n)', '  /** Plain-text dollars for chart titles')}\nout_ = costKpi;`, sb);
    // Arrays from the sandbox belong to another realm: compare them as plain copies.
    const inner = sb.out_ as (t: Record<string, number>, priced: number, spark?: string) => string[];
    const costKpi = (t: Record<string, number>, priced: number, spark?: string) => [...inner(t, priced, spark)];
    assert.deepStrictEqual(costKpi({ modelCalls: 0 }, 0), ['Cost', '—']);
    assert.deepStrictEqual(costKpi({ modelCalls: 5, costUsd: 0 }, 0), ['Cost', 'Free', 'all calls ran locally']);
    const unknown = costKpi({ modelCalls: 5, costUsd: 0, unpricedCalls: 3 }, 0);
    assert.strictEqual(unknown[1], 'Price unknown');
    assert.strictEqual(unknown[4], 'warn');
    const mixed = costKpi({ modelCalls: 5, costUsd: 0.5, unpricedCalls: 2, runs: 1 }, 3, 'S');
    assert.strictEqual(mixed[1], '≥ $0.5000');
    assert.ok(mixed[2].includes('2 unpriced') && mixed[3] === 'S');
    assert.strictEqual(costKpi({ modelCalls: 2, costUsd: 0.25 }, 2)[1], '$0.2500');
  });

  test('chat costText matches the extension\'s costLabel', () => {
    const sb: Record<string, unknown> = {};
    vm.runInNewContext(`${cut('media/chat.js', '  function fmtUsd(v, short)', '  /** The share of the provider')}\nout_ = costText;`, sb);
    const costText = sb.out_ as (u: unknown, short?: boolean) => string;
    for (const u of [{ costUsd: 0.0123 }, { costUsd: 0.0123, unpriced: 2 }, { costUsd: 0.00001, estimated: 1 }, { unpriced: 3 }, {}, { costUsd: 1.234 }]) {
      assert.strictEqual(costText(u), costLabel(u), JSON.stringify(u));
      assert.strictEqual(costText(u, true), costLabel(u, true), JSON.stringify(u));
    }
  });
});

suite('Usage accounting: rate limits', () => {
  teardown(() => resetRateLimits());

  test('headers of both dialects are parsed; quota and reset times', () => {
    const now = 1_000_000;
    const h = (o: Record<string, string>) => ({ get: (k: string) => o[k] ?? null });
    assert.deepStrictEqual(parseRateLimit(h({ 'x-ratelimit-remaining-requests': '3', 'x-ratelimit-limit-requests': '60', 'x-ratelimit-reset-requests': '1m30s' }), now), { remainingRequests: 3, limitRequests: 60, resetAt: now + 90_000 });
    assert.strictEqual(parseRateLimit(h({}), now), undefined);
    assert.strictEqual(parseReset('250ms', now), now + 250);
    assert.strictEqual(parseReset('2', now), now + 2000);
    assert.ok(nearlyExhausted({ remainingRequests: 1 }));
    assert.ok(nearlyExhausted({ remainingTokens: 10, limitTokens: 10_000 }));
    assert.ok(!nearlyExhausted({ remainingTokens: 5000, limitTokens: 10_000 }));
  });

  test('workers wait for the reset when the quota is nearly used up, and not otherwise', async () => {
    noteRateLimit('p', { remainingRequests: 50, limitRequests: 60 });
    assert.strictEqual(await waitForQuota('p'), 0);
    noteRateLimit('p', { remainingRequests: 0, limitRequests: 60, resetAt: Date.now() + 120 });
    const t = Date.now();
    const waited = await waitForQuota('p');
    assert.ok(waited > 0 && Date.now() - t >= 90, `waited ${waited}`);
    assert.strictEqual(rateLimitOf('p'), undefined, 'the stale snapshot is dropped after the reset');
  });
});

suite('Usage accounting: budgets', function () {
  this.timeout(60_000);
  const cfg = () => vscode.workspace.getConfiguration('localpilot');
  let healing: unknown;
  suiteSetup(async () => {
    healing = cfg().inspect('healing.enabled')?.globalValue;
    await cfg().update('healing.enabled', false, vscode.ConfigurationTarget.Global);
  });
  suiteTeardown(async () => {
    await cfg().update('healing.enabled', healing, vscode.ConfigurationTarget.Global);
  });

  test('budgetCheck warns once at 80% and stops at the limit', () => {
    const warned = new Set<string>();
    assert.deepStrictEqual(budgetCheck({ maxCostUsdPerRun: 1 }, { tokens: 0, costUsd: 0.5 }, 0.5, warned), {});
    assert.ok(budgetCheck({ maxCostUsdPerRun: 1 }, { tokens: 0, costUsd: 0.85 }, 0.85, warned).warn?.includes('85%'));
    assert.deepStrictEqual(budgetCheck({ maxCostUsdPerRun: 1 }, { tokens: 0, costUsd: 0.9 }, 0.9, warned), {}, 'warned once');
    assert.ok(budgetCheck({ maxTokensPerRun: 1000 }, { tokens: 1200, costUsd: 0 }, 0, warned).stop?.includes('maxTokensPerRun'));
    assert.ok(budgetCheck({ maxCostUsdPerChat: 2 }, { tokens: 0, costUsd: 0 }, 2.5, new Set()).stop?.includes('this chat'));
    assert.deepStrictEqual(budgetCheck({ maxCostUsdPerRun: 0 }, { tokens: 9e9, costUsd: 9e9 }, 9e9, new Set()), {}, '0 = off');
    assert.strictEqual(exitCodeFor({ error: 'Budget reached', errorKind: 'budget' }), 6);
    assert.strictEqual(finishReasonFor({ error: 'Budget reached', errorKind: 'budget' }), 'budget');
  });

  test('a run stops at its budget with a clear message, after a warning at 80%; the answer carries the turn usage', async () => {
    const model: ModelInfo = { id: 'fake/priced', providerId: 'fake', modelId: 'priced', name: 'priced', contextWindow: 1_000_000, maxOutputTokens: 1024, supportsTools: true, supportsVision: false, remote: true, pricing: { input: 1, output: 1 } };
    let calls = 0;
    const p: LLMProvider = {
      id: 'fake', type: 'openai', displayName: 'Fake', baseUrl: 'http://127.0.0.1:9', listModels: async () => [model], complete: async () => '', healthCheck: async () => true,
      async *chat(_o: ChatRequestOptions) {
        calls++;
        yield { type: 'tool_call', call: { id: `c${calls}`, name: 'tick', arguments: JSON.stringify({ n: calls }) } };
        // $0.85 per request at $1 per 1M tokens.
        yield { type: 'usage', promptTokens: 850_000, completionTokens: 0 };
        yield { type: 'done', finishReason: 'tool_calls' };
      },
    };
    const tick: Tool = { readOnly: true, definition: { name: 'tick', description: 'tick', parameters: { type: 'object', properties: { n: { type: 'number' } } } }, execute: async () => ({ content: 'ok' }) };
    const registry = new ToolRegistry();
    registry.registerAll([tick]);
    const providers = new ProviderRegistry(log);
    Object.assign(providers, { route: async () => ({ provider: p, model }), residentModels: async () => new Set<string>(), markUnresponsive: () => undefined });
    const runner = new AgentRunner(providers, registry, new SkillManager(log), new WorkspaceContext(log), log);
    const now = Date.now();
    const session: Session = { id: `b-${now.toString(36)}`, title: 't', createdAt: now, updatedAt: now, model: model.id, mode: 'agent', messageCount: 0, messages: [], contextTokens: 0, compactions: 0, attachments: [], todos: [], workingSet: [] };
    const events: AgentEvent[] = [];
    try {
      await runner.run({ session, userMessage: { role: 'user', content: 'Keep ticking.' }, emit: (e) => events.push(e), signal: new AbortController().signal, requestApproval: async () => true, unattended: true, scratch: true, budget: { maxCostUsdPerRun: 1 } });
    } finally {
      providers.dispose();
      registry.dispose();
    }
    const budget = events.filter((e) => e.type === 'budget').map((e) => e.payload as { level: string; message: string });
    assert.deepStrictEqual(budget.map((b) => b.level), ['warn', 'stop']);
    assert.strictEqual(calls, 2, 'no request after the limit');
    const err = events.find((e) => e.type === 'error')?.payload as { kind?: string; message?: string };
    assert.strictEqual(err?.kind, 'budget');
    assert.ok(err?.message?.includes('maxCostUsdPerRun'), err?.message);
    const last = session.messages[session.messages.length - 1];
    assert.ok(last.meta?.error?.startsWith('Budget reached'));
    assert.strictEqual(last.meta?.usage?.requests, 2);
    assert.ok(Math.abs((last.meta?.usage?.costUsd ?? 0) - 1.7) < 1e-9);
  });
});
