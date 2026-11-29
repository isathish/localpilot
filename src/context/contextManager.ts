import { ChatMessage, CompactionDetails, LLMProvider, ModelInfo, TodoItem, ToolDefinition } from '../types';
import { BASIC_KEEP_ASSISTANT, basicSummary } from './basicCompaction';
import { estimateMessagesTokens, estimateMessageTokens, estimateTokens, estimateToolsTokens, ImageTokenKind } from './tokenizer';
import { toolResultCache, ToolResultCache } from './toolResultCache';
import { meteredChat, setPromptScale } from '../providers/metered';

export interface ContextBudget {
  contextWindow: number;
  reservedForOutput: number;
  systemTokens: number;
  toolsTokens: number;
  historyTokens: number;
  /** Tokens still available for history before compaction triggers. */
  available: number;
  usageRatio: number;
  /** The uncalibrated estimate of the whole prompt, kept so the server's real count can calibrate the next one. */
  rawPromptTokens: number;
}

export interface CompactionResult {
  messages: ChatMessage[];
  summary: string;
  removed: number;
  before: number;
  after: number;
  /** What was kept verbatim and what went into the summary (absent when nothing was removed). */
  details?: CompactionDetails;
}

const MAX_DETAIL_FILES = 12;

/** Files a stretch of history touched: tool-call `path`/`files[].path` arguments and attached files. */
function filesIn(messages: readonly ChatMessage[]): string[] {
  const out = new Set<string>();
  const add = (p: unknown) => {
    if (typeof p === 'string' && p && p.length < 300 && !p.startsWith('lp-cache://')) {
      out.add(p.replace(/\\/g, '/').replace(/^\.\//, ''));
    }
  };
  for (const m of messages) {
    for (const c of m.toolCalls ?? []) {
      try {
        const a = JSON.parse(c.arguments) as { path?: unknown; files?: { path?: unknown }[] };
        add(a?.path);
        (Array.isArray(a?.files) ? a.files : []).forEach((f) => add(f?.path));
      } catch {
        /* arguments that are not JSON name no file */
      }
    }
    if (m.role === 'user') {
      for (const x of m.content.matchAll(/<attachment path="([^"]+)"/g)) {
        add(x[1].replace(/&quot;/g, '"'));
      }
    }
  }
  return [...out];
}

/** Counts for the compaction note: what `older` (minus the kept `request`) held, and what stays verbatim. */
export function compactionDetails(older: readonly ChatMessage[], request: ChatMessage | undefined, recent: readonly ChatMessage[], before: number, after: number, method: CompactionDetails['method']): CompactionDetails {
  const gone = older.filter((m) => !m.meta?.summary && m !== request);
  const files = filesIn(gone);
  return {
    before,
    after,
    method,
    dropped: {
      messages: gone.length,
      requests: gone.filter((m) => m.role === 'user' && !m.meta?.hidden && !m.meta?.toolResults && !m.meta?.toolImages).length,
      replies: gone.filter((m) => m.role === 'assistant' && !!m.content.trim()).length,
      toolCalls: gone.reduce((n, m) => n + (m.toolCalls?.length ?? 0), 0),
      toolOutputs: gone.filter((m) => m.role === 'tool' || !!m.meta?.toolResults).length,
      files: files.slice(0, MAX_DETAIL_FILES),
      moreFiles: Math.max(0, files.length - MAX_DETAIL_FILES),
    },
    kept: { messages: recent.length + (request ? 1 : 0), request: !!request, priorSummaries: older.filter((m) => m.meta?.summary).length },
  };
}

export interface FitResult {
  messages: ChatMessage[];
  budget: ContextBudget;
  /** Every summarisation pass that was needed, oldest first (usually none or one). */
  compactions: CompactionResult[];
}

/**
 * Corrects the character-based estimate with the prompt sizes servers report. Tokenizers differ a lot: measured on
 * Gemma 4, the estimate was 30% low for code and 77% high for plain prose, so neither the context meter nor the point
 * where compaction starts can rely on it. After every request the ratio real / estimated is blended into a per-model
 * factor, and later estimates for that model are scaled by it. The history is mostly the same from one request to the
 * next, so the latest ratio is a good predictor; samples outside 0.4–3× are ignored (a server that reports only the
 * uncached part of the prompt would otherwise shrink every estimate).
 */
export class TokenCalibration {
  private readonly ratio = new Map<string, number>();

  scale(modelId: string): number {
    return this.ratio.get(modelId) ?? 1;
  }

  /**
   * True when the server's prompt count says it truncated the prompt to the window instead of reading all of it
   * (Ollama cuts silently to num_ctx and reports the cut size): the count fills the window (≥ 95%), or the window
   * is full by our estimate and the count is clearly below it.
   */
  truncated(modelId: string, estimated: number, actual: number | undefined, window: number | undefined): boolean {
    if (!actual || actual <= 0 || !window || window <= 0 || estimated < 256) {
      return false;
    }
    if (actual >= 0.95 * window) {
      return true;
    }
    const expected = estimated * this.scale(modelId);
    return expected > window && actual < expected * 0.8;
  }

  /**
   * After a truncation: the estimate was too low for this model, so raise its scale until the estimated prompt
   * (`estimated`, uncalibrated) reaches the window with a 10% margin. Never lowers it.
   */
  raise(modelId: string, estimated: number, window: number): number {
    if (estimated <= 0 || window <= 0) {
      return this.scale(modelId);
    }
    const want = Math.min(3, Math.max(this.scale(modelId) * 1.1, (window * 1.1) / estimated));
    this.ratio.set(modelId, Math.max(this.scale(modelId), want));
    return this.scale(modelId);
  }

  /** Records one request; returns false when the sample was rejected as implausible. */
  record(modelId: string, estimated: number, actual: number | undefined, window?: number): boolean {
    if (!actual || actual <= 0 || estimated < 256) {
      return false;
    }
    // A count at (or a prompt beyond) the window was probably truncated by the server to num_ctx.
    if (window && (actual >= 0.95 * window || estimated * this.scale(modelId) > window)) {
      return false;
    }
    const r = actual / estimated;
    if (r < 0.4 || r > 3) {
      return false;
    }
    const prev = this.ratio.get(modelId);
    this.ratio.set(modelId, prev === undefined ? r : prev * 0.3 + r * 0.7);
    return true;
  }
}

/** Shared by every run, so what one chat learns about a model's tokenizer applies to the next. */
export const tokenCalibration = new TokenCalibration();
// Side calls without a server count are estimated with the same per-model calibration.
setPromptScale((id) => tokenCalibration.scale(id));

/** Below this a local model cannot hold the system prompt and tool schemas, so a smaller request is never useful. */
export const MIN_CONTEXT_WINDOW = 4096;

/**
 * The context window a request will actually be given — the single number used both for the budget that decides
 * when to compact and for the request itself (`num_ctx`), so the conversation is split before the server has to
 * truncate it silently. `requested` is the `localpilot.contextWindow` setting: `0` (or less) asks for the model's
 * full native window — the largest it supports — otherwise the setting is honoured up to that native maximum.
 * The setting protects this machine's memory (the KV cache grows with num_ctx), so it limits local models only: a
 * cloud model (`remote`) always gets its native window — the provider's `modelOverrides.<id>.contextWindow` when one
 * is set, since that is applied to the listed `contextWindow`.
 */
export function effectiveContextWindow(model: Pick<ModelInfo, 'contextWindow'> & { remote?: boolean }, requested: number): number {
  const native = Number.isFinite(model.contextWindow) && model.contextWindow > 0 ? Math.floor(model.contextWindow) : 32768;
  if (model.remote || !Number.isFinite(requested) || requested <= 0) {
    return Math.max(native, MIN_CONTEXT_WINDOW);
  }
  return Math.max(MIN_CONTEXT_WINDOW, Math.min(native, Math.floor(requested)));
}

/** Characters per token used to turn a token budget into a character cap (the estimator's ~3.6, rounded up). */
export const CHARS_PER_TOKEN = 4;
/** One tool output may take at most this share of the window. */
export const TOOL_OUTPUT_SHARE = 0.2;
/** Never cut a tool output below this, however full the window: a stub that says nothing is worse than compacting. */
export const MIN_TOOL_OUTPUT_CHARS = 2000;

/** The cap for one tool output: `localpilot.maxToolOutputChars`, but never more than ~20% of the window. */
export function toolOutputCap(setting: number, window: number): number {
  const byWindow = Number.isFinite(window) && window > 0 ? Math.floor(window * TOOL_OUTPUT_SHARE * CHARS_PER_TOKEN) : Infinity;
  const s = Number.isFinite(setting) && setting > 0 ? setting : 24_000;
  return Math.min(s, Math.max(MIN_TOOL_OUTPUT_CHARS, byWindow));
}

/**
 * The cap for each of `calls` tool outputs of one step: the single-output cap, and an even share of what is left in
 * the window (`availableTokens`), so eight parallel reads cannot together overflow the next request.
 */
export function stepToolCap(cap: number, calls: number, availableTokens?: number): number {
  if (availableTokens === undefined || !Number.isFinite(availableTokens)) {
    return cap;
  }
  const share = Math.floor((Math.max(0, availableTokens) * CHARS_PER_TOKEN) / Math.max(1, calls));
  return Math.max(Math.min(MIN_TOOL_OUTPUT_CHARS, cap), Math.min(cap, share));
}

/**
 * Tokens the tool definitions take in the prompt (schemas sent with every request), in the model's tokens when a
 * calibration `scale` is given. Exposed for deferred tool loading: a caller can measure a candidate tool list before
 * offering it.
 */
export function toolSchemaTokens(tools: readonly ToolDefinition[], scale = 1): number {
  return Math.ceil(estimateToolsTokens(tools) * scale);
}

/**
 * The output tokens a request asks for (`max_tokens` / `num_predict`), computed once and used both for the request
 * and for the budget's output reservation, so the two never disagree: the setting, at most a quarter of the window;
 * an Anthropic request with thinking on is raised the way that provider raises it (adaptive: 16k; budget: budget +
 * answer room), up to the model's output limit and half the window.
 */
export function requestOutputTokens(o: { configured: number; window: number; providerType?: string; think?: boolean | string; modelMax?: number; style?: string; thinkingTokens?: number }): number {
  const quarter = Math.max(256, Math.floor(o.window * 0.25));
  let n = Math.max(1, Math.min(Number.isFinite(o.configured) && o.configured > 0 ? o.configured : 4096, quarter));
  if (o.providerType === 'anthropic' && o.think !== undefined && o.think !== false) {
    if (o.style === 'always' || o.style === 'adaptive') {
      n = Math.max(n, 16000);
    } else if (o.style === 'budget' && o.thinkingTokens) {
      n = Math.max(n, o.thinkingTokens);
    }
    if (o.modelMax && o.modelMax > 0) {
      n = Math.min(n, o.modelMax);
    }
    n = Math.min(n, Math.max(quarter, Math.floor(o.window * 0.5)));
  }
  return n;
}

/** How much of each message the summariser sees, and how long its summary may be, for a window. */
export function summaryLimits(window: number): { messageChars: number; argChars: number; maxTokens: number } {
  const w = Number.isFinite(window) && window > 0 ? window : 32768;
  return {
    messageChars: Math.max(4000, Math.min(40_000, Math.floor((w * CHARS_PER_TOKEN) / 100))),
    argChars: Math.max(300, Math.min(4000, Math.floor((w * CHARS_PER_TOKEN) / 400))),
    maxTokens: Math.max(1500, Math.min(8000, Math.floor(w * 0.03))),
  };
}

/** What compaction re-attaches after the summary: the current text of recently read files, and the checklist. */
export interface ReattachSource {
  /** Current text of a file as a tool call named it; undefined when it cannot be read. */
  readFile(path: string): Promise<string | undefined>;
  todos?: () => TodoItem[] | undefined;
}

/** Share of the window the re-attached files may take after a compaction. */
export const REATTACH_SHARE = 0.15;

/** Paths of read/edit tool calls, most recent first. */
export function recentlyReadFiles(messages: readonly ChatMessage[]): string[] {
  const out: string[] = [];
  for (let i = messages.length - 1; i >= 0; i--) {
    // Files an earlier compaction re-attached are still the ones the work is on.
    if (messages[i].meta?.reattached) {
      for (const x of messages[i].content.matchAll(/<file path="([^"]+)">/g)) {
        const p = x[1].replace(/&quot;/g, '"');
        if (!out.includes(p)) {
          out.push(p);
        }
      }
    }
    for (const c of [...(messages[i].toolCalls ?? [])].reverse()) {
      if (!/^(read_file|edit_file|write_file)$/.test(c.name)) {
        continue;
      }
      let a: { path?: unknown; files?: { path?: unknown }[] } | undefined;
      try {
        a = JSON.parse(c.arguments) as typeof a;
      } catch {
        continue;
      }
      for (const p of [a?.path, ...(Array.isArray(a?.files) ? a.files.map((f) => f?.path) : [])]) {
        if (typeof p === 'string' && p && p.length < 300 && !p.startsWith('lp-cache://') && !out.includes(p)) {
          out.push(p);
        }
      }
    }
  }
  return out;
}

