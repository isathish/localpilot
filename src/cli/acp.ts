import * as path from 'path';
import * as readline from 'readline';
import { AgentEvent, ApprovalDecision, ApprovalOptions, Session, TodoItem } from '../types';
import { useClientFiles } from './acpFs';
import { planCodeApply } from '../agent/codeApplyPlan';
import { ACP_EVENT_METHOD, ACP_MODE_IDS, acpModes, applyModeId, chatEvent, LiveOutput, modeIdOf, toolMeta } from './acpChatExtra';

/**
 * `localpilot --acp`: the agent behind the Agent Client Protocol (JSON-RPC 2.0, one message per line on stdio), so
 * Zed, JetBrains IDEs and Neovim plugins can drive LocalPilot like any ACP agent. Supported: `initialize`,
 * `authenticate` (nothing to do), `session/new`, `session/load` (replays a saved chat), `session/prompt`,
 * `session/cancel`, `session/set_mode`, `session/set_model` and `session/set_config_option` (mode, model). Runs stream
 * back as `session/update` notifications; approvals become `session/request_permission` requests. Nothing is
 * approved without asking the client unless the user chose "always" for that kind in the session. A client that
 * advertises `fs.readTextFile` / `fs.writeTextFile` gets text documents read and saved through it (see acpFs.ts).
 * stdout carries JSON-RPC only (`claimStdout` sends every other write to stderr). `session/cancel` also settles the
 * session's requests still waiting on the client, so a client that never answers a permission prompt cannot hang it.
 */

export const ACP_PROTOCOL_VERSION = 1;

type ApprovalKind = 'terminal' | 'write' | 'delete' | 'network' | 'mcp';

/**
 * Pure: setting overrides for `--acp` without `--yes`, so every approval goes to the client: each kind asks (one set to
 * `never` stays refused) and no auto-mode reviewer answers for the user. Organization-policy floors still apply on top.
 */
export function acpApprovalOverrides(approvals: Record<ApprovalKind, string>): Record<string, unknown> {
  const out: Record<string, unknown> = { 'autoMode.enabled': false };
  for (const k of ['terminal', 'write', 'delete', 'network', 'mcp'] as const) {
    out[`approvals.${k}`] = approvals[k] === 'never' ? 'never' : 'ask';
  }
  return out;
}

export interface AcpRunRequest {
  session: Session;
  text: string;
  images: string[];
  cwd: string;
  signal: AbortSignal;
  /** Stops the run (session/cancel). */
  stop: () => void;
  emit(e: AgentEvent): void;
  requestApproval(title: string, detail: string, kind: ApprovalKind, opts?: ApprovalOptions): Promise<boolean | ApprovalDecision>;
  /** A custom command's model (its front matter `model:`). */
  modelRef?: string;
  /** A custom command's `allowed-tools` rules for this turn. */
  permissionAllow?: string[];
  /** Sends a chat event (`_localpilot/session/event`) for this session, to clients that asked for them. */
  notify?(event: Json): void;
}

/** A slash command as ACP's `available_commands_update` lists it (the name has no `/`). */
export interface AcpCommand {
  name: string;
  description: string;
  input?: { hint: string };
}

/**
 * What a `/name args` prompt does: `reply` answers it without a model turn (`/cost`, `/compact`…), `prompt` runs a
 * turn with that text instead (a skill, a custom command), with the command's model and allowed tools.
 */
export type AcpSlashResult = { reply: string } | { prompt: string; modelRef?: string; permissionAllow?: string[] };

/** A saved chat of a folder, for `_localpilot/session/list`. */
export interface AcpSessionInfo {
  sessionId: string;
  title: string;
  updatedAt: number;
  messageCount: number;
  pinned?: boolean;
}

/**
 * LocalPilot's ACP extension methods (the spec reserves names starting with `_` for extensions). Clients find out
 * which ones this agent serves from `agentCapabilities._meta.localpilot.methods` in the `initialize` result.
 */
export const ACP_EXT = {
  sessionList: '_localpilot/session/list',
  sessionRename: '_localpilot/session/rename',
  sessionDelete: '_localpilot/session/delete',
  /** What Apply on a chat code block does to a file (the VS Code chat's planCodeApply): create, replace, merge, partial or same. */
  codePlan: '_localpilot/code/plan',
} as const;

/** Pure: `/name rest` → its parts (the name may hold `:` and `-`, as custom commands and MCP prompts do). */
export function parseSlash(text: string): { name: string; arg: string } | undefined {
  const m = /^\/([\w][\w:.-]*)(?:\s+([\s\S]*))?$/.exec(text.trim());
  return m ? { name: m[1], arg: (m[2] ?? '').trim() } : undefined;
}

/** Pure: the model `/model <arg>` means: exact id, model id or name first, then the first id containing it (as in the REPL). */
export function findModel<T extends { id: string; name: string; modelId?: string }>(models: T[], arg: string): T | undefined {
  return models.find((x) => x.id === arg || x.modelId === arg || x.name === arg) ?? models.find((x) => x.id.includes(arg));
}

