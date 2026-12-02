// The chat features an ACP client with a full chat UI needs beyond the protocol (the Visual Studio extension): Auto and
// specialist modes, chat events (`_localpilot/session/event`: context meter, usage per turn, workers, compaction,
// memory, plan ready, fallbacks, recovery, steering), tool-call details (`_meta.localpilot` on tool_call_update), and
// the methods behind steering, checkpoints, @-mentions and the chat list's search, favourites and export. Everything
// here calls the CLI's own code (the task router, undo picker, session store, mention ranking, attachment reader).
import * as cp from 'child_process';
import * as fs from 'fs';
import * as path from 'path';
import { SPECIALISTS } from '../agent/builtinAgents';
import type { RunControl } from '../agent/runControl';
import { autoLabel, classifyTask, TaskRoute } from '../agent/taskRouter';
import { foldersOf, MentionEntry, rankMentions } from '../context/mentionSearch';
import { readUrl } from '../context/mentionResolvers';
import type { WorkspaceContext } from '../context/workspaceContext';
import type { SessionStore } from '../sessions/sessionStore';
import { AgentEvent, ALL_MODES, ChatMessage, isSpecialistId, Session, SPECIALIST_IDS, TurnUsage } from '../types';
import type { CheckpointService, RestoreType } from '../agent/checkpoints';
import type { ChangeTracker } from '../agent/changeTracker';
import { undoTo, undoTurns } from './undoPicker';

type Json = Record<string, unknown>;

/** The notification that carries chat events to clients that asked for them (`clientCapabilities._meta.localpilot.events`). */
export const ACP_EVENT_METHOD = '_localpilot/session/event';

/** The chat methods this module serves (advertised with the others in `initialize`). */
export const CHAT_EXT = {
  steer: '_localpilot/session/steer',
  unsteer: '_localpilot/session/unsteer',
  turns: '_localpilot/session/turns',
  rewind: '_localpilot/session/rewind',
  pin: '_localpilot/session/pin',
  exportChat: '_localpilot/session/export',
  search: '_localpilot/session/search',
  mentions: '_localpilot/mentions/search',
  stopWorker: '_localpilot/session/stopWorker',
} as const;

const CORE_MODE_INFO: Record<string, { name: string; description: string }> = {
  agent: { name: 'Agent', description: 'Reads, edits and runs commands to finish the task' },
  multitask: { name: 'Multitask', description: 'Splits the task and hands the pieces to background workers' },
  debug: { name: 'Debug', description: 'Reproduces the bug, fixes its cause and proves the fix' },
  plan: { name: 'Plan', description: 'Read-only: investigates and writes a plan' },
  ask: { name: 'Ask', description: 'Read-only: answers questions about the code' },
};

const BASE_NAMES: Record<string, string> = { agent: 'Agent', plan: 'Plan', ask: 'Ask', debug: 'Debug', multitask: 'Multitask' };

/** Pure: every mode an ACP chat offers: the five core modes, Auto, then the specialists (each runs in its base mode). */
export function acpModes(): { id: string; name: string; description: string }[] {
  const firstSentence = (s: string) => (/^[^.]*\./.exec(s)?.[0] ?? s).trim();
  return [
    ...ALL_MODES.map((id) => ({ id, ...CORE_MODE_INFO[id] })),
    { id: 'auto', name: 'Auto', description: 'Each message picks its mode (Ask, Plan, Agent, Debug or a specialist) from what it asks' },
    ...SPECIALIST_IDS.map((id) => ({ id, name: SPECIALISTS[id].label, description: `${firstSentence(SPECIALISTS[id].brief)} Runs in ${BASE_NAMES[SPECIALISTS[id].base] ?? SPECIALISTS[id].base} mode.` })),
  ];
}

/** Pure: the ids `session/set_mode` and `/mode` accept. */
export const ACP_MODE_IDS: readonly string[] = [...ALL_MODES, 'auto', ...SPECIALIST_IDS];

