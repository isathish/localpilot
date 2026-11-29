import { RateLimitInfo } from '../types';

/**
 * Quota left at each provider, from the rate-limit headers of its last successful response (OpenAI-style
 * `x-ratelimit-*`, Anthropic `anthropic-ratelimit-*`). Parallel subagents and workers wait for the reset when it is
 * nearly used up, instead of all failing with 429s at once.
 */
const latest = new Map<string, RateLimitInfo & { at: number }>();

const int = (v: string | null): number | undefined => {
  if (v === null || v.trim() === '') {
    return undefined;
  }
  const n = Number(v);
  return Number.isFinite(n) && n >= 0 ? n : undefined;
};

/** `1s`, `6m0s`, `250ms`, `2.5` (seconds), or an RFC 3339 date → epoch ms. */
export function parseReset(v: string | null, now = Date.now()): number | undefined {
  if (!v) {
    return undefined;
  }
  const s = v.trim();
  if (/^\d+(\.\d+)?$/.test(s)) {
    return now + Number(s) * 1000;
  }
  const parts = [...s.matchAll(/(\d+(?:\.\d+)?)(ms|h|m|s)/g)];
  if (parts.length && parts.map((p) => p[0]).join('') === s) {
    const ms = parts.reduce((a, [, n, u]) => a + Number(n) * (u === 'ms' ? 1 : u === 's' ? 1000 : u === 'm' ? 60_000 : 3_600_000), 0);
    return now + ms;
  }
  const at = Date.parse(s);
  return Number.isFinite(at) ? at : undefined;
}

/** The quota the headers of a response report; undefined when they carry none. */
export function parseRateLimit(h: Pick<Headers, 'get'>, now = Date.now()): RateLimitInfo | undefined {
  const out: RateLimitInfo = {
    remainingRequests: int(h.get('x-ratelimit-remaining-requests')) ?? int(h.get('anthropic-ratelimit-requests-remaining')),
    limitRequests: int(h.get('x-ratelimit-limit-requests')) ?? int(h.get('anthropic-ratelimit-requests-limit')),
    remainingTokens: int(h.get('x-ratelimit-remaining-tokens')) ?? int(h.get('anthropic-ratelimit-tokens-remaining')) ?? int(h.get('anthropic-ratelimit-input-tokens-remaining')),
    limitTokens: int(h.get('x-ratelimit-limit-tokens')) ?? int(h.get('anthropic-ratelimit-tokens-limit')) ?? int(h.get('anthropic-ratelimit-input-tokens-limit')),
    resetAt:
      parseReset(h.get('x-ratelimit-reset-tokens'), now) ??
      parseReset(h.get('anthropic-ratelimit-tokens-reset'), now) ??
      parseReset(h.get('anthropic-ratelimit-input-tokens-reset'), now) ??
      parseReset(h.get('x-ratelimit-reset-requests'), now) ??
      parseReset(h.get('anthropic-ratelimit-requests-reset'), now),
  };
  const clean = Object.fromEntries(Object.entries(out).filter(([, v]) => v !== undefined)) as RateLimitInfo;
  return clean.remainingRequests !== undefined || clean.remainingTokens !== undefined ? clean : undefined;
}

export function noteRateLimit(providerId: string, info: RateLimitInfo, now = Date.now()): void {
  latest.set(providerId, { ...info, at: now });
}

export function rateLimitOf(providerId: string): (RateLimitInfo & { at: number }) | undefined {
  return latest.get(providerId);
}

/** The smaller share of the request and token quota still left, 0–100; undefined without limits. */
export function quotaLeftPct(r: RateLimitInfo | undefined): number | undefined {
  if (!r) {
    return undefined;
  }
  const shares: number[] = [];
  if (r.remainingRequests !== undefined && r.limitRequests) {
    shares.push((r.remainingRequests / r.limitRequests) * 100);
  }
  if (r.remainingTokens !== undefined && r.limitTokens) {
    shares.push((r.remainingTokens / r.limitTokens) * 100);
  }
  return shares.length ? Math.max(0, Math.min(100, Math.round(Math.min(...shares)))) : undefined;
}

/** The quota is (almost) used up: at most one request, or under 2% of the tokens, left. */
export function nearlyExhausted(r: RateLimitInfo | undefined): boolean {
  if (!r) {
    return false;
  }
  if (r.remainingRequests !== undefined && r.remainingRequests <= 1) {
    return true;
  }
  return r.remainingTokens !== undefined && (r.remainingTokens === 0 || (!!r.limitTokens && r.remainingTokens / r.limitTokens < 0.02));
}

/**
 * Waits until the provider's quota resets when the last response said it is nearly used up (at most `maxMs`).
 * Resolves the time waited; 0 when there was no need (or the reset time passed already).
 */
export async function waitForQuota(providerId: string, signal?: AbortSignal, onWait?: (ms: number) => void, maxMs = 60_000, now = Date.now()): Promise<number> {
  const r = latest.get(providerId);
  if (!r || !nearlyExhausted(r) || !r.resetAt || r.resetAt <= now) {
    return 0;
  }
  const ms = Math.min(maxMs, r.resetAt - now);
  onWait?.(ms);
  await new Promise<void>((resolve) => {
    const t = setTimeout(done, ms);
    function done() {
      clearTimeout(t);
      signal?.removeEventListener('abort', done);
      resolve();
    }
    signal?.addEventListener('abort', done, { once: true });
  });
  // Waited for the reset: the old snapshot no longer applies.
  if (latest.get(providerId) === r) {
    latest.delete(providerId);
  }
  return ms;
}

/** Tests: forget every snapshot. */
export function resetRateLimits(): void {
  latest.clear();
}