/** What the server needs from the CLI: chats, models and the agent loop. */
export interface AcpHost {
  version: string;
  newSession(cwd: string): Promise<Session>;
  loadSession(id: string, cwd: string): Promise<Session | undefined>;
  models(): Promise<{ id: string; name: string }[]>;
  defaultModel(): string;
  /** Runs one turn; resolves the final answer. Rejects when the run fails before it starts. */
  run(r: AcpRunRequest): Promise<{ text: string; completed: boolean; error?: { message: string; kind?: string } }>;
  /** The CLI's `--yes`: approve without asking the client. */
  autoApprove?(): boolean;
  /** The slash commands the CLI handles for this chat (besides `/mode` and `/model`, which the server serves). */
  commands?(session: Session, cwd: string): Promise<AcpCommand[]>;
  /** Runs `/name arg` for a chat; undefined when the CLI has no such command (the text is then sent as typed). */
  slash?(r: { session: Session; cwd: string; name: string; arg: string; text: string }): Promise<AcpSlashResult | undefined>;
  /** The folder's saved chats, newest first. */
  listSessions?(cwd: string): Promise<AcpSessionInfo[]>;
  renameSession?(id: string, cwd: string, title: string): Promise<boolean>;
  deleteSession?(id: string, cwd: string): Promise<boolean>;
  /** More `_localpilot/…` methods (settings and management, see acpManage.ts), by name. */
  extensions?: Record<string, (params: Json) => Promise<unknown>>;
}

/** The commands the server itself serves in every chat. */
const SERVER_COMMANDS: AcpCommand[] = [
  { name: 'mode', description: 'Switch the mode of this chat', input: { hint: 'agent | ask | plan | debug | multitask | auto | a specialist' } },
  { name: 'model', description: 'Switch the model of this chat', input: { hint: 'model id or name' } },
];

interface Live {
  session: Session;
  cwd: string;
  running?: { stop: () => void; cancelled: boolean };
  /** Kinds the user chose "Always allow" for in this session. */
  always: Set<string>;
  /** Tool calls started and not yet finished, oldest first (approvals belong to the newest). */
  open: string[];
  /** Answer text sent in this prompt so far (the self-healing footer is sent at turn_end when it was not). */
  streamed?: string;
}

type Json = Record<string, unknown>;

/** Pure: the ACP tool kind of a LocalPilot tool. */
export function toolKind(name: string): 'read' | 'edit' | 'delete' | 'move' | 'search' | 'execute' | 'think' | 'fetch' | 'other' {
  if (/^(read_file|read_pdf|list_dir|get_editor_state|gather_context|mcp_read_resource|memory_read|load_skill)$/.test(name)) {
    return 'read';
  }
  if (/^(edit_file|write_file|apply_patch|notebook_edit|create_directory|memory_save)$/.test(name)) {
    return 'edit';
  }
  if (name === 'delete_path') {
    return 'delete';
  }
  if (/^(grep_search|file_search|find_symbol|find_references|repo_graph|analyze_workspace|web_search)$/.test(name)) {
    return 'search';
  }
  if (/^(run_command|git_\w+|pull_request|ci_status|repos|schedule)$/.test(name)) {
    return 'execute';
  }
  if (/^(web_fetch|browser_\w+)$/.test(name)) {
    return 'fetch';
  }
  if (/^(manage_todos|run_subagent|run_parallel_subagents|run_todos_parallel)$/.test(name)) {
    return 'think';
  }
  return 'other';
}

/** Pure: a short title for a tool call. */
export function toolTitle(name: string, args: Json): string {
  const s = (v: unknown, n = 80) => {
    const t = typeof v === 'string' ? v : JSON.stringify(v ?? '');
    return t.length > n ? `${t.slice(0, n - 1)}…` : t;
  };
  switch (name) {
    case 'read_file': return `Read ${s(args.path ?? (Array.isArray(args.files) ? `${args.files.length} files` : ''))}`;
    case 'edit_file': return `Edit ${s(args.path)}`;
    case 'write_file': return `Write ${s(args.path)}`;
    case 'delete_path': return `Delete ${s(args.path)}`;
    case 'list_dir': return `List ${s(args.path || '.')}`;
    case 'grep_search': return `Search "${s(args.query, 60)}"`;
    case 'file_search': return `Find files ${s(args.pattern)}`;
    case 'run_command': return `$ ${s(args.command, 100)}`;
    case 'web_fetch': return `Fetch ${s(args.url)}`;
    case 'web_search': return `Web search "${s(args.query, 60)}"`;
    case 'run_subagent': return `Subagent ${s(args.agent, 30)}: ${s(args.prompt, 60)}`;
    default: return name;
  }
}

