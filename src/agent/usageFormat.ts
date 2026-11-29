import { ChatMessage, Session, SessionUsage } from '../types';
import { costLabel, costSourceText, formatUsd } from '../providers/pricing';
import { quotaLeftPct } from '../providers/rateLimits';
import { sumUsage } from './usage';

/** Compact token count: `950`, `12.3k`, `123k`, `1.2M`. */
export function formatTokens(n: number | undefined): string {
  const v = typeof n === 'number' && Number.isFinite(n) && n > 0 ? n : 0;
  if (v >= 1e6) {
    return `${(v / 1e6).toFixed(v >= 1e7 ? 0 : 1)}M`;
  }
  if (v >= 1e5) {
    return `${Math.round(v / 1e3)}k`;
  }
  if (v >= 1e3) {
    return `${(v / 1e3).toFixed(1)}k`;
  }
  return String(Math.round(v));
}

/** Input (cached parts included), output and total tokens of a chat's usage, plus its cost when one is known. */
export function usageTotals(u: SessionUsage | undefined): { input: number; output: number; total: number; costUsd?: number; requests: number; unpriced: number; estimated: number } {
  if (!u) {
    return { input: 0, output: 0, total: 0, requests: 0, unpriced: 0, estimated: 0 };
  }
  const input = (u.promptTokens || 0) + (u.cacheReadTokens || 0) + (u.cacheWriteTokens || 0);
  const output = u.completionTokens || 0;
  return { input, output, total: input + output, costUsd: u.costUsd, requests: u.requests || 0, unpriced: u.unpriced || 0, estimated: u.estimated || 0 };
}

/** What one turn added to a chat's usage (`before` is a copy taken when the turn started). */
export function usageDelta(before: SessionUsage | undefined, after: SessionUsage | undefined): { input: number; output: number; total: number; costUsd?: number; requests: number; unpriced: number; estimated: number } {
  const a = usageTotals(after);
  const b = usageTotals(before);
  const cost = a.costUsd === undefined ? undefined : a.costUsd - (b.costUsd ?? 0);
  return { input: a.input - b.input, output: a.output - b.output, total: a.total - b.total, costUsd: cost, requests: a.requests - b.requests, unpriced: a.unpriced - b.unpriced, estimated: a.estimated - b.estimated };
}

/**
 * The CLI's line after a turn: `(13.4k tok · $0.0100)`; the cost only when the model is priced, `≥ … · n unpriced` when
 * some cloud requests had no price, `~` when some counts were estimated. Empty when no request was made.
 */
export function turnUsageLabel(d: { total: number; costUsd?: number; requests: number; unpriced?: number; estimated?: number }): string {
  if (d.requests <= 0) {
    return '';
  }
  const cost = costLabel({ costUsd: d.costUsd, unpriced: d.unpriced, estimated: d.estimated });
  return `(${d.estimated ? '~' : ''}${formatTokens(d.total)} tok${cost ? ` · ${cost}` : ''})`;
}

/** The pills of a chat: `↑12.3k ↓1.1k` and, for priced cloud models, `$0.0123` (`≥ $0.0123 · 2 unpriced` when partial). */
export function usagePills(u: SessionUsage | undefined): { tokens: string; cost: string } | undefined {
  const t = usageTotals(u);
  if (!t.requests) {
    return undefined;
  }
  const approx = t.estimated ? '~' : '';
  return { tokens: `${approx}↑${formatTokens(t.input)} ↓${formatTokens(t.output)}`, cost: costLabel({ costUsd: t.costUsd, unpriced: t.unpriced }) };
}

const plural = (n: number, one: string, many = `${one}s`): string => `${n} ${n === 1 ? one : many}`;

/** `1m 20s`, `45s`, `1h 2m`. */
export function formatDuration(ms: number): string {
  const s = Math.max(0, Math.round(ms / 1000));
  if (s < 60) {
    return `${s}s`;
  }
  const m = Math.floor(s / 60);
  if (m < 60) {
    return `${m}m ${s % 60}s`;
  }
  return `${Math.floor(m / 60)}h ${m % 60}m`;
}

/** Wall-clock time of a chat's turns (the `durationMs` kept on each turn's last answer). */
export function turnsWallMs(messages: readonly ChatMessage[]): number {
  return messages.reduce((a, m) => a + (m.role === 'assistant' && typeof m.meta?.durationMs === 'number' ? m.meta.durationMs : 0), 0);
}

const PURPOSE_LABEL: Record<string, string> = { compaction: 'compaction', reviewer: 'auto-mode reviews', memory: 'memory', 'inline-edit': 'inline edits', completion: 'completions', 'lm-api': 'other extensions', other: 'other' };

/**
 * The `/cost` (`/usage`) report of a chat, as Markdown: the totals with cache reads/writes, the cost (a lower bound
 * when some cloud requests had no price) and where it came from, a per-model breakdown, subagents, side requests,
 * the team total of worker chats, the provider's quota left, and API time against the turns' wall time.
 */