/**
 * Keeps a conversation within the model's context window using these strategies, applied in order (see `fit`):
 *  1. Tool-output pruning: old tool results are collapsed to a one-line stub (cheap, lossless for recent turns).
 *  2. LLM compaction: the older half of the conversation is summarised into a structured memory note.
 *  3. Tighten and repeat: if the recent window alone still overflows, fewer messages are kept verbatim and the
 *     rest is folded into the summary — until the history fits.
 *  4. Basic digest: when the model cannot summarise (error, or a transcript too large for it), every user message,
 *     the last assistant replies and one line per tool call are kept without a model call.
 * `localpilot.compaction.strategy` picks `agentic` (2, falling back to 4), `basic` (4 only) or `off` (1 only).
 */
export class ContextManager {
  constructor(
    private readonly opts: {
      compactionThreshold: number;
      maxToolOutputChars: number;
      /** Keep at least this many recent messages verbatim. */
      keepRecent?: number;
      /** Ollama keep_alive for the summarisation request, so compaction does not shorten how long the model stays loaded. */
      keepAlive?: string;
      /** Real tokens per estimated token for the model in use (see TokenCalibration); read on every budget. */
      scale?: () => number;
      /** When set, the full text of every cut tool output is kept in `cache` and the cut text points to it (lp-cache://). */
      sessionId?: string;
      cache?: ToolResultCache;
      /** `localpilot.compaction.strategy`; default agentic. */
      strategy?: 'agentic' | 'basic' | 'off';
      /** The window of the model in use (it may change mid-run): tool outputs are capped at ~20% of it. */
      window?: () => number;
      /** How the provider counts image tokens (see estimateImageTokens). */
      imageKind?: () => ImageTokenKind;
      /** After a compaction, the recently read files (current text) and the checklist are re-attached from here. */
      reattach?: ReattachSource;
    }
  ) {}