/** Pure: the mode id a chat shows: `auto`, a specialist (when it stands with its base mode) or the core mode. */
export function modeIdOf(s: Pick<Session, 'mode' | 'specialist' | 'autoMode'>): string {
  if (s.autoMode) {
    return 'auto';
  }
  return s.specialist && SPECIALISTS[s.specialist]?.base === s.mode ? s.specialist : s.mode;
}

/** Sets a chat's mode from an ACP mode id (core, `auto` or a specialist); false for an unknown id. */
export function applyModeId(s: Pick<Session, 'mode' | 'specialist' | 'autoMode'>, id: string): boolean {
  if ((ALL_MODES as readonly string[]).includes(id)) {
    s.mode = id as Session['mode'];
    s.specialist = undefined;
    s.autoMode = undefined;
    return true;
  }
  if (id === 'auto') {
    s.autoMode = true;
    return true;
  }
  if (isSpecialistId(id)) {
    s.mode = SPECIALISTS[id].base;
    s.specialist = id;
    s.autoMode = undefined;
    return true;
  }
  return false;
}

/**
 * Auto mode for one ACP turn: the task router picks the mode, specialist and model role from the message (as the REPL
 * and VS Code do). Undefined when the chat is not in Auto mode or the prompt is a command's expansion.
 */
export function autoRoute(s: Pick<Session, 'mode' | 'specialist' | 'autoMode'>, text: string, images: number): { route: TaskRoute; event: Json } | undefined {
  if (!s.autoMode || !text.trim()) {
    return undefined;
  }
  const route = classifyTask({ text, images, attachments: 0, hasFolder: true });
  s.mode = route.mode;
  s.specialist = route.specialist;
  return { route, event: { kind: 'auto_mode', mode: route.mode, ...(route.specialist ? { specialist: route.specialist } : {}), label: autoLabel(route), reason: route.reason } };
}

/** Pure: the `_meta.localpilot` of a finished tool call: exit code, duration and a test run's counts. */
export function toolMeta(p: Json): Json | undefined {
  const data = (p.data && typeof p.data === 'object' ? p.data : {}) as Json;
  const out: Json = {};
  if (typeof p.durationMs === 'number') {
    out.durationMs = p.durationMs;
  }
  if (typeof data.exitCode === 'number' || data.exitCode === null) {
    out.exitCode = data.exitCode;
  }
  if (data.detached === true) {
    out.detached = true;
  }
  const t = data.tests as { passed?: number; failed?: number; skipped?: number; runner?: string; failures?: { name?: string; file?: string; line?: number; message?: string }[] } | undefined;
  if (t && typeof t === 'object') {
    out.tests = {
      passed: t.passed ?? 0,
      failed: t.failed ?? 0,
      skipped: t.skipped ?? 0,
      runner: t.runner ?? '',
      failures: (t.failures ?? []).slice(0, 20).map((f) => ({ name: f.name ?? '', ...(f.file ? { file: f.file } : {}), ...(f.line ? { line: f.line } : {}), ...(f.message ? { message: String(f.message).slice(0, 300) } : {}) })),
    };
  }
  if (p.denied === true) {
    out.denied = true;
  }
  return Object.keys(out).length ? out : undefined;
}

/** Live output of running commands, for `tool_call_update` content while the command runs (bounded, throttled). */
export class LiveOutput {
  private readonly text = new Map<string, string>();
  private readonly sent = new Map<string, number>();

  constructor(private readonly max = 8000, private readonly everyMs = 250) {}

  /** Adds a chunk; returns the output to send now, or undefined while throttled. */
  push(id: string, chunk: string, now = Date.now()): string | undefined {
    const all = (this.text.get(id) ?? '') + chunk;
    this.text.set(id, all.length > this.max * 2 ? all.slice(-this.max) : all);
    if (now - (this.sent.get(id) ?? 0) < this.everyMs) {
      return undefined;
    }
    this.sent.set(id, now);
    const t = this.text.get(id)!;
    return t.length > this.max ? `… ${t.slice(-this.max)}` : t;
  }

  done(id: string): void {
    this.text.delete(id);
    this.sent.delete(id);
  }
}

