import { HttpError } from '../providers/http';
import { StreamEvent } from '../types';

/** Why a model request failed, used to decide whether and how to retry. */
export type ModelFailure = 'network' | 'server' | 'overload' | 'ratelimit' | 'overflow' | 'stall' | 'toolcall' | 'auth' | 'quota' | 'unroutable' | 'other';

export class ModelStallError extends Error {
  constructor(public readonly phase: 'first-token' | 'mid-stream', seconds: number) {
    super(phase === 'first-token' ? `The model produced nothing for ${seconds}s` : `The model stopped responding mid-answer (${seconds}s without output)`);
  }
}

const OVERFLOW = /context (length|window|size)|too (long|large|many tokens)|exceeds? .*(limit|maximum|context)|maximum context|prompt is too long|input length|num_ctx|token limit|reduce the length/i;
const UNROUTABLE = /no (eligible|available|healthy|matching|valid) (route|provider|account|target|deployment|connection)s?|no providers? (are |is )?(configured|connected|available)|all (providers|accounts|targets|routes) (failed|exhausted|unavailable)|no deployments? available|invalid model name passed in model=/i;
const QUOTA = /insufficient_quota|exceeded your current quota|quota exceeded|credit balance is too low|billing|payment required|out of credits|no credits|insufficient (credits|balance|funds)|(?:does not|doesn't|do not|don't) have (?:any |enough )?credits|requires more credits|credit limit|reached your [\w\s-]{0,40}quota/i;
/** A rejected key that some APIs answer with 400 rather than 401 (Gemini, xAI) or 403. */
const BAD_KEY = /api key not valid|API_KEY_INVALID|invalid[ _-]api[ _-]?key|incorrect api key|invalid x-api-key|invalid authentication|unauthenticated|no auth credentials/i;
/** The server ran out of memory loading or running the model (Ollama, llama.cpp, vLLM): retrying unchanged rarely helps. */
const OVERLOAD = /out of memory|\bOOM\b|CUDA error|failed to allocate|requires more system memory|insufficient memory|llama runner process has terminated/i;
const NETWORK = /No local models found|ECONNRESET|ECONNREFUSED|ETIMEDOUT|EPIPE|EAI_AGAIN|ENOTFOUND|socket hang up|fetch failed|network|terminated|aborted|other side closed|UND_ERR/i;