  /** The cap for one tool output: the setting, at most ~20% of the current window. */
  get toolOutputCap(): number {
    return toolOutputCap(this.opts.maxToolOutputChars, this.opts.window?.() ?? 0);
  }

  get strategy(): 'agentic' | 'basic' | 'off' {
    return this.opts.strategy ?? 'agentic';
  }

  /** Keeps `full` for read_file and returns how to read it back from `line`; empty when no session is set. */
  private cacheRef(full: string, line: number): string {
    if (!this.opts.sessionId) {
      return '';
    }
    const ref = (this.opts.cache ?? toolResultCache).put(this.opts.sessionId, full);
    return ` Full text: ${ref} — read it with read_file path="${ref}" start_line=${line}`;
  }

  /** An estimate in the model's real tokens. */
  private tokens(estimated: number): number {
    return Math.ceil(estimated * (this.opts.scale?.() ?? 1));
  }

  budget(model: ModelInfo, system: string, tools: ToolDefinition[], history: ChatMessage[], maxOutput: number): ContextBudget {
    const raw = { system: estimateTokens(system), tools: estimateToolsTokens(tools), history: estimateMessagesTokens(history, this.opts.imageKind?.()) };
    const systemTokens = this.tokens(raw.system);
    const toolsTokens = this.tokens(raw.tools);
    const historyTokens = this.tokens(raw.history);
    const reservedForOutput = Math.min(maxOutput, Math.floor(model.contextWindow * 0.25));
    const hardLimit = model.contextWindow - reservedForOutput - systemTokens - toolsTokens;
    return {
      contextWindow: model.contextWindow,
      reservedForOutput,
      systemTokens,
      toolsTokens,
      historyTokens,
      available: hardLimit - historyTokens,
      usageRatio: (systemTokens + toolsTokens + historyTokens) / (model.contextWindow - reservedForOutput),
      rawPromptTokens: raw.system + raw.tools + raw.history,
    };
  }

