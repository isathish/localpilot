import * as vscode from 'vscode';
import { Tool, ToolContext, ToolDefinition, ToolResult } from '../types';
import { repairJson } from '../agent/healing/jsonRepair';
import { getConfig } from '../config';

/** Central registry of tools available to the agent (built-in + MCP + dynamic). */
export class ToolRegistry implements vscode.Disposable {
  private tools = new Map<string, Tool>();
  /** Tools shadowed by a later registration under the same name; restored when that one is disposed. */
  private shadowed = new Map<string, Tool[]>();
  private readonly _onDidChange = new vscode.EventEmitter<void>();
  readonly onDidChange = this._onDidChange.event;

  register(tool: Tool): vscode.Disposable {
    const name = tool.definition.name;
    const prev = this.tools.get(name);
    if (prev && prev !== tool) {
      this.shadowed.set(name, [...(this.shadowed.get(name) ?? []), prev]);
    }
    this.tools.set(name, tool);
    this._onDidChange.fire();
    return new vscode.Disposable(() => {
      const stack = this.shadowed.get(name) ?? [];
      if (this.tools.get(name) === tool) {
        const restored = stack.pop();
        if (restored) {
          this.tools.set(name, restored);
        } else {
          this.tools.delete(name);
        }
      } else {
        const i = stack.indexOf(tool);
        if (i >= 0) {
          stack.splice(i, 1);
        }
      }
      if (!stack.length) {
        this.shadowed.delete(name);
      }
      this._onDidChange.fire();
    });
  }

  registerAll(tools: Tool[]): vscode.Disposable {
    const ds = tools.map((t) => this.register(t));
    return vscode.Disposable.from(...ds);
  }

  get(name: string): Tool | undefined {
    return this.tools.get(name);
  }

  list(filter?: (t: Tool) => boolean): Tool[] {
    const all = [...this.tools.values()];
    return filter ? all.filter(filter) : all;
  }

  definitions(names?: string[]): ToolDefinition[] {
    const all = names ? names.map((n) => this.tools.get(n)).filter((t): t is Tool => !!t) : [...this.tools.values()];
    return all.map((t) => t.definition);
  }

  async execute(name: string, args: Record<string, unknown>, ctx: ToolContext): Promise<ToolResult> {
    const tool = this.tools.get(name);
    if (!tool) {
      return { content: `Unknown tool: ${name}. Available: ${[...this.tools.keys()].join(', ')}`, isError: true };
    }
    return raceToolCall(name, (c) => tool.execute(args, c), ctx, toolTimeoutMs(tool));
  }

  dispose(): void {
    this._onDidChange.dispose();
    this.tools.clear();
    this.shadowed.clear();
  }
}

/** Parse model-supplied JSON args leniently (local models sometimes emit trailing text or single quotes). */
export function parseArgs(raw: string): Record<string, unknown> {
  return parseToolArgs(raw).args;
}

export interface ParsedToolArgs {
  args: Record<string, unknown>;
  /** The arguments were not strict JSON but could be repaired: the repaired JSON text (to store in place of the raw one). */
  repaired?: string;
  /** The arguments look like JSON but could not be parsed or repaired: why. The call must not run. */
  invalid?: string;
}

/**
 * {@link parseArgs} with the verdict: strict JSON, JSON with prose around it, then the deterministic repairs of
 * self-healing (single quotes, trailing commas, unquoted keys, comments…). Text that is not JSON at all is kept as
 * `_raw` for tools that take a single argument; text that looks like JSON but stays broken is `invalid`.
 */