export function usageReport(u: SessionUsage | undefined, opts: { wallMs?: number; team?: SessionUsage; workers?: number; quotaLeftPct?: number; quotaProvider?: string } = {}): string {
  if (!u || !u.requests) {
    return opts.team?.requests ? usageReport(undefined).concat('\n\n', teamLine(opts.team, opts.workers)) : 'No model requests in this chat yet.';
  }
  const t = usageTotals(u);
  const cost = costLabel({ costUsd: u.costUsd, unpriced: u.unpriced, estimated: u.estimated }) || 'free (local models)';
  const priced = u.requests - (u.unpriced ?? 0);
  const source = u.providerCosted ? (u.providerCosted >= priced ? 'provider' : 'mixed') : 'list-price';
  const cache = u.cacheReadTokens || u.cacheWriteTokens ? ` (cache read ${formatTokens(u.cacheReadTokens)} · write ${formatTokens(u.cacheWriteTokens)}${t.input ? ` · ${Math.round((u.cacheReadTokens / t.input) * 100)}% from cache` : ''})` : '';
  const lines = [
    '**Usage of this chat**',
    `- Total: ↑${formatTokens(t.input)} in${cache} ↓${formatTokens(t.output)} out · ${plural(t.requests, 'request')}`,
    `- Cost: **${cost}**${u.costUsd !== undefined ? ` (${costSourceText(source)})` : ''}${u.unpriced ? ` · ${plural(u.unpriced, 'cloud request')} without a known price not included` : ''}`,
  ];
  if (u.reasoningTokens) {
    lines.push(`- Reasoning: ${formatTokens(u.reasoningTokens)} of the output tokens`);
  }
  if (u.estimated) {
    lines.push(`- Estimated: ${plural(u.estimated, 'request')} reported no usage; their tokens are estimates (~)`);
  }
  if (u.apiMs || opts.wallMs) {
    lines.push(`- Time: API ${formatDuration(u.apiMs ?? 0)}${opts.wallMs ? ` · wall ${formatDuration(opts.wallMs)} (turns)` : ''}`);
  }
  const models = Object.entries(u.byModel ?? {}).sort((a, b) => (b[1].costUsd ?? 0) - (a[1].costUsd ?? 0) || b[1].requests - a[1].requests);
  if (models.length) {
    lines.push('', '**By model**');
    for (const [key, m] of models) {
      const c = costLabel({ costUsd: m.costUsd, unpriced: m.unpriced });
      lines.push(`- \`${key}\`: ↑${formatTokens(m.in + m.cacheRead + m.cacheWrite)}${m.cacheRead || m.cacheWrite ? ` (cache read ${formatTokens(m.cacheRead)} · write ${formatTokens(m.cacheWrite)})` : ''} ↓${formatTokens(m.out)}${m.reasoning ? ` (reasoning ${formatTokens(m.reasoning)})` : ''} · ${plural(m.requests, 'request')}${c ? ` · ${c}` : ''}`);
    }
  }
  const s = u.subagentTokens;
  if (s?.requests) {
    const c = costLabel({ costUsd: s.costUsd, unpriced: s.unpriced });
    lines.push('', `**Subagents** (part of the total): ↑${formatTokens(s.promptTokens + (s.cacheReadTokens ?? 0) + (s.cacheWriteTokens ?? 0))}${s.cacheReadTokens || s.cacheWriteTokens ? ` (cache read ${formatTokens(s.cacheReadTokens)} · write ${formatTokens(s.cacheWriteTokens)})` : ''} ↓${formatTokens(s.completionTokens)} · ${plural(s.requests, 'request')}${c ? ` · ${c}` : ''}`);
  }
  const side = Object.entries(u.byPurpose ?? {}).filter(([, p]) => p && p.requests);
  if (side.length) {
    lines.push('', `**Side requests** (part of the total): ${side.map(([k, p]) => `${PURPOSE_LABEL[k] ?? k} ${p!.requests}× ${formatTokens(p!.tokens)} tok${p!.costUsd !== undefined ? ` ${formatUsd(p!.costUsd)}` : ''}`).join(' · ')}`);
  }
  if (opts.team?.requests) {
    lines.push('', teamLine(opts.team, opts.workers));
  }
  if (opts.quotaLeftPct !== undefined) {
    lines.push('', `Rate limit: ${opts.quotaLeftPct}% of the quota left${opts.quotaProvider ? ` at ${opts.quotaProvider}` : ''}`);
  }
  return lines.join('\n');
}

/** `/cost` for a chat: its usage, its turns' wall time, its worker chats' team total and the last quota reading. */
export function chatCostReport(s: Pick<Session, 'usage' | 'messages' | 'teamUsage'>): string {
  const team = s.teamUsage ? sumUsage(Object.values(s.teamUsage)) : undefined;
  const rl = s.usage?.rateLimit;
  return usageReport(s.usage, { wallMs: turnsWallMs(s.messages), team, workers: Object.keys(s.teamUsage ?? {}).length, quotaLeftPct: quotaLeftPct(rl), quotaProvider: rl?.provider });
}

function teamLine(team: SessionUsage, workers = 0): string {
  const tt = usageTotals(team);
  const c = costLabel({ costUsd: team.costUsd, unpriced: team.unpriced, estimated: team.estimated });
  return `**Team** (${plural(workers, 'worker chat')}, not in the total above): ↑${formatTokens(tt.input)} ↓${formatTokens(tt.output)} · ${plural(tt.requests, 'request')}${c ? ` · ${c}` : ''}`;
}