/** Pure: the path of a `file://` URI (decoded; `file:///C:/x` is `C:/x` on Windows); other URIs as given. */
export function uriPath(uri: string): string {
  let p = uri.replace(/^file:\/\//, '');
  try {
    p = decodeURIComponent(p);
  } catch {
    /* keep it encoded */
  }
  return /^\/[A-Za-z]:[\\/]/.test(p) ? p.slice(1) : p;
}

/** Pure: the user's prompt from ACP content blocks — text, embedded resources as file blocks, links, images. */
export function promptFromBlocks(blocks: unknown): { text: string; images: string[] } {
  const parts: string[] = [];
  const images: string[] = [];
  for (const b of Array.isArray(blocks) ? (blocks as Json[]) : []) {
    if (!b || typeof b !== 'object') {
      continue;
    }
    if (b.type === 'text' && typeof b.text === 'string') {
      parts.push(b.text);
    } else if (b.type === 'image' && typeof b.data === 'string') {
      images.push(b.data);
    } else if (b.type === 'resource' && b.resource && typeof b.resource === 'object') {
      const r = b.resource as Json;
      const where = uriPath(String(r.uri ?? ''));
      if (typeof r.text === 'string') {
        parts.push(`<file path="${where}">\n${r.text}\n</file>`);
      } else {
        parts.push(`@${where}`);
      }
    } else if (b.type === 'resource_link' && typeof b.uri === 'string') {
      parts.push(`@${uriPath(b.uri)}`);
    }
  }
  return { text: parts.join('\n\n').trim(), images };
}

const toolText = (s: string) => (s.length > 8000 ? `${s.slice(0, 8000)}\n… (${s.length - 8000} more characters)` : s);

/** Pure: tool arguments as `rawInput`, long strings cut (a 5 MB write_file would otherwise be one 5 MB line per update). */
export function rawInput(args: Json, max = 4000): Json {
  const cut = (v: unknown, depth: number): unknown => {
    if (typeof v === 'string') {
      return v.length > max ? `${v.slice(0, max)}… (${v.length - max} more characters)` : v;
    }
    if (depth > 4 || !v || typeof v !== 'object') {
      return depth > 4 && v && typeof v === 'object' ? '…' : v;
    }
    if (Array.isArray(v)) {
      return v.slice(0, 200).map((x) => cut(x, depth + 1));
    }
    return Object.fromEntries(Object.entries(v as Json).map(([k, x]) => [k, cut(x, depth + 1)]));
  };
  return cut(args, 0) as Json;
}

/** Pure: an ACP `cwd` (spec: an absolute path), or a -32602 error message. */
export function checkCwd(cwd: unknown): string | { error: string } {
  if (typeof cwd !== 'string' || !cwd.trim()) {
    return { error: 'cwd is required (an absolute path).' };
  }
  if (!path.isAbsolute(cwd)) {
    return { error: `cwd must be an absolute path, not "${cwd}".` };
  }
  return path.resolve(cwd);
}

/** How long a `fs/read_text_file` may take before the file is read from disk instead (a client that never answers). */
const CLIENT_READ_TIMEOUT_MS = 15_000;

export class AcpServer {
  private readonly sessions = new Map<string, Live>();
  private nextId = 1;
  /** The client asked for chat events (`clientCapabilities._meta.localpilot.events`). */
  private events = false;
  /** Output of running commands, streamed as tool call content. */
  private readonly liveOutput = new LiveOutput();
  /** Requests to the client awaiting an answer, with the session they belong to (session/cancel settles those). */
  private readonly pending = new Map<number, { method: string; sessionId?: string; settle: (r: { result?: unknown; error?: unknown }) => void }>();

  constructor(private readonly host: AcpHost, private readonly write: (line: string) => void) {}

  private send(msg: Json): void {
    this.write(`${JSON.stringify({ jsonrpc: '2.0', ...msg })}\n`);
  }

  private notify(method: string, params: Json): void {
    this.send({ method, params });
  }

  private update(sessionId: string, update: Json): void {
    this.notify('session/update', { sessionId, update });
  }

  /** A request to the client; resolves its result (rejects on a JSON-RPC error, or after `timeoutMs` without an answer). */
  request(method: string, params: Json, timeoutMs?: number): Promise<unknown> {
    const id = this.nextId++;
    return new Promise((resolve, reject) => {
      let timer: ReturnType<typeof setTimeout> | undefined;
      const settle = (r: { result?: unknown; error?: unknown }) => {
        if (timer) {
          clearTimeout(timer);
        }
        this.pending.delete(id);
        if (r.error) {
          const e = (r.error && typeof r.error === 'object' ? r.error : {}) as Json;
          reject(Object.assign(new Error(String(e.message ?? 'error')), typeof e.code === 'number' ? { code: e.code } : {}));
        } else {
          resolve(r.result);
        }
      };
      this.pending.set(id, { method, sessionId: typeof params.sessionId === 'string' ? params.sessionId : undefined, settle });
      if (timeoutMs) {
        timer = setTimeout(() => settle({ error: { message: `${method}: no answer within ${Math.round(timeoutMs / 1000)} s` } }), timeoutMs);
        timer.unref?.();
      }
      this.send({ id, method, params });
    });
  }

  /**
   * Settles the session's requests still waiting on the client (session/cancel): a permission prompt counts as
   * cancelled (refused), anything else fails. A client should answer them itself, but one that never does no longer
   * keeps the prompt from ending.
   */
  private settlePending(sessionId: string): void {
    for (const p of [...this.pending.values()]) {
      if (p.sessionId === sessionId) {
        p.settle(p.method === 'session/request_permission' ? { result: { outcome: { outcome: 'cancelled' } } } : { error: { message: 'cancelled' } });
      }
    }
  }

  /** One line from the client. Requests are answered asynchronously, so a prompt can wait on a permission reply. */
  async handle(line: string): Promise<void> {
    if (!line.trim()) {
      return;
    }
    let parsed: unknown;
    try {
      parsed = JSON.parse(line);
    } catch {
      this.send({ id: null, error: { code: -32700, message: 'Parse error' } });
      return;
    }
    // Valid JSON that is no JSON-RPC message (`null`, `42`, a batch array…) is an invalid request, never a crash.
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
      this.send({ id: null, error: { code: -32600, message: 'Invalid Request' } });
      return;
    }
    const msg = parsed as Json;
    const idOk = msg.id === undefined || msg.id === null || typeof msg.id === 'string' || typeof msg.id === 'number';
    if (msg.method === undefined && msg.id !== undefined) {
      if (typeof msg.id === 'number' || typeof msg.id === 'string') {
        this.pending.get(Number(msg.id))?.settle({ result: msg.result, error: msg.error });
      }
      return;
    }
    const isRequest = msg.id !== undefined && msg.id !== null;
    if (typeof msg.method !== 'string' || !idOk) {
      if (isRequest || !idOk) {
        this.send({ id: idOk ? msg.id : null, error: { code: -32600, message: 'Invalid Request' } });
      }
      return;
    }
    const method = msg.method;
    if (msg.params !== undefined && msg.params !== null && (typeof msg.params !== 'object' || Array.isArray(msg.params))) {
      if (isRequest) {
        this.send({ id: msg.id, error: { code: -32602, message: 'Invalid params: expected an object' } });
      }
      return;
    }
    const params = (msg.params ?? {}) as Json;
    try {
      const result = await this.dispatch(method, params);
      if (isRequest) {
        this.send({ id: msg.id, result: result ?? null });
      }
    } catch (e) {
      const err = (e instanceof Error ? e : new Error(String(e))) as Error & { code?: unknown };
      if (isRequest) {
        this.send({ id: msg.id, error: { code: typeof err.code === 'number' ? err.code : -32603, message: err.message } });
      }
    }
  }

  private fail(code: number, message: string): never {
    throw Object.assign(new Error(message), { code });
  }

  private live(params: Json): Live {
    const s = this.sessions.get(String(params.sessionId ?? ''));
    return s ?? this.fail(-32602, `Unknown session "${String(params.sessionId)}"`);
  }

  private async dispatch(method: string, params: Json): Promise<unknown> {
    switch (method) {
      case 'initialize': {
        const fsCaps = (((params.clientCapabilities ?? {}) as Json).fs ?? {}) as Json;
        this.events = ((((params.clientCapabilities ?? {}) as Json)._meta as Json | undefined)?.localpilot as Json | undefined)?.events === true;
        const read = fsCaps.readTextFile === true;
        const write = fsCaps.writeTextFile === true;
        if (read || write) {
          useClientFiles({ read: read ? (p) => this.readTextFile(p) : undefined, write: write ? (p, c) => this.writeTextFile(p, c) : undefined });
        }
        return {
          protocolVersion: ACP_PROTOCOL_VERSION,
          agentCapabilities: {
            loadSession: true,
            promptCapabilities: { image: true, audio: false, embeddedContext: true },
            mcpCapabilities: { http: false, sse: false },
            // Feature detection for LocalPilot's extension methods and slash commands (ACP `_meta` extensibility).
            _meta: { localpilot: { methods: this.extensionMethods(), slashCommands: true } },
          },
          authMethods: [],
          agentInfo: { name: 'localpilot', title: 'LocalPilot', version: this.host.version },
        };
      }
      case 'authenticate':
        return {};
      case 'session/new': {
        const cwd = this.cwdOf(params);
        const session = await this.host.newSession(cwd);
        this.sessions.set(session.id, { session, cwd, always: new Set(), open: [] });
        // The state first (listing models can take a while): the commands must not arrive before this answer.
        const state = await this.sessionState(session);
        this.advertiseLater(session.id);
        return { sessionId: session.id, ...state };
      }
      case 'session/load': {
        const cwd = this.cwdOf(params);
        const id = String(params.sessionId ?? '');
        const known = this.sessions.get(id);
        // Replacing a running chat's state would drop its run: a second prompt could then run beside it.
        if (known?.running) {
          this.fail(-32000, 'That chat is running a prompt; cancel it first (session/cancel).');
        }
        const session = known?.session ?? (await this.host.loadSession(id, cwd));
        if (!session) {
          this.fail(-32602, `No saved session "${id}" for ${cwd}`);
        }
        if (this.sessions.get(session.id)?.running) {
          this.fail(-32000, 'That chat is running a prompt; cancel it first (session/cancel).');
        }
        this.sessions.set(session.id, { session, cwd, always: new Set(), open: [] });
        this.replay(session);
        const state = await this.sessionState(session);
        this.advertiseLater(session.id);
        return state;
      }
      case 'session/set_mode': {
        const l = this.live(params);
        this.setMode(l, String(params.modeId ?? ''));
        await this.configChanged(l);
        return {};
      }
      case 'session/set_model':
        this.live(params).session.model = String(params.modelId ?? '');
        return {};
      case 'session/set_config_option': {
        const l = this.live(params);
        const id = String(params.configId ?? '');
        if (id === 'mode') {
          this.setMode(l, String(params.value ?? ''));
        } else if (id === 'model') {
          l.session.model = String(params.value ?? '');
        } else {
          this.fail(-32602, `Unknown config option "${id}"`);
        }
        return { configOptions: (await this.sessionState(l.session)).configOptions };
      }
      case 'session/prompt':
        return this.prompt(this.live(params), params.prompt);
      case ACP_EXT.codePlan:
        return planCodeApply(typeof params.current === 'string' ? params.current : undefined, String(params.code ?? ''));
      case ACP_EXT.sessionList: {
        const cwd = this.optCwd(params);
        return { sessions: (await this.host.listSessions?.(cwd)) ?? this.fail(-32601, `Method not found: ${method}`) };
      }
      case ACP_EXT.sessionRename: {
        const id = String(params.sessionId ?? '');
        const title = String(params.title ?? '').trim();
        if (!title) {
          this.fail(-32602, 'A title is required.');
        }
        if (!this.host.renameSession) {
          this.fail(-32601, `Method not found: ${method}`);
        }
        if (!(await this.host.renameSession(id, this.optCwd(params), title))) {
          this.fail(-32602, `No saved session "${id}"`);
        }
        const live = this.sessions.get(id);
        if (live) {
          live.session.title = title.slice(0, 120);
        }
        return {};
      }
      case ACP_EXT.sessionDelete: {
        const id = String(params.sessionId ?? '');
        if (!this.host.deleteSession) {
          this.fail(-32601, `Method not found: ${method}`);
        }
        if (this.sessions.get(id)?.running) {
          this.fail(-32000, 'That chat is running a prompt; cancel it first (session/cancel).');
        }
        if (!(await this.host.deleteSession(id, this.optCwd(params)))) {
          this.fail(-32602, `No saved session "${id}"`);
        }
        this.sessions.delete(id);
        return {};
      }
      case 'session/cancel': {
        const sid = String(params.sessionId ?? '');
        const l = this.sessions.get(sid);
        if (l?.running) {
          l.running.cancelled = true;
          l.running.stop();
        }
        this.settlePending(sid);
        return undefined;
      }
    }
    const exts = this.host.extensions;
    const ext = method.startsWith('_') && exts && Object.prototype.hasOwnProperty.call(exts, method) ? exts[method] : undefined;
    if (typeof ext === 'function') {
      return ext(params);
    }
    return this.fail(-32601, `Method not found: ${method}`);
  }

  /** A session's `cwd`: an absolute path (ACP requires one; a relative one would resolve against the agent's own folder). */
  private cwdOf(params: Json): string {
    const cwd = checkCwd(params.cwd);
    return typeof cwd === 'string' ? cwd : this.fail(-32602, cwd.error);
  }

  /** The `cwd` of LocalPilot's own session methods: optional (the agent's folder), absolute when given. */
  private optCwd(params: Json): string {
    return params.cwd === undefined || params.cwd === null ? process.cwd() : this.cwdOf(params);
  }

  /** The extension methods this host can serve (advertised in `initialize`). */
  private extensionMethods(): string[] {
    return [
      ACP_EXT.codePlan,
      ...(this.host.listSessions ? [ACP_EXT.sessionList] : []),
      ...(this.host.renameSession ? [ACP_EXT.sessionRename] : []),
      ...(this.host.deleteSession ? [ACP_EXT.sessionDelete] : []),
      ...Object.keys(this.host.extensions ?? {}).filter((m) => m.startsWith('_')),
    ];
  }

  /** The chat's slash commands: the server's own, then the CLI's (built-ins, skills, custom commands, MCP prompts). */
  async availableCommands(l: Live): Promise<AcpCommand[]> {
    const more = (await this.host.commands?.(l.session, l.cwd).catch(() => [] as AcpCommand[])) ?? [];
    const seen = new Set<string>();
    return [...SERVER_COMMANDS, ...more].filter((c) => !seen.has(c.name) && !!seen.add(c.name));
  }

  /**
   * `available_commands_update` for a chat, sent once its `session/new` or `session/load` answer is out (a client
   * learns the session id from that answer, so an earlier notification could be dropped).
   */
  private advertiseLater(sessionId: string): void {
    setTimeout(() => {
      const l = this.sessions.get(sessionId);
      if (l) {
        void this.availableCommands(l).then((cmds) => this.update(sessionId, { sessionUpdate: 'available_commands_update', availableCommands: cmds }));
      }
    }, 0);
  }

  /** The config options after `/mode` or `/model` changed one, so pickers follow. */
  private async configChanged(l: Live): Promise<void> {
    this.update(l.session.id, { sessionUpdate: 'config_option_update', configOptions: (await this.sessionState(l.session)).configOptions });
  }

  /**
   * A prompt that is a slash command: `/mode` and `/model` here, the rest by the CLI (what the REPL does for the same
   * line). Undefined when it is no command of this chat, so text such as `/usr/bin/env is missing` is sent as typed.
   */
  private async slash(l: Live, text: string): Promise<AcpSlashResult | undefined> {
    const parsed = parseSlash(text);
    if (!parsed) {
      return undefined;
    }
    const { name, arg } = parsed;
    if (name === 'mode') {
      if (!arg) {
        return { reply: `Mode: **${modeIdOf(l.session)}**. Use \`/mode ${ACP_MODE_IDS.join('|')}\`.` };
      }
      if (!ACP_MODE_IDS.includes(arg)) {
        return { reply: `Unknown mode "${arg}". Modes: ${ACP_MODE_IDS.join(', ')}.` };
      }
      this.setMode(l, arg);
      await this.configChanged(l);
      return { reply: `Mode → **${arg}**` };
    }
    if (name === 'model') {
      if (!arg) {
        return { reply: `Model: **${l.session.model || this.host.defaultModel()}**. Use \`/model <id or name>\`.` };
      }
      const m = findModel(await this.host.models().catch(() => []), arg);
      if (!m) {
        return { reply: `No model matches "${arg}".` };
      }
      l.session.model = m.id;
      await this.configChanged(l);
      return { reply: `Model → **${m.id}**` };
    }
    if (!(await this.availableCommands(l)).some((c) => c.name === name) && !/^(skill|agent)$/.test(name)) {
      return undefined;
    }
    return this.host.slash?.({ session: l.session, cwd: l.cwd, name, arg, text: text.trim() });
  }

  private setMode(l: Live, mode: string): void {
    // Auto and the specialists (Review, Test…) as well as the core modes: a specialist runs in its base mode.
    if (!applyModeId(l.session, mode)) {
      this.fail(-32602, `Unknown mode "${mode}" (${ACP_MODE_IDS.join(', ')})`);
    }
    this.update(l.session.id, { sessionUpdate: 'current_mode_update', currentModeId: modeIdOf(l.session) });
  }

  /** A chat event for clients that asked for them (context meter, usage, workers…; see acpChatExtra.ts). */
  private chatEventOut(sessionId: string, event: Json): void {
    if (this.events) {
      this.notify(ACP_EVENT_METHOD, { sessionId, event });
    }
  }

  private async sessionState(s: Session): Promise<Json> {
    const models = await this.host.models().catch(() => []);
    const current = s.model || this.host.defaultModel();
    const modes = acpModes();
    const currentMode = modeIdOf(s);
    return {
      modes: { currentModeId: currentMode, availableModes: modes },
      models: { currentModelId: current, availableModels: models.map((m) => ({ modelId: m.id, name: m.name })) },
      configOptions: [
        { id: 'mode', name: 'Mode', type: 'select', currentValue: currentMode, options: modes.map((m) => ({ value: m.id, name: m.name, description: m.description })) },
        { id: 'model', name: 'Model', type: 'select', currentValue: current, options: models.map((m) => ({ value: m.id, name: m.name })) },
      ],
    };
  }

  /** `session/load`: the saved conversation as updates, so the client shows it before the next prompt. */
  private replay(s: Session): void {
    for (const m of s.messages) {
      if (m.meta?.hidden || m.meta?.summary || m.meta?.toolImages || m.meta?.toolResults) {
        continue;
      }
      if (m.role === 'user' && (m.meta?.display ?? m.content).trim()) {
        this.update(s.id, { sessionUpdate: 'user_message_chunk', content: { type: 'text', text: m.meta?.display ?? m.content } });
      } else if (m.role === 'assistant') {
        if (m.content.trim()) {
          this.update(s.id, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: m.content } });
        }
        for (const c of m.toolCalls ?? []) {
          let args: Json = {};
          try {
            args = JSON.parse(c.arguments) as Json;
          } catch {
            /* keep empty */
          }
          this.update(s.id, { sessionUpdate: 'tool_call', toolCallId: c.id, title: toolTitle(c.name, args), kind: toolKind(c.name), status: 'completed', rawInput: rawInput(args) });
        }
      } else if (m.role === 'tool' && m.toolCallId) {
        this.update(s.id, { sessionUpdate: 'tool_call_update', toolCallId: m.toolCallId, status: m.meta?.failed ? 'failed' : 'completed', content: [{ type: 'content', content: { type: 'text', text: toolText(m.content) } }] });
      }
    }
  }

  /** `fs/read_text_file` for the running session: the editor's text (its unsaved buffer included), undefined on failure. */
  async readTextFile(path: string): Promise<string | undefined> {
    const sessionId = this.activeSessionId();
    if (!sessionId) {
      return undefined;
    }
    const r = (await this.request('fs/read_text_file', { sessionId, path }, CLIENT_READ_TIMEOUT_MS).catch(() => undefined)) as Json | undefined;
    return typeof r?.content === 'string' ? r.content : undefined;
  }

  /** `fs/write_text_file` for the running session; false when no session runs. Rejects when the editor refuses. */
  async writeTextFile(path: string, content: string): Promise<boolean> {
    const sessionId = this.activeSessionId();
    if (!sessionId) {
      return false;
    }
    await this.request('fs/write_text_file', { sessionId, path, content });
    return true;
  }

  /** The client went away: pending permission requests are refused and running prompts stopped. */
  close(): void {
    useClientFiles(undefined);
    for (const p of [...this.pending.values()]) {
      p.settle(p.method === 'session/request_permission' ? { result: { outcome: { outcome: 'cancelled' } } } : { error: { message: 'client disconnected' } });
    }
    for (const l of this.sessions.values()) {
      if (l.running) {
        l.running.cancelled = true;
        l.running.stop();
      }
    }
  }

  /** Whether a chat is running a prompt (or a slash command). */
  isRunning(sessionId: string): boolean {
    return !!this.sessions.get(sessionId)?.running;
  }

  /** The newest running session: subagents' approvals (asked outside a run's own callback) go to its client. */
  activeSessionId(): string | undefined {
    return [...this.sessions.values()].reverse().find((l) => l.running)?.session.id;
  }

  /** Asks the client to allow an action; "always" is remembered for the session (never for deletes). */
  async approve(sessionId: string, title: string, detail: string, kind: ApprovalKind, opts?: ApprovalOptions): Promise<boolean | ApprovalDecision> {
    const l = this.sessions.get(sessionId);
    if (!l) {
      return false;
    }
    // A cancelled prompt asks nothing more: its remaining tool calls are refused.
    if (l.running?.cancelled) {
      return false;
    }
    const mandatory = !!opts?.mandatory;
    if (!mandatory && (l.always.has(kind) || this.host.autoApprove?.())) {
      return true;
    }
    const rememberable = !mandatory && kind !== 'delete' && !/destructive/i.test(title);
    const toolCallId = l.open[l.open.length - 1] ?? `approval-${this.nextId}`;
    let res: Json;
    try {
      res = (await this.request('session/request_permission', {
        sessionId,
        toolCall: { toolCallId, title, kind: kind === 'terminal' ? 'execute' : kind === 'write' ? 'edit' : kind === 'delete' ? 'delete' : kind === 'network' ? 'fetch' : 'other', status: 'pending', content: detail ? [{ type: 'content', content: { type: 'text', text: toolText(detail) } }] : [] },
        options: [
          { optionId: 'allow_once', name: 'Allow', kind: 'allow_once' },
          ...(rememberable ? [{ optionId: 'allow_always', name: `Always allow ${kind === 'terminal' ? 'commands' : kind === 'write' ? 'edits' : kind} in this session`, kind: 'allow_always' }] : []),
          { optionId: 'reject_once', name: 'Reject', kind: 'reject_once' },
        ],
      })) as Json;
    } catch {
      return false;
    }
    const outcome = (res?.outcome ?? {}) as Json;
    if (outcome.outcome !== 'selected') {
      return false;
    }
    if (outcome.optionId === 'allow_always' && rememberable) {
      l.always.add(kind);
      return true;
    }
    return outcome.optionId === 'allow_once' || outcome.optionId === 'allow_always' ? true : { ok: false };
  }

  private async prompt(l: Live, blocks: unknown): Promise<Json> {
    if (l.running) {
      this.fail(-32000, 'A prompt is already running in this session; cancel it first (session/cancel).');
    }
    const { text: typed, images } = promptFromBlocks(blocks);
    if (!typed && !images.length) {
      this.fail(-32602, 'The prompt is empty.');
    }
    let text = typed;
    let opts: { modelRef?: string; permissionAllow?: string[] } = {};
    if (typed.startsWith('/')) {
      let hit: AcpSlashResult | undefined;
      // The chat is busy while a command runs (`/compact` rewrites its history): a second prompt waits its turn.
      const busy = { stop: () => undefined, cancelled: false };
      l.running = busy;
      try {
        hit = await this.slash(l, typed);
      } catch (e) {
        hit = { reply: `**Error:** ${e instanceof Error ? e.message : String(e)}` };
      } finally {
        l.running = undefined;
      }
      // Cancelled while the command ran (or waited on a permission prompt): no turn follows.
      if (busy.cancelled) {
        return { stopReason: 'cancelled' };
      }
      if (hit && 'reply' in hit) {
        this.update(l.session.id, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: hit.reply } });
        return { stopReason: 'end_turn' };
      }
      if (hit) {
        text = hit.prompt;
        opts = { modelRef: hit.modelRef, permissionAllow: hit.permissionAllow };
      }
    }
    const ctl = new AbortController();
    const running = { stop: () => ctl.abort(), cancelled: false };
    l.running = running;
    l.open = [];
    l.streamed = '';
    const sid = l.session.id;
    let failed: { message: string; kind?: string } | undefined;
    try {
      const request: AcpRunRequest = {
        session: l.session,
        text,
        images,
        cwd: l.cwd,
        ...opts,
        signal: ctl.signal,
        stop: running.stop,
        requestApproval: (title, detail, kind, o) => this.approve(sid, title, detail, kind, o),
        emit: (e) => this.onEvent(l, e),
        notify: (event) => this.chatEventOut(sid, event),
      };
      let r: Awaited<ReturnType<AcpHost['run']>>;
      try {
        r = await this.host.run(request);
      } catch (e) {
        // ACP: after session/cancel the prompt answers `cancelled`, even when stopping made the run throw.
        if (running.cancelled || ctl.signal.aborted) {
          return { stopReason: 'cancelled' };
        }
        throw e;
      }
      failed = r.error;
      if (running.cancelled || ctl.signal.aborted) {
        return { stopReason: 'cancelled' };
      }
      if (failed) {
        this.update(sid, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: `\n\n**Error:** ${failed.message}` } });
        return { stopReason: failed.kind === 'mistake_limit' ? 'max_turn_requests' : 'end_turn' };
      }
      return { stopReason: r.completed ? 'end_turn' : 'max_turn_requests' };
    } finally {
      l.running = undefined;
      for (const id of l.open) {
        this.update(sid, { sessionUpdate: 'tool_call_update', toolCallId: id, status: 'failed' });
      }
      l.open = [];
    }
  }

  private onEvent(l: Live, e: AgentEvent): void {
    const sid = l.session.id;
    const p = (e.payload && typeof e.payload === 'object' ? e.payload : {}) as Json;
    const event = chatEvent(e);
    if (event) {
      this.chatEventOut(sid, event);
    }
    if (p.childId) {
      return;
    }
    switch (e.type) {
      case 'assistant_delta':
        l.streamed = (l.streamed ?? '') + String(e.payload ?? '');
        this.update(sid, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: String(e.payload ?? '') } });
        return;
      case 'healing_answer': {
        // After a self-healing fix the task's answer is the turn's last message again; the footer follows at turn_end.
        const text = typeof p.text === 'string' ? p.text.trimEnd() : '';
        if (text) {
          l.streamed = `${l.streamed ?? ''}\n\n${text}`;
          this.update(sid, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: `\n\n${text}` } });
        }
        return;
      }
      case 'turn_end': {
        // The self-healing footer (Verified / Not verified / Incomplete) is appended to the answer, not streamed.
        const report = (p.recovery as { report?: unknown } | undefined)?.report;
        if (typeof report === 'string' && report && !(l.streamed ?? '').includes(report)) {
          this.update(sid, { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: `\n\n${report}` } });
        }
        return;
      }
      case 'thinking_delta':
        this.update(sid, { sessionUpdate: 'agent_thought_chunk', content: { type: 'text', text: String(e.payload ?? '') } });
        return;
      case 'tool_start': {
        const id = String(p.id);
        const args = (p.args ?? {}) as Json;
        l.open.push(id);
        // ACP locations are absolute paths; tools take them relative to the session's folder.
        this.update(sid, { sessionUpdate: 'tool_call', toolCallId: id, title: toolTitle(String(p.name), args), kind: toolKind(String(p.name)), status: 'pending', rawInput: rawInput(args), ...(typeof args.path === 'string' && args.path ? { locations: [{ path: path.resolve(l.cwd, args.path) }] } : {}) });
        return;
      }
      case 'tool_progress':
        if (l.open.includes(String(p.id))) {
          // A running command's output so far (throttled), so the client shows it live.
          const out = typeof p.chunk === 'string' ? this.liveOutput.push(String(p.id), p.chunk) : undefined;
          this.update(sid, { sessionUpdate: 'tool_call_update', toolCallId: String(p.id), status: 'in_progress', ...(out !== undefined ? { content: [{ type: 'content', content: { type: 'text', text: out } }] } : {}) });
        }
        return;
      case 'tool_end': {
        const id = String(p.id);
        l.open = l.open.filter((x) => x !== id);
        this.liveOutput.done(id);
        // Exit code, duration and a test run's counts ride in `_meta` (ACP's extension point on every type).
        const meta = toolMeta(p);
        this.update(sid, { sessionUpdate: 'tool_call_update', toolCallId: id, status: p.isError ? 'failed' : 'completed', content: [{ type: 'content', content: { type: 'text', text: toolText(String(p.content ?? '')) } }], ...(meta ? { _meta: { localpilot: meta } } : {}) });
        return;
      }
      case 'todos': {
        const todos = Array.isArray(e.payload) ? (e.payload as TodoItem[]) : [];
        this.update(sid, { sessionUpdate: 'plan', entries: todos.map((t) => ({ content: t.title, priority: 'medium', status: t.status === 'done' || t.status === 'skipped' ? 'completed' : t.status === 'in_progress' ? 'in_progress' : 'pending' })) });
        return;
      }
    }
  }
}