export function classifyModelError(e: unknown): ModelFailure {
  if (e instanceof ModelStallError) {
    return 'stall';
  }
  if (e instanceof HttpError) {
    // A 429 that says when to try again within a couple of minutes is a per-minute limit, even when worded as a quota
    // (Gemini: "You exceeded your current quota … Please retry in 41s"; LiteLLM: "No deployments available … Try again in 60 seconds").
    const shortWait = e.status === 429 && e.retryAfterMs !== undefined && e.retryAfterMs <= 120_000;
    // OpenAI's "Request too large for gpt-4o … on tokens per min (TPM)": one request above the per-minute budget; only
    // a smaller request can pass, so it is handled like an overflow (compaction), not retried as it is.
    if (e.status === 429 && /request too large/i.test(e.body)) {
      return 'overflow';
    }
    // Out of credits or quota is also sent as 429 (OpenAI) or 400/402 (Anthropic): waiting does not help. 402 is
    // always billing (OpenRouter "requires more credits", Together "credit limit exceeded", DeepSeek "Insufficient Balance").
    if (e.status === 402 || (QUOTA.test(e.body) && !shortWait && (e.status === 429 || e.status === 400 || e.status === 403))) {
      return 'quota';
    }
    // A gateway (OmniRoute, LiteLLM) that is up but has no upstream it may send this model to: not worth retrying.
    if (UNROUTABLE.test(e.body) && !shortWait) {
      return 'unroutable';
    }
    if (e.status === 429) {
      return 'ratelimit';
    }
    if (e.status === 401 || (e.status === 403 && /api[ _-]?key|auth|permission|forbidden|unauthori[sz]ed/i.test(e.body)) || ((e.status === 400 || e.status === 403) && BAD_KEY.test(e.body))) {
      return 'auth';
    }
    if (OVERFLOW.test(e.body)) {
      return 'overflow';
    }
    // Ollama's parser rejected the tool call the model generated (gpt-oss does this now and then): the model, not the server, should retry.
    if (/error parsing tool call/i.test(e.body)) {
      return 'toolcall';
    }
    if (e.status >= 500 && OVERLOAD.test(e.body)) {
      return 'overload';
    }
    if (e.status >= 500 || e.status === 408) {
      return 'server';
    }
    return 'other';
  }
  const msg = e instanceof Error ? `${e.message} ${(e as { cause?: { message?: string; code?: string } }).cause?.message ?? ''} ${(e as { cause?: { code?: string } }).cause?.code ?? ''}` : String(e);
  // Errors sent inside the stream as plain text. The tool-call check comes first: its message quotes the model's raw output.
  if (/error parsing tool call/i.test(msg)) {
    return 'toolcall';
  }
  if (QUOTA.test(msg)) {
    return 'quota';
  }
  if (UNROUTABLE.test(msg)) {
    return 'unroutable';
  }
  // Before the overflow check: "rate limit exceeded" would otherwise read as a limit the prompt exceeds.
  if (/rate.?limit|too many requests/i.test(msg)) {
    return 'ratelimit';
  }
  if (OVERFLOW.test(msg)) {
    return 'overflow';
  }
  if (OVERLOAD.test(msg)) {
    return 'overload';
  }
  if (/overloaded|internal server error|service unavailable|bad gateway/i.test(msg)) {
    return 'server';
  }
  if (NETWORK.test(msg)) {
    return 'network';
  }
  return 'other';
}

/** `overload` stays transient here so the legacy path keeps retrying OOM 500s as before; the healing policy treats it as environmental. */
export const isTransient = (k: ModelFailure): boolean => k === 'network' || k === 'server' || k === 'overload' || k === 'ratelimit' || k === 'stall';

/**
 * How long to wait before retry `attempt` (1-based). Rate limits wait as long as the server asks (cloud APIs usually
 * want seconds, not milliseconds), or 5 s, 10 s… when it does not say; capped so a run never sits idle for minutes.
 */
export function retryDelayMs(kind: ModelFailure, e: unknown, attempt: number, backoff: readonly number[]): number {
  const base = backoff[Math.min(attempt - 1, backoff.length - 1)];
  if (kind !== 'ratelimit') {
    return base;
  }
  const asked = e instanceof HttpError ? e.retryAfterMs : undefined;
  return Math.min(60_000, Math.max(base, asked ?? 5_000 * attempt));
}

/** Longest wait between two retries of a model request that we choose ourselves (a server's Retry-After may ask for more). */
export const MODEL_RETRY_MAX_MS = 20_000;

/** Spread of the random jitter on retry waits we choose ourselves: ±25 %, so parallel workers do not retry in lockstep. */
export const RETRY_JITTER = 0.25;

/**
 * Wait before retry `attempt` (1-based) of a failed model request: exponential from 800 ms (0.8, 1.6, 3.2, 6.4, 12.8 s)
 * up to {@link MODEL_RETRY_MAX_MS}, each with ±25 % random jitter (`random` returns [0, 1); 0.5 means none). A server
 * that says how long to wait (Retry-After on a 429 or 503) is honoured exactly, up to a minute; a rate limit without
 * one waits at least 5 s per attempt.
 */
