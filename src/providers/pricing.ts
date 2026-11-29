import { ModelInfo, ModelPricing, PriceTier, ProviderUsage } from '../types';

/** The prices that apply to a prompt of `promptTokens` tokens: the highest long-context tier it is above, else the base. */
export function priceFor(p: ModelPricing, promptTokens: number): { input: number; output: number; cacheRead?: number; cacheWrite?: number } {
  let best: PriceTier | undefined;
  for (const t of p.tiers ?? []) {
    if (promptTokens > t.above && (!best || t.above > best.above)) {
      best = t;
    }
  }
  return best ?? p;
}

/**
 * Cost of one request in US dollars. A cost the provider reported (OpenRouter) wins; otherwise it is computed from the
 * model's per-1M prices, with `promptTokens` counting the whole input (cached parts included):
 * (input − cacheRead − cacheWrite) × input + output × output + cacheRead × cacheRead + cacheWrite × cacheWrite.
 * A prompt above a long-context tier's threshold is billed entirely at that tier's prices.
 * Undefined when the price is unknown, which includes every local model.
 */
export function costOf(usage: ProviderUsage | undefined, model: Pick<ModelInfo, 'pricing'> | undefined): number | undefined {
  if (!usage) {
    return undefined;
  }
  if (typeof usage.costUsd === 'number' && Number.isFinite(usage.costUsd)) {
    return usage.costUsd;
  }
  const base = model?.pricing;
  if (!base) {
    return undefined;
  }
  const n = (v: number | undefined) => (typeof v === 'number' && Number.isFinite(v) && v > 0 ? v : 0);
  const p = priceFor(base, n(usage.promptTokens));
  const read = n(usage.cacheReadTokens);
  const write = n(usage.cacheWriteTokens);
  const input = Math.max(0, n(usage.promptTokens) - read - write);
  const cost = input * p.input + n(usage.completionTokens) * p.output + read * (p.cacheRead ?? p.input) + write * (p.cacheWrite ?? p.input * 1.25);
  return cost / 1_000_000;
}

/** The usage with its cost filled in when the provider did not report one and the model's price is known, and where it came from. */
export function withCost(usage: ProviderUsage | undefined, model: Pick<ModelInfo, 'pricing'> | undefined): ProviderUsage | undefined {
  if (!usage) {
    return usage;
  }
  if (usage.costUsd !== undefined) {
    return usage.costSource ? usage : { ...usage, costSource: 'provider' };
  }
  const costUsd = costOf(usage, model);
  return costUsd === undefined ? usage : { ...usage, costUsd, costSource: 'list-price' };
}

/**
 * Dollars: `$0.0123` (under $1), `$1.40`, `<$0.0001`. `short` (status lines, lists) rounds to cents: `$0.02`, `<$0.01`.
 * The one formatter behind every cost LocalPilot shows (chat.js and settings.js carry a copy, `fmtUsd`).
 */
export function formatUsd(v: number, short = false): string {
  if (!Number.isFinite(v)) {
    return '';
  }
  if (short) {
    return v > 0 && v < 0.005 ? '<$0.01' : `$${v.toFixed(2)}`;
  }
  if (v > 0 && v < 0.0001) {
    return '<$0.0001';
  }
  return `$${v >= 1 ? v.toFixed(2) : v.toFixed(4)}`;
}

/** Short label for a cost: `$0.0123`, `<$0.0001`, or `local · free` for local models (empty for unpriced cloud ones). */
export function formatCost(costUsd: number | undefined, remote?: boolean): string {
  if (costUsd === undefined) {
    return remote ? '' : 'local · free';
  }
  return formatUsd(costUsd);
}

/**
 * The cost of a set of requests as shown to the user: `$0.0123`; `~$0.0123` when some tokens were estimated;
 * `≥ $0.0123 · 2 unpriced` when cloud requests without a price are part of it; `price unknown` when none had one.
 * Empty when there is no cost to tell (local models only).
 */
export function costLabel(u: { costUsd?: number; unpriced?: number; estimated?: number | boolean } | undefined, short = false): string {
  if (!u) {
    return '';
  }
  const unpriced = u.unpriced ?? 0;
  const approx = u.estimated ? '~' : '';
  if (u.costUsd === undefined) {
    return unpriced ? 'price unknown' : '';
  }
  const v = `${approx}${formatUsd(u.costUsd, short)}`;
  return unpriced ? `≥ ${v} · ${unpriced} unpriced` : v;
}

/** How a cost was arrived at, for tooltips. */
export function costSourceText(source: ProviderUsage['costSource'] | 'mixed' | undefined): string {
  return source === 'provider' ? 'reported by the provider' : source === 'mixed' ? 'reported by the provider or estimated from list prices' : 'estimated from list prices';
}
