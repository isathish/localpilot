import { formatUsd } from '../providers/pricing';

/** Spending limits (`localpilot.budget.*`, CLI `--max-budget-usd` / `--max-tokens`); 0 or unset = no limit. */
export interface RunBudget {
  maxCostUsdPerRun: number;
  maxTokensPerRun: number;
  maxCostUsdPerChat: number;
}

export interface BudgetVerdict {
  /** Crossed 80% of a limit (said once per limit and run). */
  warn?: string;
  /** Reached a limit: the run stops with this message. */
  stop?: string;
  /** Which limit. */
  limit?: keyof RunBudget;
}

/** Share of a limit that earns a warning. */
export const BUDGET_WARN_AT = 0.8;

const SETTING: Record<keyof RunBudget, string> = {
  maxCostUsdPerRun: 'localpilot.budget.maxCostUsdPerRun',
  maxTokensPerRun: 'localpilot.budget.maxTokensPerRun',
  maxCostUsdPerChat: 'localpilot.budget.maxCostUsdPerChat',
};

/**
 * Checks what a run (and its chat) spent against the limits, after each model request. `warned` remembers the limits
 * already warned about in this run. Costs only count priced requests: a run on local or unpriced models never hits a
 * dollar limit (its token limit still applies).
 */
export function budgetCheck(limits: Partial<RunBudget> | undefined, run: { tokens: number; costUsd: number }, chatCostUsd: number, warned: Set<string>): BudgetVerdict {
  if (!limits) {
    return {};
  }
  const checks: { key: keyof RunBudget; spent: number; limit: number; what: string; fmt: (n: number) => string }[] = [
    { key: 'maxCostUsdPerRun', spent: run.costUsd, limit: limits.maxCostUsdPerRun ?? 0, what: 'this run', fmt: (n) => formatUsd(n) },
    { key: 'maxTokensPerRun', spent: run.tokens, limit: limits.maxTokensPerRun ?? 0, what: 'this run', fmt: (n) => `${Math.round(n).toLocaleString('en-US')} tokens` },
    { key: 'maxCostUsdPerChat', spent: chatCostUsd, limit: limits.maxCostUsdPerChat ?? 0, what: 'this chat', fmt: (n) => formatUsd(n) },
  ];
  let warn: BudgetVerdict | undefined;
  for (const c of checks) {
    if (!(c.limit > 0) || !Number.isFinite(c.limit)) {
      continue;
    }
    if (c.spent >= c.limit) {
      return { stop: `Budget reached: ${c.what} used ${c.fmt(c.spent)} of its ${c.fmt(c.limit)} limit (${SETTING[c.key]}). Raise the limit to carry on.`, limit: c.key };
    }
    if (!warn && c.spent >= c.limit * BUDGET_WARN_AT && !warned.has(c.key)) {
      warned.add(c.key);
      warn = { warn: `${c.what[0].toUpperCase()}${c.what.slice(1)} has used ${Math.round((c.spent / c.limit) * 100)}% of its ${c.fmt(c.limit)} budget (${c.fmt(c.spent)}).`, limit: c.key };
    }
  }
  return warn ?? {};
}
