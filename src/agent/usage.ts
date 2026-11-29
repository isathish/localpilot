import type { UsageOwner } from '../providers/metered';
import { ModelUsage, ProviderUsage, SessionUsage, TurnUsage, UsageExtra } from '../types';

export function emptyUsage(): SessionUsage {
  return { promptTokens: 0, completionTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0, requests: 0 };
}

const finite = (v: number | undefined): v is number => typeof v === 'number' && Number.isFinite(v);

/**
 * Adds one model request to a chat's totals. The provider's `promptTokens` includes cached input; it is split here so
 * the session keeps uncached input and cache reads/writes apart. `subagent` also books the request in the breakdown.
 * `byModelKey` names the `provider/model` the request goes to in `byModel` when `model`/`provider` are left out (a
 * subagent's request must not change the chat's own last model). A cloud request (`extra.remote`) without a cost is
 * counted as unpriced, so the chat's cost reads as a lower bound.
 */
export function addUsage(total: SessionUsage | undefined, u: ProviderUsage | undefined, model?: string, provider?: string, subagent = false, extra: UsageExtra & { byModelKey?: string } = {}): SessionUsage {
  const t = total ?? emptyUsage();
  const read = Math.max(0, u?.cacheReadTokens ?? 0);
  const write = Math.max(0, u?.cacheWriteTokens ?? 0);
  const prompt = Math.max(0, (u?.promptTokens ?? 0) - read - write);
  const completion = Math.max(0, u?.completionTokens ?? 0);
  const reasoning = Math.max(0, u?.reasoningTokens ?? 0);
  const cost = finite(u?.costUsd) ? u!.costUsd : undefined;
  const unpriced = !!extra.remote && cost === undefined && !!u;
  t.promptTokens += prompt;
  t.completionTokens += completion;
  t.cacheReadTokens += read;
  t.cacheWriteTokens += write;
  t.requests++;
  if (cost !== undefined) {
    t.costUsd = (t.costUsd ?? 0) + cost;
    if (u?.costSource === 'provider') {
      t.providerCosted = (t.providerCosted ?? 0) + 1;
    }
  }
  if (unpriced) {
    t.unpriced = (t.unpriced ?? 0) + 1;
  }
  if (u?.estimated) {
    t.estimated = (t.estimated ?? 0) + 1;
  }
  if (reasoning) {
    t.reasoningTokens = (t.reasoningTokens ?? 0) + reasoning;
  }
  if (finite(extra.durationMs) && extra.durationMs > 0) {
    t.apiMs = (t.apiMs ?? 0) + extra.durationMs;
  }
  if (subagent) {
    const s = (t.subagentTokens ??= { promptTokens: 0, completionTokens: 0, requests: 0 });
    s.promptTokens += prompt;
    s.completionTokens += completion;
    s.cacheReadTokens = (s.cacheReadTokens ?? 0) + read;
    s.cacheWriteTokens = (s.cacheWriteTokens ?? 0) + write;
    s.requests++;
    if (cost !== undefined) {
      s.costUsd = (s.costUsd ?? 0) + cost;
    }
    if (unpriced) {
      s.unpriced = (s.unpriced ?? 0) + 1;
    }
  }
  const key = extra.byModelKey ?? (model && provider ? `${provider}/${model}` : model);
  if (key) {
    const m: ModelUsage = ((t.byModel ??= {})[key] ??= { in: 0, out: 0, cacheRead: 0, cacheWrite: 0, reasoning: 0, requests: 0, unpriced: 0 });
    m.in += prompt;
    m.out += completion;
    m.cacheRead += read;
    m.cacheWrite += write;
    m.reasoning += reasoning;
    m.requests++;
    if (cost !== undefined) {
      m.costUsd = (m.costUsd ?? 0) + cost;
    }
    if (unpriced) {
      m.unpriced++;
    }
  }
  if (extra.purpose && extra.purpose !== 'chat') {
    const p = ((t.byPurpose ??= {})[extra.purpose] ??= { requests: 0, tokens: 0 });
    p.requests++;
    p.tokens += prompt + read + write + completion;
    if (cost !== undefined) {
      p.costUsd = (p.costUsd ?? 0) + cost;
    }
  }
  if (model) {
    t.model = model;
  }
  if (provider) {
    t.provider = provider;
  }
  return t;
}

/** Books side requests made outside a run (a `/compact` the user asked for) into the chat's usage. */
export function sessionUsageOwner(s: { id: string; mode?: string; usage?: SessionUsage }): UsageOwner {
  return {
    sid: s.id,
    mode: s.mode,
    book: (u, model, provider, extra) => {
      s.usage = addUsage(s.usage, u, undefined, undefined, false, { ...extra, byModelKey: `${provider}/${model}` });
    },
  };
}

/** Sums several chats' usage (a parent chat's team total from its workers). */
export function sumUsage(list: (SessionUsage | undefined)[]): SessionUsage | undefined {
  const all = list.filter((u): u is SessionUsage => !!u && u.requests > 0);
  if (!all.length) {
    return undefined;
  }
  const t = emptyUsage();
  for (const u of all) {
    t.promptTokens += u.promptTokens;
    t.completionTokens += u.completionTokens;
    t.cacheReadTokens += u.cacheReadTokens;
    t.cacheWriteTokens += u.cacheWriteTokens;
    t.requests += u.requests;
    if (finite(u.costUsd)) {
      t.costUsd = (t.costUsd ?? 0) + u.costUsd;
    }
    for (const k of ['unpriced', 'estimated', 'reasoningTokens', 'apiMs'] as const) {
      if (u[k]) {
        t[k] = (t[k] ?? 0) + (u[k] ?? 0);
      }
    }
  }
  return t;
}

/** What a turn added to a chat's usage, for the reply footer (`before` is a copy taken when the turn started). */
export function turnUsage(before: SessionUsage | undefined, after: SessionUsage | undefined): TurnUsage | undefined {
  const a = after ?? emptyUsage();
  const b = before ?? emptyUsage();
  const requests = a.requests - b.requests;
  if (requests <= 0) {
    return undefined;
  }
  const cached = a.cacheReadTokens - b.cacheReadTokens;
  const input = a.promptTokens - b.promptTokens + cached + (a.cacheWriteTokens - b.cacheWriteTokens);
  const cost = a.costUsd === undefined ? undefined : a.costUsd - (b.costUsd ?? 0);
  const estimated = (a.estimated ?? 0) - (b.estimated ?? 0) > 0;
  const unpriced = (a.unpriced ?? 0) - (b.unpriced ?? 0);
  return { in: input, out: a.completionTokens - b.completionTokens, cached, requests, ...(cost !== undefined ? { costUsd: cost } : {}), ...(estimated ? { estimated } : {}), ...(unpriced > 0 ? { unpriced } : {}) };
}

/** A deep copy of a usage record (to diff against later). */
export function cloneUsage(u: SessionUsage | undefined): SessionUsage | undefined {
  return u ? (JSON.parse(JSON.stringify(u)) as SessionUsage) : undefined;
}