  needsCompaction(b: ContextBudget): boolean {
    return b.usageRatio >= this.opts.compactionThreshold;
  }

  /**
   * Keeps splitting the conversation until it fits the budget. Cheapest first: old tool outputs are pruned, then
   * the older part is summarised while the recent window stays verbatim. When the recent window alone is still too
   * big — a few huge tool results, or a window much smaller than the one the history was built under — the window
   * is tightened (fewer verbatim messages, their tool outputs pruned) and the rest summarised again, so a long
   * session keeps going instead of being truncated by the server. `onCompacting` fires before the first model call.
   */
  async fit(
    history: ChatMessage[],
    provider: LLMProvider,
    model: ModelInfo,
    budgetOf: (history: ChatMessage[]) => ContextBudget,
    signal?: AbortSignal,
    onCompacting?: () => void
  ): Promise<FitResult> {
    let messages = history;
    let budget = budgetOf(messages);
    const compactions: CompactionResult[] = [];
    if (signal?.aborted || !this.needsCompaction(budget)) {
      return { messages, budget, compactions };
    }
    const pruned = this.pruneToolOutputs(messages);
    if (pruned.saved > 0) {
      messages = pruned.messages;
      budget = budgetOf(messages);
    }
    if (this.strategy === 'off') {
      return { messages, budget, compactions };
    }
    const first = this.opts.keepRecent ?? 8;
    for (const keep of [first, Math.min(first, 4), 2]) {
      if (signal?.aborted || !this.needsCompaction(budget)) {
        break;
      }
      if (keep < first) {
        const tighter = this.pruneToolOutputs(messages, keep);
        if (tighter.saved > 0) {
          messages = tighter.messages;
          budget = budgetOf(messages);
          if (!this.needsCompaction(budget)) {
            break;
          }
        }
      }
      if (!compactions.length) {
        onCompacting?.();
      }
      const result = await this.compact(messages, provider, model, signal, keep);
      if (result.removed > 0) {
        messages = result.messages;
        compactions.push(result);
        budget = budgetOf(messages);
      }
    }
    return { messages, budget, compactions };
  }