/** A short, one-line "what the worker is doing" from a tool call (the lane's activity). */
function activity(name: string, args: Json): string {
  const s = (v: unknown, n = 60) => {
    const t = typeof v === 'string' ? v : '';
    return t.length > n ? `${t.slice(0, n - 1)}…` : t;
  };
  switch (name) {
    case 'read_file': return `Reading ${s(args.path)}`;
    case 'edit_file': case 'write_file': case 'apply_patch': return `Editing ${s(args.path)}`;
    case 'run_command': return `Running ${s(args.command)}`;
    case 'grep_search': case 'file_search': return `Searching ${s(args.query ?? args.pattern)}`;
    case 'list_dir': return `Exploring ${s(args.path) || 'the folder'}`;
    default: return name.replace(/_/g, ' ');
  }
}

/**
 * Pure: the chat event an agent event becomes for an ACP client, or undefined. Covers the context meter, compaction,
 * memory notes, workers (subagent lanes and what each is doing), steering delivered, model fallbacks, transient
 * retries, spending limits and self-healing cards.
 */
export function chatEvent(e: AgentEvent): Json | undefined {
  const p = (e.payload && typeof e.payload === 'object' ? e.payload : {}) as Json;
  const childId = typeof p.childId === 'string' ? p.childId : undefined;
  switch (e.type) {
    case 'context':
      return childId || typeof p.contextTokens !== 'number' ? undefined : { kind: 'context', contextTokens: p.contextTokens, contextWindow: typeof p.contextWindow === 'number' ? p.contextWindow : 0 };
    case 'compaction':
      return childId ? undefined : { kind: 'compaction', before: Number(p.before ?? 0), after: Number(p.after ?? 0), removed: Number(p.removed ?? 0) };
    case 'memory':
      return Array.isArray(p.saved) && p.saved.length ? { kind: 'memory', saved: p.saved.map(String).slice(0, 10) } : undefined;
    case 'subagent_start':
      return childId ? { kind: 'worker', childId, status: 'running', agent: String(p.agent ?? 'worker'), label: String(p.label ?? '') || String(p.prompt ?? '').split('\n')[0].slice(0, 80), ...(typeof p.model === 'string' ? { model: p.model } : {}) } : undefined;
    case 'subagent_end':
      return childId
        ? {
            kind: 'worker',
            childId,
            agent: String(p.agent ?? 'worker'),
            status: p.error ? (p.error === 'Stopped by user' ? 'stopped' : 'failed') : 'done',
            ...(p.error ? { error: String(p.error) } : {}),
            ...(Array.isArray(p.writtenFiles) ? { files: p.writtenFiles.length } : {}),
          }
        : undefined;
    case 'tool_start':
      return childId ? { kind: 'worker', childId, status: 'running', activity: activity(String(p.name ?? ''), (p.args ?? {}) as Json) } : undefined;
    case 'steer':
      return childId ? undefined : { kind: 'steer', ids: Array.isArray(p.ids) ? p.ids.map(String) : [], count: Number(p.count ?? 0) };
    case 'route':
      return childId ? undefined : { kind: 'route', wanted: String(p.wanted ?? ''), used: String(p.used ?? ''), usedName: String(p.usedName ?? p.used ?? ''), reason: String(p.reason ?? '') };
    case 'retry':
      return childId ? undefined : { kind: 'retry', attempt: Number(p.attempt ?? 0), max: Number(p.max ?? 0), message: String(p.message ?? p.reason ?? '') };
    case 'budget':
      return { kind: 'budget', level: String(p.level ?? 'warn'), message: String(p.message ?? '') };
    case 'recovery': {
      if (typeof p.id !== 'string') {
        return undefined;
      }
      const outcome = p.outcome as { status?: string } | string | undefined;
      return {
        kind: 'recovery',
        id: p.id,
        phase: String(p.phase ?? ''),
        title: String(p.title ?? 'Self-healing'),
        ...(typeof p.decision === 'string' ? { decision: p.decision } : {}),
        ...(typeof p.rootCause === 'string' ? { rootCause: p.rootCause } : {}),
        ...(typeof p.attempt === 'number' ? { attempt: p.attempt, max: Number(p.max ?? 0) } : {}),
        ...(outcome ? { outcome: typeof outcome === 'string' ? outcome : String(outcome.status ?? '') } : {}),
      };
    }
  }
  return undefined;
}