export function modelRetryDelayMs(kind: ModelFailure, e: unknown, attempt: number, random: () => number = Math.random): number {
  const base = Math.min(MODEL_RETRY_MAX_MS, 800 * 2 ** Math.max(0, attempt - 1));
  const asked = e instanceof HttpError ? e.retryAfterMs : undefined;
  if (asked !== undefined && asked > 0) {
    return Math.min(60_000, Math.max(base, asked));
  }
  const wait = kind === 'ratelimit' ? Math.min(MODEL_RETRY_MAX_MS, Math.max(base, 5_000 * attempt)) : base;
  const r = random();
  const factor = 1 + (Math.min(1, Math.max(0, Number.isFinite(r) ? r : 0.5)) * 2 - 1) * RETRY_JITTER;
  return Math.max(1, Math.round(Math.min(MODEL_RETRY_MAX_MS, wait * factor)));
}

/** One-line, actionable wording for the chat; the raw message stays in the log. */
/** An HTTP 4xx the classifier could not name (unsupported API, unknown model or deployment): the provider is up but refuses this request. */
export function isRejectedRequest(kind: ModelFailure, e: unknown): boolean {
  return kind === 'other' && e instanceof HttpError && e.status >= 400 && e.status < 500;
}

export function describeModelError(kind: ModelFailure, raw: string, modelName: string): string {
  const detail = raw.replace(/^HTTP \d+ from \S+:\s*/, '').replace(/\s+/g, ' ').trim().slice(0, 240);
  switch (kind) {
    case 'network':
      return `Could not reach the model server for ${modelName}. Check that it is running (Settings → Providers → Check all connections) and try again.${detail ? ` (${detail})` : ''}`;
    case 'server':
      return `The model server returned an error for ${modelName}. It may be out of memory or restarting — try again, or pick a smaller model.${detail ? ` (${detail})` : ''}`;
    case 'overload':
      return `The model server ran out of memory running ${modelName}. Close other models or apps, lower the context window in Settings → Models, or pick a smaller model.${detail ? ` (${detail})` : ''}`;
    case 'ratelimit':
      return `The server is rate limiting requests for ${modelName}. Wait a moment and try again.${detail ? ` (${detail})` : ''}`;
    case 'auth':
      return `The provider rejected the API key for ${modelName}. Set a valid key in Settings → Providers (or \`localpilot providers key <id>\` in the terminal).${detail ? ` (${detail})` : ''}`;
    case 'unroutable':
      return `The gateway serving ${modelName} has no provider it can send this request to. Connect a provider in its dashboard (OmniRoute: Providers; LiteLLM: model_list in its config), or pick a specific model instead of an automatic route.${detail ? ` (${detail})` : ''}`;
    case 'quota':
      return `The provider says the account behind ${modelName} is out of credits or quota. Add credits or raise the limit with the provider, or pick another model.${detail ? ` (${detail})` : ''}`;
    case 'overflow':
      if (/tokens per min|\bTPM\b/i.test(raw)) {
        return `One request for ${modelName} is larger than the account's tokens-per-minute limit, even after compacting. Start a new chat, raise the limit with the provider, or pick another model.${detail ? ` (${detail})` : ''}`;
      }
      return `The conversation no longer fits ${modelName}'s context window even after compacting. Start a new chat, raise the context window in Settings → Models, or pick a model with a larger window.`;
    case 'stall':
      return `${modelName} stopped responding. ${detail}. The request was cancelled — try again; if it keeps happening, the model may be too large for this machine.`;
    default: {
      // Ollama and llama.cpp: the chosen model is not on this server (removed, or set as a default on another machine).
      // The body may be JSON, with the quotes escaped: {"error":"model \"llama3\" not found, try pulling it first"}.
      const missing = /model \\?['"]?([^'"\\\s]+)\\?['"]? not found/i.exec(raw)?.[1];
      if (missing) {
        return `The model ${missing} is not installed on its server. Install it (Settings → Models → Model gallery), or pick another model.`;
      }
      if (/only supported in v1\/responses|responses api only/i.test(raw)) {
        return `${modelName} is served only through OpenAI's Responses API, which LocalPilot does not use. Pick another model.${detail ? ` (${detail})` : ''}`;
      }
      return detail || raw;
    }
  }
}