  /** Truncate a single tool output to `max` (default: the cap for one output), keeping head and tail. */
  clampToolOutput(text: string, max = this.toolOutputCap): string {
    if (text.length <= max) {
      return text;
    }
    const head = Math.floor(max * 0.7);
    const tail = max - head;
    const omitted = text.length - max;
    const ref = this.cacheRef(text, text.slice(0, head).split('\n').length);
    if (ref) {
      return `${text.slice(0, head)}\n\n[Output truncated: ${omitted.toLocaleString()} characters omitted.${ref}]\n\n${text.slice(-tail)}`;
    }
    return `${text.slice(0, head)}\n\n... [${omitted.toLocaleString()} characters omitted — use offsets/filters to read more] ...\n\n${text.slice(-tail)}`;
  }

  /** Strategy 1: collapse tool results, and large tool-call arguments (file contents), older than the recent window. */
  pruneToolOutputs(history: ChatMessage[], keepRecent = this.opts.keepRecent ?? 12): { messages: ChatMessage[]; saved: number } {
    const cutoff = Math.max(0, history.length - keepRecent);
    let saved = 0;
    const messages = history.map((m, i) => {
      if (i < cutoff && m.role === 'assistant' && m.toolCalls?.length && !m.meta?.pruned) {
        const toolCalls = m.toolCalls.map((c) => {
          let args: unknown;
          try {
            args = JSON.parse(c.arguments);
          } catch {
            return c;
          }
          if (!args || typeof args !== 'object' || Array.isArray(args)) {
            return c;
          }
          let hit = false;
          const out: Record<string, unknown> = {};
          for (const [k, v] of Object.entries(args as Record<string, unknown>)) {
            if (typeof v === 'string' && v.length > 400) {
              out[k] = `[${v.length.toLocaleString()} chars — pruned to save context; read the file for current text]`;
              hit = true;
            } else {
              out[k] = v;
            }
          }
          return hit ? { ...c, arguments: JSON.stringify(out) } : c;
        });
        if (!toolCalls.some((c, j) => c !== m.toolCalls![j])) {
          return m;
        }
        const pruned: ChatMessage = { ...m, toolCalls, meta: { ...m.meta, pruned: true } };
        saved += estimateMessageTokens(m) - estimateMessageTokens(pruned);
        return pruned;
      }
      if (i >= cutoff || m.role !== 'tool' || m.meta?.pruned || m.content.length < 400) {
        return m;
      }
      const before = estimateMessageTokens(m);
      const firstLine = m.content.split('\n')[0].slice(0, 120);
      const ref = this.cacheRef(m.content, 1);
      const pruned: ChatMessage = {
        ...m,
        content: `[tool output pruned to save context — ${m.content.length.toLocaleString()} chars${ref ? `.${ref}` : ''}] ${firstLine}`,
        meta: { ...m.meta, pruned: true },
      };
      saved += before - estimateMessageTokens(pruned);
      return pruned;
    });
    return { messages, saved };
  }