export function parseToolArgs(raw: string): ParsedToolArgs {
  if (!raw || !raw.trim()) {
    return { args: {} };
  }
  let error: string;
  try {
    const v: unknown = JSON.parse(raw);
    // A bare JSON string ("src/a.ts") is kept as `_raw`, like unquoted text, for tools that accept a single argument.
    return { args: typeof v === 'string' ? { _raw: v } : typeof v === 'object' && v && !Array.isArray(v) ? (v as Record<string, unknown>) : {} };
  } catch (e) {
    error = e instanceof Error ? e.message : String(e);
  }
  const start = raw.indexOf('{');
  const end = raw.lastIndexOf('}');
  if (start >= 0 && end > start) {
    try {
      const v: unknown = JSON.parse(raw.slice(start, end + 1));
      if (v && typeof v === 'object' && !Array.isArray(v)) {
        return { args: v as Record<string, unknown>, repaired: JSON.stringify(v) };
      }
    } catch {
      /* repaired below */
    }
  }
  const fixed = repairJson(raw);
  if (fixed.ok && fixed.value && typeof fixed.value === 'object' && !Array.isArray(fixed.value)) {
    return { args: fixed.value as Record<string, unknown>, repaired: JSON.stringify(fixed.value) };
  }
  if (fixed.ok && typeof fixed.value === 'string') {
    return { args: { _raw: fixed.value }, repaired: JSON.stringify(fixed.value) };
  }
  // Plain text (`src/a.ts`) is a single argument, not broken JSON.
  if (!/^\s*[{[]/.test(raw) && !/[{}]/.test(raw)) {
    return { args: { _raw: raw } };
  }
  return { args: {}, invalid: `${error.replace(/\s+/g, ' ').slice(0, 160)}${fixed.truncated ? ' (the JSON is cut off)' : ''}` };
}

/** The tool error for a call whose arguments are not valid JSON: says so plainly, so the model resends the whole call. */
export function invalidArgsMessage(name: string, raw: string, why: string): string {
  const shown = raw.length > 300 ? `${raw.slice(0, 300)}…` : raw;
  return `The arguments of this ${name} call were not valid JSON (${why}), so nothing was run. Arguments received: ${shown}\nSend the call again with the arguments as one complete JSON object, with double-quoted keys and strings, e.g. {"path": "src/index.ts"}.`;
}

/** How long after Stop a tool may still finish on its own (its real result beats a generic "Stopped"). */
export const STOP_GRACE_MS = 2000;

/** Tools with their own limits (run_command's timeout) or that legitimately run long (subagents, questions to the user). */
const UNLIMITED_TOOLS = new Set(['run_command', 'run_subagent', 'run_parallel_subagents', 'run_todos_parallel', 'ask_user', 'analyze_workspace', 'gather_context']);

/** The time limit of a tool: `localpilot.tools.timeouts[name]`, else the tool's own, else `localpilot.tools.timeoutSeconds`. 0 = none. */
export function toolTimeoutMs(tool: Tool): number {
  const cfg = getConfig().toolTimeouts;
  const own = cfg.perTool[tool.definition.name];
  if (own !== undefined) {
    return own * 1000;
  }
  if (tool.timeoutMs !== undefined) {
    return tool.timeoutMs;
  }
  return UNLIMITED_TOOLS.has(tool.definition.name) ? 0 : cfg.defaultSeconds * 1000;
}

/**
 * Runs one tool call so that Stop and a hung tool cannot block the agent: the call is raced against the run's abort
 * signal (after a short grace for tools that stop by themselves) and against `limitMs` of working time. Time spent
 * waiting for the user (approval prompts, questions) does not count. The tool's promise is left to settle on its own.
 */
export async function raceToolCall(name: string, run: (ctx: ToolContext) => Promise<ToolResult>, ctx: ToolContext, limitMs: number, graceMs = STOP_GRACE_MS): Promise<ToolResult> {
  let settle!: (r: ToolResult) => void;
  const outcome = new Promise<ToolResult>((resolve) => (settle = resolve));
  let timer: NodeJS.Timeout | undefined;
  let remaining = limitMs;
  let startedAt = Date.now();
  let waiting = 0;
  let done = false;
  const arm = () => {
    if (limitMs > 0 && waiting === 0 && !done) {
      startedAt = Date.now();
      timer = setTimeout(() => settle({ content: `Timed out after ${Math.round(limitMs / 1000)}s: ${name} did not finish, so its result is unknown. Try a smaller request, or another approach.`, isError: true }), Math.max(0, remaining));
    }
  };
  const pause = () => {
    if (waiting++ === 0 && timer) {
      clearTimeout(timer);
      timer = undefined;
      remaining -= Date.now() - startedAt;
    }
  };
  const resume = () => {
    if (--waiting === 0) {
      arm();
    }
  };
  function userWait<A extends unknown[], R>(fn: (...a: A) => Promise<R>): (...a: A) => Promise<R> {
    return async (...a: A): Promise<R> => {
      pause();
      try {
        return await fn(...a);
      } finally {
        resume();
      }
    };
  }
  const callCtx: ToolContext = {
    ...ctx,
    requestApproval: userWait(ctx.requestApproval.bind(ctx)),
    ...(ctx.approve ? { approve: userWait(ctx.approve.bind(ctx)) } : {}),
    ...(ctx.askUser ? { askUser: userWait(ctx.askUser.bind(ctx)) } : {}),
  };
  let graceTimer: NodeJS.Timeout | undefined;
  const onAbort = () => {
    graceTimer = setTimeout(() => settle({ content: `Stopped: the user pressed Stop while ${name} was running; it may not have finished.`, isError: true }), graceMs);
  };
  if (ctx.signal.aborted) {
    onAbort();
  } else {
    ctx.signal.addEventListener('abort', onAbort, { once: true });
  }
  arm();
  Promise.resolve()
    .then(() => run(callCtx))
    .then(settle, (e: unknown) => settle({ content: `Tool ${name} failed: ${e instanceof Error ? e.message : String(e)}`, isError: true }));
  try {
    return await outcome;
  } finally {
    clearTimeout(timer);
    done = true;
    clearTimeout(graceTimer);
    ctx.signal.removeEventListener('abort', onAbort);
  }
}