export interface WatchdogOptions {
  /** Max wait for the first event (local models can take a while to load and prefill). */
  firstTokenMs: number;
  /** The first-token limit right now, measured from the request's start; read again when the timer fires, so "Keep waiting" can extend it. */
  firstTokenLimit?: () => number;
  /** Max silence between events once streaming has started. */
  idleMs: number;
  /** Called every second while waiting for the first event, with the seconds elapsed. */
  onWaiting?: (seconds: number) => void;
  /** Cancels the underlying request when a stall is detected. */
  abort: () => void;
}

/**
 * Wraps a provider stream with stall detection: rejects with ModelStallError when nothing arrives for
 * `firstTokenMs` (before any output) or `idleMs` (after), aborting the request so the server frees the slot.
 */
export async function* withWatchdog(stream: AsyncIterable<StreamEvent>, opts: WatchdogOptions): AsyncGenerator<StreamEvent> {
  const it = stream[Symbol.asyncIterator]();
  let seen = false;
  const started = Date.now();
  try {
    while (true) {
      const limit = seen ? opts.idleMs : opts.firstTokenMs;
      let timer: NodeJS.Timeout | undefined;
      let ticker: NodeJS.Timeout | undefined;
      const stalled = new Promise<never>((_, reject) => {
        const fire = () => {
          if (!seen && opts.firstTokenLimit) {
            const left = opts.firstTokenLimit() - (Date.now() - started);
            if (left > 0) {
              timer = setTimeout(fire, Math.min(left, 2 ** 31 - 1));
              return;
            }
          }
          opts.abort();
          reject(new ModelStallError(seen ? 'mid-stream' : 'first-token', Math.round((seen ? limit : opts.firstTokenLimit?.() ?? limit) / 1000)));
        };
        timer = setTimeout(fire, Math.min(limit, 2 ** 31 - 1));
        if (!seen && opts.onWaiting) {
          ticker = setInterval(() => opts.onWaiting?.(Math.round((Date.now() - started) / 1000)), 1000);
        }
      });
      let next: IteratorResult<StreamEvent>;
      try {
        next = await Promise.race([it.next(), stalled]);
      } finally {
        clearTimeout(timer);
        clearInterval(ticker);
      }
      if (next.done) {
        return;
      }
      if (next.value.type === 'text' || next.value.type === 'thinking' || next.value.type === 'tool_call' || next.value.type === 'tool_call_start') {
        seen = true;
      }
      yield next.value;
    }
  } finally {
    await it.return?.().catch(() => undefined);
  }
}

/**
 * Calls `fn` when `signal` aborts and returns the function that removes the listener. Call it when the work ends:
 * a run's signal lives as long as the run, and listeners left on it pile up (MaxListenersExceeded) and keep their
 * closures — a child process and all its output — in memory.
 */
export function onAbort(signal: AbortSignal | undefined, fn: () => void): () => void {
  if (!signal) {
    return () => undefined;
  }
  // An already-aborted signal never fires 'abort' again, so run the handler — in a microtask, because callers
  // usually declare what the handler touches (`const off = onAbort(…)`, a timer) after this call returns.
  if (signal.aborted) {
    queueMicrotask(fn);
    return () => undefined;
  }
  signal.addEventListener('abort', fn, { once: true });
  return () => signal.removeEventListener('abort', fn);
}

export const sleep = (ms: number, signal?: AbortSignal): Promise<void> =>
  new Promise((resolve) => {
    if (signal?.aborted) {
      return resolve();
    }
    const t = setTimeout(() => {
      off();
      resolve();
    }, ms);
    const off = onAbort(signal, () => {
      clearTimeout(t);
      resolve();
    });
  });

/** Stable key for "the same tool call again" detection. */
export function callKey(name: string, args: Record<string, unknown>): string {
  const sorted = Object.keys(args)
    .sort()
    .map((k) => `${k}=${JSON.stringify(args[k])}`)
    .join('&');
  return `${name}?${sorted}`;
}