  /**
   * The server refused the prompt as too long: prune every tool output except the results of the latest assistant
   * message with tool calls — the model has not seen those yet, so a stub would only make it call the tools again.
   * Those are clamped instead, together at most ~a third of the window.
   */
  pruneForOverflow(history: ChatMessage[]): { messages: ChatMessage[]; saved: number } {
    let last = -1;
    for (let i = history.length - 1; i >= 0; i--) {
      if (history[i].role === 'assistant' && history[i].toolCalls?.length) {
        last = i;
        break;
      }
    }
    if (last < 0) {
      return this.pruneToolOutputs(history, 0);
    }
    const pruned = this.pruneToolOutputs(history, history.length - last);
    const fresh = pruned.messages.slice(last + 1).filter((m) => m.role === 'tool' || m.meta?.toolResults);
    const window = this.opts.window?.() ?? 0;
    const total = window > 0 ? Math.floor(window * 0.33 * CHARS_PER_TOKEN) : this.toolOutputCap * 2;
    const each = Math.max(MIN_TOOL_OUTPUT_CHARS, Math.min(this.toolOutputCap, Math.floor(total / Math.max(1, fresh.length))));
    let saved = pruned.saved;
    const messages = pruned.messages.map((m, i) => {
      if (i <= last || !(m.role === 'tool' || m.meta?.toolResults) || m.content.length <= each) {
        return m;
      }
      const clamped: ChatMessage = { ...m, content: this.clampToolOutput(m.content, each) };
      saved += estimateMessageTokens(m) - estimateMessageTokens(clamped);
      return clamped;
    });
    return { messages, saved };
  }

