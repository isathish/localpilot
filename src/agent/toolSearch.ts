import { estimateToolsTokens } from '../context/tokenizer';
import { ProviderConfig, Tool, ToolDefinition } from '../types';

/**
 * Deferred MCP tools (like Claude Code's ToolSearch). A chat with many MCP tools would spend a large part of the
 * context window on schemas the model never uses, and APIs cap how many tools one request may carry. Past a threshold
 * the MCP tools are left out of the request and a `tool_search` meta-tool is offered instead: it finds tools by
 * keyword and loads their full schemas for the rest of the chat. The offered list only grows (loaded tools stay), so the
 * prompt prefix stays cacheable.
 */

export type DeferMode = 'auto' | 'always' | 'never';

export const TOOL_SEARCH = 'tool_search';
/** `auto` defers MCP tools when there are more than this many. */
export const DEFER_TOOL_COUNT = 40;
/** `auto` defers MCP tools when their schemas take more than this share of the context window. */
export const DEFER_WINDOW_SHARE = 0.1;

/** Most tools one request may carry, by provider type (OpenAI and VS Code's language model API: 128). */
export function providerToolCap(type: ProviderConfig['type']): number {
  return type === 'openai' || type === 'vscode-lm' ? 128 : type === 'anthropic' ? 512 : Number.POSITIVE_INFINITY;
}

/** MCP tools are the ones deferred; `mcp_read_resource` is a single small built-in-like tool and stays. */
export const isDeferrable = (t: Tool): boolean => t.definition.name.startsWith('mcp_') && t.definition.name !== 'mcp_read_resource';

export interface DeferralPlan {
  /** Tools sent with the request (tool_search included when anything is deferred). */
  offered: Tool[];
  /** Tools left out; tool_search finds and loads them. */
  deferred: Tool[];
}

/**
 * Splits the turn's tools into offered and deferred. `loaded` are tools a tool_search already loaded in this chat:
 * they stay offered. The hard cap applies in every mode: what does not fit is deferred (MCP tools first, then the
 * last built-ins in registry order).
 */
export function planToolDeferral(tools: readonly Tool[], o: { mode: DeferMode; contextWindow: number; cap: number; loaded: ReadonlySet<string> }): DeferralPlan & { search: boolean } {
  const mcp = tools.filter(isDeferrable);
  const mcpTokens = estimateToolsTokens(mcp.map((t) => t.definition));
  const deferMcp = o.mode === 'always' ? mcp.length > 0 : o.mode === 'auto' ? mcp.length > DEFER_TOOL_COUNT || mcpTokens > o.contextWindow * DEFER_WINDOW_SHARE : false;
  let deferred = new Set(deferMcp ? mcp.filter((t) => !o.loaded.has(t.definition.name)).map((t) => t.definition.name) : []);
  let offered = tools.filter((t) => !deferred.has(t.definition.name));
  // The hard cap counts tool_search itself, which is offered as soon as anything is deferred.
  if (Number.isFinite(o.cap) && offered.length + (deferred.size ? 1 : 0) > o.cap) {
    const over = offered.length - (o.cap - 1);
    // Unloaded MCP tools go first, then built-ins from the end of the registry; loaded MCP tools last (the model asked for them).
    const order = [...offered.filter((t) => isDeferrable(t) && !o.loaded.has(t.definition.name)), ...offered.filter((t) => !isDeferrable(t)).reverse(), ...offered.filter((t) => isDeferrable(t) && o.loaded.has(t.definition.name))];
    const drop = new Set(order.slice(0, over).map((t) => t.definition.name));
    deferred = new Set([...deferred, ...drop]);
    offered = offered.filter((t) => !drop.has(t.definition.name));
  }
  return { offered, deferred: tools.filter((t) => deferred.has(t.definition.name)), search: deferred.size > 0 };
}

/** Per chat: tools a tool_search loaded (kept for the rest of the chat). Most recently used chats only. */
const loadedBySession = new Map<string, Set<string>>();

export function loadedTools(sessionId: string): Set<string> {
  let set = loadedBySession.get(sessionId);
  if (!set) {
    set = new Set();
    loadedBySession.set(sessionId, set);
    if (loadedBySession.size > 200) {
      loadedBySession.delete(loadedBySession.keys().next().value!);
    }
  }
  return set;
}

