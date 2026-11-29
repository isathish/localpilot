// Metering for model requests made outside the agent loop's own turns (compaction summaries, the auto-mode reviewer,
// memory, inline edits, ghost text, the VS Code LM bridge): every one is booked to the chat it was made for, when
// there is one, and always recorded as a telemetry `model` event tagged with its purpose.
import { AsyncLocalStorage } from 'async_hooks';
import { estimateMessagesTokens, estimateTokens, estimateToolsTokens } from '../context/tokenizer';
import { recordTelemetry } from '../telemetry/catalog';
import { ChatRequestOptions, CompletionRequestOptions, LLMProvider, ModelPricing, ProviderUsage, StreamEvent, UsageExtra, UsagePurpose } from '../types';
import { withCost } from './pricing';
import { noteRateLimit } from './rateLimits';

/** Who pays for a request: books it into a chat's usage. */
export interface UsageOwner {
  sid?: string;
  mode?: string;
  depth?: number;
  book(u: ProviderUsage, model: string, provider: string, extra: UsageExtra): void;
}

const scope = new AsyncLocalStorage<UsageOwner>();

/** Runs `fn` with `owner` as the chat that side calls made inside it (at any await depth) are booked to. */
export function withUsageOwner<T>(owner: UsageOwner, fn: () => T): T {
  return scope.run(owner, fn);
}

/** The chat side calls made here are booked to, if any. */
export function currentUsageOwner(): UsageOwner | undefined {
  return scope.getStore();
}

/** The model a metered request goes to: enough to price it and say whether it left the machine. */
export interface MeterModel {
  modelId: string;
  providerId: string;
  /** `provider/model`, for the prompt calibration. */
  id?: string;
  pricing?: ModelPricing;
  remote?: boolean;
}

export interface MeterOptions {
  purpose: UsagePurpose;
  model: MeterModel;
  /** Books to this chat instead of the one in scope; `null` books to none (telemetry only). */
  owner?: UsageOwner | null;
  /** Telemetry session id when no owner has one. */
  sid?: string;
}

let promptScale: (modelId: string) => number = () => 1;

/** The context manager's calibration of the token estimate per model (set by it; 1 until then). */
export function setPromptScale(fn: (modelId: string) => number): void {
  promptScale = fn;
}

/** Copies the defined fields of a usage event over the earlier ones of the same request (Anthropic sends input first, output last). */
export function mergeUsage(prev: ProviderUsage | undefined, ev: ProviderUsage & { type?: string }): ProviderUsage {
  const out: ProviderUsage = { ...prev };
  for (const [k, v] of Object.entries(ev)) {
    if (k !== 'type' && v !== undefined) {
      (out as Record<string, unknown>)[k] = v;
    }
  }
  return out;
}

/** Usage for a request the server reported none for: the calibrated prompt estimate and a quarter of the streamed characters. */
export function estimatedUsage(promptTokens: number, outputChars: number): ProviderUsage {
  return { promptTokens: Math.max(0, Math.round(promptTokens)), completionTokens: Math.ceil(Math.max(0, outputChars) / 4), estimated: true };
}

/** The calibrated estimate of a chat request's prompt. */
export function estimatePrompt(opts: Pick<ChatRequestOptions, 'messages' | 'tools'>, modelKey?: string): number {
  const raw = estimateMessagesTokens(opts.messages) + (opts.tools?.length ? estimateToolsTokens(opts.tools) : 0);
  return Math.round(raw * (modelKey ? promptScale(modelKey) : 1));
}

type Outcome = 'ok' | 'error' | 'aborted';