  /** Strategy 2: summarise older messages with the model. */
  async compact(
    history: ChatMessage[],
    provider: LLMProvider,
    model: ModelInfo,
    signal?: AbortSignal,
    keepRecent = this.opts.keepRecent ?? 8,
    /** Mid-run, a failed summary falls back to dropping the older messages so the run can go on; a compaction the
     *  user asked for throws instead, so a server that is down never costs them their history. */
    truncateOnFailure = true,
    /** `focus`: what the user asked the summary to concentrate on (`/compact <instructions>`). */
    extra: { focus?: string } = {}
  ): Promise<CompactionResult> {
    const before = this.tokens(estimateMessagesTokens(history));
    if (history.length <= keepRecent + 2) {
      return { messages: history, summary: '', removed: 0, before, after: before };
    }
    // Never split a tool call from its results: back the split point up past tool results and their image carriers,
    // so the recent window starts at a user message or at an assistant message whose results all follow it.
    let split = history.length - keepRecent;
    while (split > 0 && (history[split]?.role === 'tool' || history[split]?.meta?.toolImages)) {
      split--;
    }
    const older = history.slice(0, split);
    const recent = history.slice(split);
    // Splitting inside a running turn: the request that started it stays verbatim, only the work since is summarised.
    let request: ChatMessage | undefined;
    if (history[split]?.role === 'assistant') {
      for (let i = older.length - 1; i >= 0; i--) {
        const m = older[i];
        if (m.role === 'user' && !m.meta?.hidden && !m.meta?.summary && !m.meta?.toolImages && !m.meta?.steer) {
          request = m;
          break;
        }
      }
    }
    if (!older.some((m) => !m.meta?.summary && m !== request)) {
      return { messages: history, summary: '', removed: 0, before, after: before };
    }
    const priorSummaries = older.filter((m) => m.meta?.summary).map((m) => m.content);
    // A larger window gets a fuller view of each message (and a longer summary): see summaryLimits.
    const limits = summaryLimits(model.contextWindow);
    const transcript = older
      // Files re-attached after an earlier compaction are re-read from disk when needed, not summarised.
      .filter((m) => !m.meta?.summary && !m.meta?.reattached && m !== request)
      .map((m) => {
        const tc = m.toolCalls?.map((t) => `${t.name}(${t.arguments.slice(0, limits.argChars)})`).join(', ');
        return `${m.role.toUpperCase()}: ${m.content.slice(0, limits.messageChars)}${tc ? `\n[tool calls: ${tc}]` : ''}`;
      })
      .join('\n\n');

    let summary: string;
    let method: CompactionDetails['method'] = 'model';
    // The digest is the last resort, so it must fit: at most ~40% of the window, measured in the model's tokens.
    const digest = () => {
      const budget = Math.floor(model.contextWindow * 0.4);
      let maxChars = budget * 4;
      let out = basicSummary(older.filter((m) => m !== request), BASIC_KEEP_ASSISTANT, maxChars);
      for (let i = 0; i < 8 && this.tokens(estimateTokens(out)) > budget; i++) {
        maxChars = Math.floor(maxChars / 2);
        out = basicSummary(older.filter((m) => m !== request), BASIC_KEEP_ASSISTANT, maxChars);
      }
      return out;
    };
    // A transcript the model could not even read in one request would only fail (or be cut by the server): go basic.
    const tooLarge = this.tokens(estimateTokens(transcript) + estimateTokens(priorSummaries.join('\n'))) + 2000 > model.contextWindow;
    if (this.strategy === 'basic' || (tooLarge && truncateOnFailure)) {
      summary = digest();
      method = 'digest';
    } else {
      try {
        summary = await this.summarise(provider, model, priorSummaries, transcript, signal, extra.focus, limits.maxTokens);
      } catch (e) {
        if (!truncateOnFailure || signal?.aborted) {
          throw e;
        }
        // Strategy 4 fallback: the deterministic digest instead of losing the older messages.
        summary = digest();
        method = 'digest';
      }
    }
    const summaryMsg: ChatMessage = {
      role: 'user',
      content: `<conversation_summary>\n${summary}\n</conversation_summary>\nContinue from here; the summary above replaces earlier messages.`,
      meta: { summary: true, timestamp: Date.now() },
    };
    // Like Claude Code: the files the work was on (current text) and the checklist come back right after the summary.
    const reattached = await this.reattachFiles(older.filter((m) => m !== request), recent, model.contextWindow);
    const head = reattached ? [summaryMsg, reattached] : [summaryMsg];
    const messages = request ? [...head, request, ...recent] : [...head, ...recent];
    const after = this.tokens(estimateMessagesTokens(messages));
    const details = compactionDetails(older.filter((m) => !m.meta?.reattached), request, recent, before, after, method);
    summaryMsg.meta = { ...summaryMsg.meta, compaction: details };
    return { messages, summary, removed: older.length - (request ? 1 : 0), before, after, details };
  }