const words = (s: string) => s.toLowerCase().split(/[^a-z0-9]+/).filter((w) => w.length > 1);

/** Deferred tools ranked for a query: `select:a,b` picks by name; otherwise keyword hits in the name count most. */
export function searchTools(catalog: readonly ToolDefinition[], query: string, max = 5): ToolDefinition[] {
  const q = query.trim();
  const select = /^select:(.+)$/i.exec(q);
  if (select) {
    const names = select[1].split(',').map((n) => n.trim()).filter(Boolean);
    return names.map((n) => catalog.find((t) => t.name === n) ?? catalog.find((t) => t.name.endsWith(`__${n}`))).filter((t): t is ToolDefinition => !!t);
  }
  const exact = catalog.find((t) => t.name === q);
  if (exact) {
    return [exact];
  }
  const terms = words(q);
  if (!terms.length) {
    return [];
  }
  const scored = catalog
    .map((t) => {
      const name = words(t.name.replace(/__/g, ' '));
      const desc = words(t.description);
      const params = words(Object.keys(t.parameters?.properties ?? {}).join(' '));
      let score = 0;
      for (const w of terms) {
        if (name.includes(w)) {
          score += 5;
        } else if (name.some((n) => n.startsWith(w) || w.startsWith(n))) {
          score += 3;
        }
        if (desc.includes(w)) {
          score += 2;
        } else if (desc.some((d) => d.startsWith(w))) {
          score += 1;
        }
        if (params.includes(w)) {
          score += 1;
        }
      }
      return { t, score };
    })
    .filter((s) => s.score > 0)
    .sort((a, b) => b.score - a.score);
  return scored.slice(0, max).map((s) => s.t);
}

/** Names of the deferred tools for tool_search's description, grouped by server and capped. */
function deferredSummary(catalog: readonly ToolDefinition[]): string {
  const shown = catalog.slice(0, 150).map((t) => t.name);
  const more = catalog.length - shown.length;
  return `${shown.join(', ')}${more > 0 ? `, … and ${more} more` : ''}`;
}

/**
 * The tool_search meta-tool for one turn. `catalog` holds the deferred tools; `onLoad` makes the found ones callable
 * for the rest of the chat (the agent loop adds them to the request from the next step on).
 */
export function createToolSearchTool(catalog: () => readonly ToolDefinition[], onLoad: (names: string[]) => string[]): Tool {
  const list = catalog();
  return {
    definition: {
      name: TOOL_SEARCH,
      description: `Find and load tools that are available but not yet loaded (their schemas are left out to save context). Search by keywords ("github issue", "create ticket") or load by name with "select:name1,name2". Matching tools become callable from your next step on; call them directly then. Deferred tools: ${deferredSummary(list)}`,
      parameters: {
        type: 'object',
        properties: {
          query: { type: 'string', description: 'Keywords describing the capability, or "select:<tool name>[,<tool name>…]"' },
          max_results: { type: 'integer', description: 'Most tools to load (default 5)' },
        },
        required: ['query'],
      },
    },
    async execute(args) {
      const query = String(args.query ?? args._raw ?? '').trim();
      if (!query) {
        return { content: 'tool_search needs "query": keywords, or "select:<tool name>".', isError: true };
      }
      const max = Math.min(20, Math.max(1, Number(args.max_results) || 5));
      const found = searchTools(catalog(), query, max);
      if (!found.length) {
        return { content: `No deferred tool matches "${query}". Deferred tools: ${deferredSummary(catalog())}` };
      }
      const loaded = new Set(onLoad(found.map((t) => t.name)));
      const lines = found.map((t) => `- ${t.name}${loaded.has(t.name) ? '' : ' (not loaded: the request is at its tool limit)'}: ${t.description}\n  parameters: ${JSON.stringify(t.parameters)}`);
      return { content: `Loaded ${loaded.size} tool${loaded.size === 1 ? '' : 's'}; call ${loaded.size === 1 ? 'it' : 'them'} directly from now on:\n${lines.join('\n')}`, data: { loaded: [...loaded] } };
    },
  };
}