/** Pure: the usage event of a finished turn: its last answer's `meta.usage` (tokens, cost), timing and the chat's totals. */
export function usageEvent(s: Session, fromIndex: number, end: Json | undefined): Json | undefined {
  const answer = s.messages.slice(fromIndex).reverse().find((m) => m.role === 'assistant' && m.meta?.usage);
  const u = answer?.meta?.usage as TurnUsage | undefined;
  if (!u && !end) {
    return undefined;
  }
  const total = s.usage;
  return {
    kind: 'usage',
    in: u?.in ?? Number(end?.promptTokens ?? 0),
    out: u?.out ?? Number(end?.completionTokens ?? 0),
    cached: u?.cached ?? 0,
    requests: u?.requests ?? 0,
    ...(u?.costUsd !== undefined ? { costUsd: u.costUsd } : {}),
    ...(u?.estimated ? { estimated: true } : {}),
    ...(u?.unpriced ? { unpriced: u.unpriced } : {}),
    ...(typeof end?.durationMs === 'number' ? { durationMs: end.durationMs } : {}),
    ...(typeof end?.steps === 'number' ? { steps: end.steps, toolCalls: Number(end.toolCalls ?? 0) } : {}),
    ...(typeof (answer?.meta?.model ?? end?.model) === 'string' ? { model: String(answer?.meta?.model ?? end?.model) } : {}),
    ...(total ? { totalTokens: (total.promptTokens ?? 0) + (total.completionTokens ?? 0) + (total.cacheReadTokens ?? 0), ...(total.costUsd !== undefined ? { totalCostUsd: total.costUsd } : {}) } : {}),
    ...(typeof s.contextTokens === 'number' ? { contextTokens: s.contextTokens } : {}),
  };
}

/**
 * Plan mode produced a checklist: the plan is kept as `.localpilot/plans/<slug>.plan.md` (as VS Code does) and the chat
 * remembers it for the "Prepared plan" card. Returns the `plan_ready` event, or undefined when there is no plan.
 */