function finish(m: MeterOptions, got: ProviderUsage | undefined, fallback: () => ProviderUsage | undefined, outcome: Outcome, startedAt: number, firstAt: number | undefined, reason?: string): void {
  try {
    const u = got ?? fallback();
    const priced = withCost(u, m.model);
    const owner = m.owner === null ? undefined : (m.owner ?? scope.getStore());
    const durationMs = Date.now() - startedAt;
    if (priced && owner) {
      owner.book(priced, m.model.modelId, m.model.providerId, { remote: !!m.model.remote, purpose: m.purpose, durationMs });
    }
    recordTelemetry({
      type: 'model',
      sid: owner?.sid ?? m.sid ?? '',
      model: m.model.modelId,
      provider: m.model.providerId,
      mode: owner?.mode ?? m.purpose,
      depth: owner?.depth ?? 0,
      purpose: m.purpose,
      promptTokens: priced?.promptTokens,
      completionTokens: priced?.completionTokens,
      cacheReadTokens: priced?.cacheReadTokens,
      cacheWriteTokens: priced?.cacheWriteTokens,
      reasoningTokens: priced?.reasoningTokens,
      costUsd: priced?.costUsd,
      ...(m.model.remote ? { remote: true } : {}),
      ...(priced?.estimated ? { estimated: true } : {}),
      ttftMs: firstAt ? firstAt - startedAt : undefined,
      genMs: priced?.genMs,
      durationMs,
      outcome,
      reason,
    });
  } catch {
    // metering never breaks the request
  }
}

/** `provider.chat` with its usage booked and recorded; the events pass through unchanged. */
export async function* meteredChat(provider: Pick<LLMProvider, 'chat'> & { id?: string }, opts: ChatRequestOptions, m: MeterOptions): AsyncGenerator<StreamEvent> {
  const startedAt = Date.now();
  let usage: ProviderUsage | undefined;
  let chars = 0;
  let firstAt: number | undefined;
  let outcome: Outcome = 'ok';
  let reason: string | undefined;
  try {
    for await (const ev of provider.chat(opts)) {
      if (ev.type === 'usage') {
        usage = mergeUsage(usage, ev);
      } else if (ev.type === 'text' || ev.type === 'thinking') {
        chars += ev.text.length;
        firstAt ??= Date.now();
      } else if (ev.type === 'tool_call') {
        chars += ev.call.name.length + ev.call.arguments.length;
        firstAt ??= Date.now();
      } else if (ev.type === 'ratelimit') {
        const { type: _t, ...info } = ev;
        noteRateLimit(m.model.providerId, info);
      }
      yield ev;
    }
  } catch (e) {
    outcome = opts.signal?.aborted ? 'aborted' : 'error';
    reason = e instanceof Error ? e.message.slice(0, 120) : String(e).slice(0, 120);
    throw e;
  } finally {
    // A request that failed before anything came back used (almost) nothing: only one that produced output is estimated.
    finish(m, usage, () => (outcome === 'ok' || chars ? estimatedUsage(estimatePrompt(opts, m.model.id), chars) : undefined), outcome, startedAt, firstAt, reason);
  }
}

/** `provider.complete` with its usage booked and recorded (estimated when the server does not report it). */
export async function meteredComplete(provider: Pick<LLMProvider, 'complete'>, opts: CompletionRequestOptions, m: MeterOptions): Promise<string> {
  const startedAt = Date.now();
  let usage: ProviderUsage | undefined;
  let out = '';
  let outcome: Outcome = 'ok';
  let reason: string | undefined;
  try {
    out = await provider.complete({
      ...opts,
      onUsage: (u) => {
        usage = mergeUsage(usage, u);
        opts.onUsage?.(u);
      },
    });
    return out;
  } catch (e) {
    outcome = opts.signal?.aborted ? 'aborted' : 'error';
    reason = e instanceof Error ? e.message.slice(0, 120) : String(e).slice(0, 120);
    throw e;
  } finally {
    const prompt = () => Math.round((estimateTokens(opts.prompt) + estimateTokens(opts.suffix ?? '')) * (m.model.id ? promptScale(m.model.id) : 1));
    finish(m, usage, () => (outcome === 'ok' ? estimatedUsage(prompt(), out.length) : undefined), outcome, startedAt, undefined, reason);
  }
}

/** Collects the text of a metered chat request (side calls that only want the answer). */
export async function meteredText(provider: Pick<LLMProvider, 'chat'>, opts: ChatRequestOptions, m: MeterOptions, onDelta?: (t: string) => void): Promise<string> {
  let out = '';
  for await (const ev of meteredChat(provider, opts, m)) {
    if (ev.type === 'text') {
      out += ev.text;
      onDelta?.(ev.text);
    }
  }
  return out;
}
