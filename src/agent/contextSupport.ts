// Context-management helpers the agent loop wires in: output reservation, image pricing, file re-attachment after a
// compaction, the instruction budget, instructions found mid-turn, and superseded file reads.
import * as fs from 'fs/promises';
import * as path from 'path';
import type { WorkspaceContext } from '../context/workspaceContext';
import { requestOutputTokens } from '../context/contextManager';
import { instructionChars as instructionCharsFor, instructionKey, instructionText, subfolderInstructionFiles } from '../context/instructions';
import { ruleApplies } from '../context/ruleConditions';
import type { ImageTokenKind } from '../context/tokenizer';
import type { StaleRead } from '../context/readTracker';
import { anthropicBudget, ANSWER_ROOM } from '../providers/thinkingParams';
import { thinkingStyle } from '../providers/anthropic';
import { ChatMessage, ModelInfo, ToolCall } from '../types';
import type { HookRunner } from './hooks';

export { ReadTracker } from '../context/readTracker';
export const instructionChars = instructionCharsFor;

/** The `max_tokens` / `num_predict` of an agent request (see requestOutputTokens), from the model and thinking level. */
export function outputTokensFor(o: { configured: number; model: ModelInfo; providerType: string; think?: boolean | string }): number {
  const style = o.providerType === 'anthropic' ? thinkingStyle(o.model.modelId) : undefined;
  const level = typeof o.think === 'string' && ['low', 'medium', 'high', 'max'].includes(o.think) ? (o.think as 'low' | 'medium' | 'high' | 'max') : 'medium';
  return requestOutputTokens({
    configured: o.configured,
    window: o.model.contextWindow,
    providerType: o.providerType,
    think: o.think,
    modelMax: o.model.maxOutputTokens,
    style,
    thinkingTokens: style === 'budget' ? anthropicBudget(level, o.model.maxOutputTokens) + ANSWER_ROOM : undefined,
  });
}

/** How the provider behind a model counts image tokens. */
export function imageKindFor(providerType: string, model: Pick<ModelInfo, 'modelId' | 'remote'>): ImageTokenKind {
  if (providerType === 'anthropic' || /claude/i.test(model.modelId)) {
    return 'anthropic';
  }
  if (model.remote && /(^|\/)(gpt-|o\d|chatgpt)/i.test(model.modelId)) {
    return 'openai';
  }
  return 'default';
}

/** Largest file re-attached after a compaction (its share of the window is checked by the context manager). */
const REATTACH_MAX_BYTES = 512 * 1024;

/** Reads a file a tool call named (relative to `root`, or absolute inside it) for re-attachment after a compaction. */
export function reattachReader(root: string | undefined): (p: string) => Promise<string | undefined> {
  return async (p) => {
    if (!root) {
      return undefined;
    }
    const abs = path.resolve(root, p);
    const rel = path.relative(root, abs);
    if (rel.startsWith('..') || path.isAbsolute(rel)) {
      return undefined;
    }
    try {
      const st = await fs.stat(abs);
      if (!st.isFile() || st.size > REATTACH_MAX_BYTES) {
        return undefined;
      }
      const text = await fs.readFile(abs, 'utf8');
      return text.includes('\u0000') ? undefined : text;
    } catch {
      return undefined;
    }
  };
}

/**
 * The workspace as the prompt builder sees it, with instruction files budgeted at `maxChars` instead of the fixed
 * default (the prompt builder asks for `loadInstructions(undefined, paths)`). Everything else is the workspace itself.
 */
export function withInstructionBudget(workspace: WorkspaceContext, maxChars: number): WorkspaceContext {
  return new Proxy(workspace, {
    get(target, prop) {
      if (prop === 'loadInstructions') {
        return (max: number | undefined, paths?: readonly string[]) => target.loadInstructions(max ?? maxChars, paths);
      }
      const v = Reflect.get(target, prop, target) as unknown;
      return typeof v === 'function' ? (v as (...a: unknown[]) => unknown).bind(target) : v;
    },
  });
}

/** File paths a tool call names (`path`, `files[].path`, `cwd`, `dir`), as given. */
export function pathsOfCall(call: Pick<ToolCall, 'arguments'>): string[] {
  let a: Record<string, unknown> | undefined;
  try {
    a = JSON.parse(call.arguments) as Record<string, unknown>;
  } catch {
    return [];
  }
  if (!a || typeof a !== 'object') {
    return [];
  }
  const out: unknown[] = [a.path, a.file_path, a.cwd, a.dir, a.directory, ...(Array.isArray(a.files) ? (a.files as { path?: unknown }[]).map((f) => (typeof f === 'string' ? f : f?.path)) : [])];
  return out.filter((p): p is string => typeof p === 'string' && !!p.trim() && p.length < 500 && !p.startsWith('lp-cache://'));
}