export function savePlan(s: Session, text: string, root: string, write: (file: string, body: string) => void = (f, b) => {
  fs.mkdirSync(path.dirname(f), { recursive: true });
  fs.writeFileSync(f, b, 'utf8');
}): Json | undefined {
  const todos = s.todos ?? [];
  if (s.mode !== 'plan' || !todos.length) {
    return undefined;
  }
  const heading = text.match(/^#{1,3}\s+(.+)$/m)?.[1]?.trim();
  const firstLine = text.split('\n').map((l) => l.trim()).find((l) => l && !/^#|^[-*\d]|^```|^Understood as:/i.test(l)) ?? '';
  const title = (heading || s.title || 'Plan').replace(/[*_`]/g, '').slice(0, 80);
  const summary = firstLine.replace(/[*_`]/g, '').slice(0, 160);
  const slug = title.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 40) || 'plan';
  const rel = `.localpilot/plans/${slug}-${s.id.slice(-6)}.plan.md`;
  const body = `# ${title}\n\n${summary ? `${summary}\n\n` : ''}${text.trim()}\n\n## Checklist\n${todos.map((t) => `- [${t.status === 'done' ? 'x' : ' '}] ${t.title}${t.agent ? ` _(${t.agent})_` : ''}`).join('\n')}\n`;
  let file = rel;
  try {
    write(path.join(root, rel), body);
  } catch {
    file = '';
  }
  s.plan = { file, title, summary };
  return { kind: 'plan_ready', title, summary, file: file ? path.join(root, file) : '', steps: todos.map((t) => t.title) };
}

/** The prompt that runs a prepared plan (VS Code's Build button). */
export const BUILD_PLAN_PROMPT = 'Implement the plan: run the checklist with run_todos_parallel, then verify the combined result and summarise.';

/** Mentions that resolve to context the CLI can read (`@codebase`, `@workspace`, `@git`, `@https://…`). */
const SPECIAL_MENTIONS: { ref: string; detail: string }[] = [
  { ref: 'codebase', detail: 'Whole project: structure, imports, related files' },
  { ref: 'workspace', detail: 'Project file tree' },
  { ref: 'git', detail: 'git status and diff' },
];

/** Pure: the special mentions and `@https://…` links in a prompt, in order, each once. */
export function specialMentions(text: string): string[] {
  const out: string[] = [];
  for (const m of text.matchAll(/(?:^|\s)[@#](codebase|workspace|git)(?![\w./-])/g)) {
    if (!out.includes(m[1])) {
      out.push(m[1]);
    }
  }
  for (const m of text.matchAll(/(?:^|\s)@(https?:\/\/[^\s<>"]+)/g)) {
    const url = m[1].replace(/[.,;:!?)\]]+$/, '');
    if (!out.includes(url)) {
      out.push(url);
    }
  }
  return out;
}

/**
 * The prompt with its special mentions read and attached in front (as the chat and the REPL attach them): the project
 * overview, file tree, git state or a web page. Path mentions stay as typed (the client sends them as links).
 */
export async function expandMentions(text: string, read: (ref: string) => Promise<string>): Promise<string> {
  const refs = specialMentions(text);
  if (!refs.length) {
    return text;
  }
  const blocks = await Promise.all(refs.map((r) => read(r).catch((e) => `<attachment path="${r}" error="unreadable">(${e instanceof Error ? e.message : String(e)})</attachment>`)));
  const kept = blocks.filter((b) => b && b.trim());
  return kept.length ? `${kept.join('\n\n')}\n\n${text}` : text;
}

/**
 * How a special mention is read for an ACP turn: `@https://…` through the network approval (the editor asks the user
 * when approvals.network is `ask`, as every network action over ACP), the rest by the workspace's attachment reader.
 */
export function mentionReader(workspace: Pick<WorkspaceContext, 'readAttachment'>, root: string, query: string, approveUrl: (url: string) => Promise<boolean>): (ref: string) => Promise<string> {
  return (ref) => (/^https?:\/\//i.test(ref) ? readUrl(ref, approveUrl) : workspace.readAttachment(ref, root, { query }));
}

const SKIP_DIRS = new Set(['node_modules', '.git', 'dist', 'out', 'build', '.venv', '__pycache__', '.next', 'target', 'coverage', 'bin', 'obj', '.vs', '.vscode-test']);
const fileCache = new Map<string, { at: number; files: string[] }>();

/** The folder's files (relative, `/`-separated): `git ls-files` when it is a repository, else a bounded walk. */
export function listFiles(root: string, max = 5000, now = Date.now()): string[] {
  const hit = fileCache.get(root);
  if (hit && now - hit.at < 30_000) {
    return hit.files;
  }
  let files: string[] = [];
  try {
    const out = cp.execFileSync('git', ['ls-files', '--cached', '--others', '--exclude-standard'], { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], maxBuffer: 64 * 1024 * 1024, timeout: 10_000, windowsHide: true });
    files = out.split('\n').map((l) => l.trim()).filter(Boolean).slice(0, max);
  } catch {
    const walk = (dir: string, rel: string) => {
      if (files.length >= max) {
        return;
      }
      let entries: fs.Dirent[] = [];
      try {
        entries = fs.readdirSync(dir, { withFileTypes: true });
      } catch {
        return;
      }
      for (const d of entries) {
        if (files.length >= max) {
          return;
        }
        const r = rel ? `${rel}/${d.name}` : d.name;
        if (d.isDirectory()) {
          if (!SKIP_DIRS.has(d.name) && !d.name.startsWith('.')) {
            walk(path.join(dir, d.name), r);
          }
        } else if (d.isFile()) {
          files.push(r);
        }
      }
    };
    walk(root, '');
  }
  fileCache.set(root, { at: now, files });
  return files;
}

/** Pure: the `@` menu for `query`: special mentions, then files and folders ranked like VS Code's menu, then a typed URL. */
export function mentionItems(query: string, files: readonly string[], limit = 20): { ref: string; label: string; detail: string; kind: string }[] {
  const q = query.replace(/^@/, '').trim();
  if (/^https?:\/\//i.test(q)) {
    return [{ ref: q, label: q, detail: 'Fetch this web page and attach it', kind: 'url' }];
  }
  const specials = SPECIAL_MENTIONS.filter((m) => !q || m.ref.startsWith(q.toLowerCase())).map((m) => ({ ref: m.ref, label: `@${m.ref}`, detail: m.detail, kind: 'special' }));
  const entries: MentionEntry[] = files.map((f) => ({ ref: f, display: f, kind: 'file' as const }));
  const hits = rankMentions(q, [...entries, ...foldersOf(entries)], { limit: Math.max(0, limit - specials.length) });
  return [...specials, ...hits.map((h) => ({ ref: h.ref, label: h.label, detail: h.desc, kind: h.kind }))].slice(0, limit);
}

/** What the chat methods need from the CLI. */
export interface ChatExtraDeps {
  storeFor(cwd: string): Promise<SessionStore>;
  /** The open chat by id (the ACP server's), for steering and rewinds. */
  session(id: string): Session | undefined;
  tracker: Pick<ChangeTracker, 'restoreTurn' | 'dropTurnsFrom' | 'turnOriginals' | 'settle'>;
  checkpoints?: Pick<CheckpointService, 'changedFiles' | 'restoreWorkspace' | 'dropFrom'>;
  /** Whether the chat is running a prompt (a rewind waits for it to stop). */
  running(id: string): boolean;
  cwd(): string;
}

/** The run control of each running ACP prompt, by session (steering and stopping one worker go through it). */
const controls = new Map<string, RunControl>();

/** A prompt started: its control can now be steered. */
export function registerRun(sessionId: string, control: RunControl): void {
  controls.set(sessionId, control);
}

/** The prompt ended: the steering messages it never took (the client sends them as the next prompt). */
export function endRun(sessionId: string, control: RunControl): string[] {
  if (controls.get(sessionId) === control) {
    controls.delete(sessionId);
  }
  return control.close().map((m) => m.content).filter((t) => t.trim());
}

function str(p: Json, key: string): string {
  const v = p[key];
  if (typeof v !== 'string' || !v) {
    throw Object.assign(new Error(`${key} is required`), { code: -32602 });
  }
  return v;
}

const cwdOf = (p: Json, d: ChatExtraDeps): string => (typeof p.cwd === 'string' && path.isAbsolute(p.cwd) ? p.cwd : d.cwd());

/** The `_localpilot/…` chat methods, by name (registered with the management methods). */
export function chatMethods(d: ChatExtraDeps): Record<string, (p: Json) => Promise<unknown>> {
  let steerSeq = 0;
  return {
    // A message for the running prompt: the loop reads it at its next step (false: no prompt runs, send it normally).
    [CHAT_EXT.steer]: async (p) => {
      const sid = str(p, 'sessionId');
      const text = typeof p.text === 'string' ? p.text.trim() : '';
      const images = Array.isArray(p.images) ? p.images.filter((x): x is string => typeof x === 'string') : [];
      const c = controls.get(sid);
      if (!c || (!text && !images.length)) {
        return { queued: false };
      }
      const id = `steer_${Date.now().toString(36)}${(steerSeq++).toString(36)}`;
      const ok = c.steer({ role: 'user', content: text, ...(images.length ? { images } : {}), meta: { steerId: id } } as ChatMessage);
      return ok ? { queued: true, id } : { queued: false };
    },
    // Withdraws a steering message the loop has not read yet.
    [CHAT_EXT.unsteer]: async (p) => {
      const m = controls.get(str(p, 'sessionId'))?.removeSteer(str(p, 'id'));
      return { removed: !!m, ...(m ? { text: m.content } : {}) };
    },
    // Stops one background worker of the running prompt (the rest go on).
    [CHAT_EXT.stopWorker]: async (p) => {
      const sid = str(p, 'sessionId');
      const c = controls.get(sid)?.find(str(p, 'childId'));
      if (c && c.id !== sid) {
        c.stop('Stopped by user');
        return { stopped: true };
      }
      return { stopped: false };
    },
    // The chat's turns with their checkpoints (the files a restore would put back), newest last.
    [CHAT_EXT.turns]: async (p) => {
      const s = d.session(str(p, 'sessionId'));
      if (!s) {
        throw Object.assign(new Error('Unknown session'), { code: -32602 });
      }
      const turns = undoTurns(s).slice(-20);
      return {
        turns: turns.map((t) => ({ n: t.n, index: t.index, prompt: t.prompt, checkpoint: t.key !== undefined, files: t.key === undefined ? 0 : d.tracker.turnOriginals(s.id, t.key).size })),
      };
    },
    // Restore checkpoint: the chat, the files or both go back to before that turn; the turn's prompt is returned.
    [CHAT_EXT.rewind]: async (p) => {
      const sid = str(p, 'sessionId');
      const s = d.session(sid);
      if (!s) {
        throw Object.assign(new Error('Unknown session'), { code: -32602 });
      }
      if (d.running(sid)) {
        throw Object.assign(new Error('That chat is running a prompt; stop it first.'), { code: -32000 });
      }
      const type: RestoreType = p.type === 'workspace' || p.type === 'task' ? p.type : 'both';
      const t = undoTurns(s).find((x) => x.index === Number(p.index));
      if (!t) {
        throw Object.assign(new Error(`No turn at message ${String(p.index)}`), { code: -32602 });
      }
      const store = await d.storeFor(cwdOf(p, d));
      const r = await undoTo(t, type, { session: s, store, tracker: d.tracker, checkpoints: d.checkpoints, ask: async () => undefined, style: { bold: (x) => x, dim: (x) => x, red: (x) => x, green: (x) => x, yellow: (x) => x, amber: (x) => x, cyan: (x) => x } });
      if (type !== 'workspace') {
        await store.flush(s);
      }
      return { ok: r.ok, message: r.message.charAt(0).toUpperCase() + r.message.slice(1), prompt: t.prompt };
    },
    [CHAT_EXT.pin]: async (p) => {
      const store = await d.storeFor(cwdOf(p, d));
      const id = str(p, 'sessionId');
      const cur = store.list().find((x) => x.id === id);
      if (!cur) {
        throw Object.assign(new Error(`No saved session "${id}"`), { code: -32602 });
      }
      if (!!cur.pinned !== (p.pinned === true)) {
        store.togglePin(id);
      }
      return { pinned: p.pinned === true };
    },
    [CHAT_EXT.exportChat]: async (p) => {
      const store = await d.storeFor(cwdOf(p, d));
      const id = str(p, 'sessionId');
      if (!store.has(id)) {
        throw Object.assign(new Error(`No saved session "${id}"`), { code: -32602 });
      }
      const live = d.session(id);
      if (live) {
        await store.flush(live);
      }
      return { title: store.list().find((x) => x.id === id)?.title ?? 'Chat', markdown: await store.exportMarkdown(id) };
    },
    // Chats whose title or messages contain the query, newest first, with the matching line.
    [CHAT_EXT.search]: async (p) => {
      const store = await d.storeFor(cwdOf(p, d));
      const q = typeof p.query === 'string' ? p.query : '';
      const byId = new Map(store.list().map((x) => [x.id, x]));
      return {
        sessions: store.search(q, 30).filter((h) => byId.has(h.id)).map((h) => ({ sessionId: h.id, title: byId.get(h.id)!.title, updatedAt: byId.get(h.id)!.updatedAt, snippet: h.snippet, ...(byId.get(h.id)!.pinned ? { pinned: true } : {}) })),
      };
    },
    [CHAT_EXT.mentions]: async (p) => {
      const root = cwdOf(p, d);
      return { items: mentionItems(typeof p.query === 'string' ? p.query : '', listFiles(root), typeof p.limit === 'number' ? Math.min(50, Math.max(1, p.limit)) : 20) };
    },
  };
}