/** How long, after the client went away, prompts still running get to wind down before the server stops waiting. */
const SHUTDOWN_GRACE_MS = 5_000;

/** Serves ACP on `input`/`output` until the input ends (or `close()`, e.g. on SIGTERM). */
export function serveAcp(host: AcpHost, input: NodeJS.ReadableStream = process.stdin, output: { write(chunk: string): unknown } = process.stdout, graceMs = SHUTDOWN_GRACE_MS): { server: AcpServer; done: Promise<void>; close: () => void } {
  const server = new AcpServer(host, (line) => output.write(line));
  const rl = readline.createInterface({ input, terminal: false, crlfDelay: Infinity });
  const inflight = new Set<Promise<void>>();
  rl.on('line', (line) => {
    // handle() answers every request itself; this only keeps a bug there from becoming an unhandled rejection.
    const p: Promise<void> = server.handle(line).catch((e) => {
      process.stderr.write(`acp: ${e instanceof Error ? e.message : String(e)}\n`);
    }).finally(() => inflight.delete(p));
    inflight.add(p);
  });
  const done = new Promise<void>((resolve) => rl.on('close', () => {
    server.close();
    const grace = new Promise<void>((r) => setTimeout(r, graceMs).unref());
    void Promise.race([Promise.allSettled([...inflight]), grace]).then(() => resolve());
  }));
  return { server, done, close: () => rl.close() };
}

/**
 * Takes stdout for the JSON-RPC stream: anything else that writes to it afterwards (a `console.log`, a library, the
 * CLI's own notices) goes to stderr instead, where it cannot corrupt the protocol. Returns the protocol's writer and
 * a function that puts stdout back.
 */
export function claimStdout(stdout: NodeJS.WriteStream | NodeJS.WritableStream = process.stdout, stderr: NodeJS.WritableStream = process.stderr): { write(chunk: string): boolean; restore(): void } {
  const out = stdout as { write: (...a: unknown[]) => boolean };
  const own = Object.prototype.hasOwnProperty.call(out, 'write');
  const original = out.write;
  const write = original.bind(stdout);
  out.write = (...a: unknown[]) => (stderr.write as (...x: unknown[]) => boolean).apply(stderr, a);
  return {
    write: (chunk) => write(chunk),
    restore: () => {
      if (own) {
        out.write = original;
      } else {
        delete (out as { write?: unknown }).write;
      }
    },
  };
}