  /**
   * A hidden message with the current text of the files most recently read or edited in the summarised part (those
   * the recent window does not already show), up to ~15% of the window, and the checklist. Undefined when there is
   * nothing to re-attach or no source is configured.
   */
  private async reattachFiles(older: ChatMessage[], recent: ChatMessage[], window: number): Promise<ChatMessage | undefined> {
    const src = this.opts.reattach;
    if (!src) {
      return undefined;
    }
    const shown = new Set(recentlyReadFiles(recent));
    let room = Math.floor(window * REATTACH_SHARE * CHARS_PER_TOKEN);
    const parts: string[] = [];
    for (const p of recentlyReadFiles(older).filter((f) => !shown.has(f)).slice(0, 12)) {
      const text = await src.readFile(p).catch(() => undefined);
      if (text === undefined) {
        continue;
      }
      const block = `<file path="${p.replace(/"/g, '&quot;')}">\n${text}\n</file>`;
      if (block.length > room) {
        continue;
      }
      parts.push(block);
      room -= block.length;
    }
    const todos = src.todos?.() ?? [];
    if (todos.length) {
      parts.push(`<checklist>\n${todos.map((t) => `- [${t.status === 'done' ? 'x' : t.status === 'in_progress' ? '>' : t.status === 'skipped' ? '-' : ' '}] ${t.id}. ${t.title}`).join('\n')}\n</checklist>`);
    }
    if (!parts.length) {
      return undefined;
    }
    return {
      role: 'user',
      content: `<reattached_after_compaction>\nCurrent content of files you worked on before the summary (re-read from disk), and the checklist:\n\n${parts.join('\n\n')}\n</reattached_after_compaction>`,
      meta: { hidden: true, reattached: true, timestamp: Date.now() },
    };
  }

  private async summarise(
    provider: LLMProvider,
    model: ModelInfo,
    priorSummaries: string[],
    transcript: string,
    signal?: AbortSignal,
    focus?: string,
    maxTokens = 1500
  ): Promise<string> {
    const prompt = `You are compressing an AI coding assistant's conversation so work can continue in a smaller context window.
Write a dense, factual summary in this exact structure (markdown headings, terse bullets, no filler):

## Task & goals
## Decisions & constraints
## Files touched (path → what changed / why)
## Key findings (APIs, code structure, errors seen)
## Current state & next steps
## Open questions

Preserve exact file paths, identifiers, commands, error messages and numbers. Do not invent anything.${focus?.trim() ? `\n\nThe user asked this summary to focus on: ${focus.trim()}\nKeep everything about that in full detail; other topics may be shortened.` : ''}`;
    const messages: ChatMessage[] = [
      { role: 'system', content: prompt },
      {
        role: 'user',
        content: `${priorSummaries.length ? `Previous summary:\n${priorSummaries.join('\n\n')}\n\n---\n\n` : ''}Transcript to summarise:\n\n${transcript}`,
      },
    ];
    let out = '';
    // A server that accepts the request and then hangs must not leave the run on "Compacting…": after 4 minutes the
    // summary is abandoned and compact() falls back to truncation (or, when asked by the user, reports the failure).
    const limited = signal ? AbortSignal.any([signal, AbortSignal.timeout(240_000)]) : AbortSignal.timeout(240_000);
    // Metered: the summary request is booked to the chat it compacts (the run's usage owner) as `compaction`.
    for await (const ev of meteredChat(provider, { model: model.modelId, messages, temperature: 0, think: false, maxTokens: Math.min(maxTokens, Math.floor(model.contextWindow / 4)), contextWindow: model.contextWindow, keepAlive: this.opts.keepAlive, signal: limited }, { purpose: 'compaction', model })) {
      if (ev.type === 'text') {
        out += ev.text;
      }
    }
    if (!out.trim()) {
      throw new Error('the model returned an empty summary');
    }
    return out.trim();
  }
}