/**
 * Instructions that apply to files the agent reaches mid-turn: a subfolder's AGENTS.md / CLAUDE.md (from the touched
 * file's folder up to the root, each once per session) and conditional rules (`paths:` / `globs:`) the touched files
 * match that were not in force at the start of the turn. Delivered as a hidden user note after the tool results,
 * so the system prompt (and the prompt cache) stays as it was.
 */
export class InstructionScout {
  /** Instruction files (by instructionKey) already in context for this session. */
  readonly loaded = new Set<string>();

  constructor(
    private readonly root: string | undefined,
    private readonly workspace: Pick<WorkspaceContext, 'conditionalRulesFor'>,
    private readonly maxChars: number
  ) {}

  /** Marks conditional rules already in the prompt (by file) so they are not injected again. */
  markLoaded(files: readonly string[]): void {
    files.forEach((f) => this.loaded.add(instructionKey(f)));
  }

  /** The note for this step's calls, or undefined when they reach no new instructions. */
  async noteFor(calls: readonly ToolCall[]): Promise<{ message: ChatMessage; labels: string[] } | undefined> {
    const root = this.root;
    if (!root) {
      return undefined;
    }
    const targets = [...new Set(calls.flatMap((c) => pathsOfCall(c)))];
    if (!targets.length) {
      return undefined;
    }
    const found: { file: string; label: string }[] = [];
    for (const t of targets) {
      for (const file of await subfolderInstructionFiles(root, t, this.loaded).catch(() => [] as string[])) {
        if (!found.some((f) => f.file === file)) {
          found.push({ file, label: path.relative(root, file).replace(/\\/g, '/') });
        }
      }
    }
    const rel = targets.map((t) => path.relative(root, path.resolve(root, t)).replace(/\\/g, '/')).filter((r) => r && !r.startsWith('..'));
    for (const f of this.workspace.conditionalRulesFor(rel)) {
      if (f.paths && ruleApplies(f.paths, rel) && !this.loaded.has(instructionKey(f.file)) && !found.some((x) => x.file === f.file)) {
        found.push({ file: f.file, label: f.label });
      }
    }
    if (!found.length) {
      return undefined;
    }
    let room = this.maxChars;
    const parts: string[] = [];
    const labels: string[] = [];
    for (const f of found) {
      this.loaded.add(instructionKey(f.file));
      const text = await instructionText(f.file, [root]).catch(() => '');
      if (!text || room < 200) {
        continue;
      }
      const body = text.length > room ? `${text.slice(0, room - 15)}\n…(truncated)` : text;
      room -= body.length;
      parts.push(`<instructions source="${f.label.replace(/"/g, '&quot;')}">\n${body}\n</instructions>`);
      labels.push(f.label);
    }
    if (!parts.length) {
      return undefined;
    }
    return {
      labels,
      message: {
        role: 'user',
        content: `Project instructions for the files you just worked with (they apply from now on, alongside the earlier ones):\n\n${parts.join('\n\n')}`,
        meta: { hidden: true, instructions: labels, timestamp: Date.now() },
      },
    };
  }
}

/** The history with the results of `stale` reads (single-file reads of files read again after a change) stubbed. */
export function supersededReads(messages: ChatMessage[], stale: readonly StaleRead[]): ChatMessage[] {
  if (!stale.length) {
    return messages;
  }
  const byCall = new Map(stale.map((s) => [s.callId, s]));
  let changed = false;
  const out = messages.map((m) => {
    const s = m.role === 'tool' && m.toolCallId ? byCall.get(m.toolCallId) : undefined;
    if (!s || m.meta?.pruned || m.content.length < 400) {
      return m;
    }
    changed = true;
    const name = path.basename(s.file);
    return { ...m, content: `[read_file result superseded: ${name} changed and was read again at step ${s.step} — the newer result below is current]`, meta: { ...m.meta, pruned: true } };
  });
  return changed ? out : messages;
}

/** PreCompact for a compaction the user asked for (`/compact [focus]`): trigger `manual`, the focus as custom_instructions. */
export async function runManualPreCompact(hooks: Pick<HookRunner, 'has' | 'run'> | undefined, sessionId: string, focus: string, cwd?: string): Promise<void> {
  if (hooks?.has('PreCompact')) {
    await hooks.run('PreCompact', { session_id: sessionId, trigger: 'manual', custom_instructions: focus }, { cwd, matchKey: 'manual' });
  }
}
