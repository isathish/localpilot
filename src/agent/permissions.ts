import * as os from 'os';
import * as path from 'path';
import { legacyMcpToolName, mcpToolName, splitMcpToolName } from '../mcp/toolNames';
import { normalizeReadArgs } from '../tools/readArgs';
import { patchArg, patchPaths } from '../tools/applyPatch';
import { PermissionSettings } from './settings';

/**
 * Claude Code permission rules: `Tool` or `Tool(specifier)` strings in the `allow` / `deny` / `ask` lists.
 *
 *   Bash(npm run build)        exact command          Bash(npm run test:*)   command prefix
 *   Edit(src/**)               path glob (also Write) Read(~/.zshrc)         ~ = home, // = absolute, / = project root
 *   WebFetch(domain:foo.com)   host (+ subdomains)    mcp__server__tool      MCP tool, mcp__server = every tool of it
 *   Task(agent-name)           subagent               Skill(name)            skill
 *
 * Rules name Claude Code's tools; LocalPilot's tools are matched through the alias table below, and a rule may also
 * use a LocalPilot tool name directly (`run_command(git *)`). `deny` wins over `ask`, which wins over `allow`.
 */

export type Decision = 'allow' | 'deny' | 'ask';

export interface PermissionResult {
  decision: Decision | 'none';
  /** The rule that decided. */
  rule?: string;
}

export interface PermissionRule {
  raw: string;
  tool: string;
  specifier?: string;
}

/** Claude Code tool name(s) each LocalPilot tool answers to. The first is the canonical one shown to hooks. */
export const TOOL_ALIASES: Record<string, string[]> = {
  run_command: ['Bash'],
  command_output: ['BashOutput'],
  kill_command: ['KillShell', 'KillBash'],
  tool_search: ['ToolSearch'],
  edit_file: ['Edit', 'MultiEdit'],
  apply_patch: ['Edit', 'Write'],
  write_file: ['Write', 'Edit'],
  create_directory: ['Write', 'Edit'],
  delete_path: ['Delete', 'Edit'],
  notebook_edit: ['NotebookEdit', 'Edit'],
  read_file: ['Read'],
  open_file: ['Read'],
  list_dir: ['LS', 'Read'],
  file_search: ['Glob', 'Read'],
  grep_search: ['Grep', 'Read'],
  find_symbol: ['Grep', 'Read'],
  find_references: ['Grep', 'Read'],
  get_diagnostics: ['Read'],
  web_fetch: ['WebFetch'],
  web_search: ['WebSearch'],
  run_subagent: ['Task'],
  run_parallel_subagents: ['Task'],
  run_todos_parallel: ['Task'],
  load_skill: ['Skill'],
  ask_user: ['AskUserQuestion'],
  manage_todos: ['TodoWrite'],
  show_markdown: ['Read'],
  read_pdf: ['Read'],
  open_browser: ['WebFetch'],
  browser_inspect: ['WebFetch'],
  browser_screenshot: ['WebFetch'],
  mcp_read_resource: ['ReadMcpResourceTool'],
};

/** Tools whose specifier is a file path pattern. */
const PATH_TOOLS = new Set(['Edit', 'MultiEdit', 'Write', 'Delete', 'Read', 'LS', 'Glob', 'Grep', 'NotebookEdit', 'NotebookRead']);
/** Tools that change files: `acceptEdits` mode auto-approves these. */
export const EDIT_FAMILY = new Set(['Edit', 'MultiEdit', 'Write', 'Delete', 'NotebookEdit']);

/** Registered MCP tool name → the configured server key and the server's own tool name (names may contain '_'). */
const mcpOrigins = new Map<string, { server: string; tool: string }>();

export function registerMcpToolOrigin(name: string, server: string, tool: string): void {
  mcpOrigins.set(name, { server, tool });
}

export function forgetMcpToolOrigin(name: string): void {
  mcpOrigins.delete(name);
}

export function mcpToolOrigin(name: string): { server: string; tool: string } | undefined {
  return mcpOrigins.get(name);
}

/** Claude Code's canonical name for one of our tools (`run_command` → `Bash`); MCP tools map to `mcp__server__tool`. */
export function canonicalToolName(name: string): string {
  const alias = TOOL_ALIASES[name]?.[0];
  if (alias) {
    return alias;
  }
  const origin = mcpOrigins.get(name);
  if (origin) {
    return `mcp__${origin.server}__${origin.tool}`;
  }
  const split = splitMcpToolName(name);
  if (split) {
    return `mcp__${split.server}__${split.tool}`;
  }
  const mcp = /^mcp_(.+)$/.exec(name);
  if (mcp) {
    return `mcp__${mcp[1].replace(/_/, '__')}`;
  }
  return name;
}

/**
 * A Claude Code agent's `tools:` list in our tool names: `Read` → read_file, open_file, …; `Bash(git:*)` → run_command;
 * `mcp__server__tool` → `mcp_server__tool`. Our own names and unknown names are kept as written.
 */
export function expandAgentTools(list: string[]): string[] {
  const out = new Set<string>();
  for (const raw of list) {
    const name = raw.trim().replace(/\(.*\)$/s, '').trim();
    if (!name) {
      continue;
    }
    const mcp = /^mcp__([^_]+(?:_[^_]+)*)__(.+)$/.exec(name);
    if (mcp) {
      out.add(mcpToolName(mcp[1], mcp[2]));
      continue;
    }
    const mapped = TOOL_ALIASES[name] ? [] : Object.keys(TOOL_ALIASES).filter((t) => TOOL_ALIASES[t].includes(name));
    (mapped.length ? mapped : [name]).forEach((t) => out.add(t));
  }
  return [...out];
}

/** The Claude-style names of an MCP server (`mcp__<server>`, and for a plugin's `plugin:server` the sanitised and `mcp__plugin_…` forms). */
export function mcpServerNames(server: string): string[] {
  const names = [`mcp__${server}`];
  const colon = server.indexOf(':');
  if (colon > 0) {
    const safe = (s: string) => s.replace(/[^\w-]/g, '_');
    names.push(`mcp__${safe(server)}`, `mcp__plugin_${safe(server.slice(0, colon))}_${safe(server.slice(colon + 1))}`);
  }
  return names;
}

/** Every name a rule may use for this tool: our own, the Claude aliases, and `mcp__server` / `mcp__server__tool`. */
export function toolNames(name: string): string[] {
  const names = [name, ...(TOOL_ALIASES[name] ?? [])];
  if (TOOL_ALIASES[name]) {
    // Our own tools (mcp_read_resource) are not `mcp_<server>_<tool>` names.
    return names;
  }
  const origin = mcpOrigins.get(name);
  const split = splitMcpToolName(name);
  const mcp = split ? ([name, split.server, split.tool] as const) : /^mcp_([^_]+)_(.+)$/.exec(name);
  if (origin) {
    // Rules written against the names earlier versions registered (`mcp_<server>_<tool>`) keep matching.
    names.push(`mcp__${origin.server}__${origin.tool}`, `mcp__${origin.server}`, legacyMcpToolName(origin.server, origin.tool));
    const colon = origin.server.indexOf(':');
    if (colon > 0) {
      // Plugin servers are keyed `plugin:server`; Claude Code names them `mcp__plugin_<plugin>_<server>`.
      const safe = (s: string) => s.replace(/[^\w-]/g, '_');
      const plugin = `plugin_${safe(origin.server.slice(0, colon))}_${safe(origin.server.slice(colon + 1))}`;
      names.push(`mcp__${safe(origin.server)}__${origin.tool}`, `mcp__${safe(origin.server)}`, `mcp__${plugin}__${origin.tool}`, `mcp__${plugin}`);
    }
  } else if (mcp) {
    names.push(`mcp__${mcp[1]}__${mcp[2]}`, `mcp__${mcp[1]}`);
  } else if (name.startsWith('mcp_')) {
    names.push(`mcp__${name.slice(4).replace(/_/, '__')}`);
  }
  return names;
}

export function parseRule(raw: string): PermissionRule | undefined {
  const s = raw.trim();
  if (!s) {
    return undefined;
  }
  const m = /^([A-Za-z0-9_:-]+)(?:\((.*)\))?$/s.exec(s);
  if (!m) {
    return undefined;
  }
  const spec = m[2]?.trim();
  return { raw: s, tool: m[1], specifier: spec === undefined || spec === '' || spec === '*' ? undefined : spec };
}

/** gitignore / minimatch-style glob → RegExp (`**`, `*`, `?`, `{a,b}`); `*` does not cross `/`. */
export function globToRegExp(glob: string, opts: { prefix?: boolean } = {}): RegExp {
  let re = '';
  for (let i = 0; i < glob.length; i++) {
    const c = glob[i];
    if (c === '*') {
      if (glob[i + 1] === '*') {
        i++;
        if (glob[i + 1] === '/') {
          i++;
          re += '(?:.*/)?';
        } else {
          re += '.*';
        }
      } else {
        re += '[^/]*';
      }
    } else if (c === '?') {
      re += '[^/]';
    } else if (c === '{') {
      const end = glob.indexOf('}', i);
      if (end > i) {
        re += `(?:${glob
          .slice(i + 1, end)
          .split(',')
          .map((p) => globToRegExp(p).source.replace(/^\^|\$$/g, ''))
          .join('|')})`;
        i = end;
      } else {
        re += '\\{';
      }
    } else {
      re += c.replace(/[.+^$()|[\]\\]/g, '\\$&');
    }
  }
  return new RegExp(`^${re}${opts.prefix ? '(?:/.*)?' : ''}$`);
}

const norm = (p: string) => p.replace(/\\/g, '/').replace(/\/+$/, '');

/** Does a path rule match this file? `//` absolute, `~/` home, `/x` and `x` relative to the project root. */
export function matchPathRule(spec: string, target: string, root: string | undefined, home = os.homedir()): boolean {
  let pattern = spec.trim().replace(/\\/g, '/');
  let candidates: string[];
  const abs = norm(path.isAbsolute(target) ? target : path.resolve(root ?? process.cwd(), target));
  if (pattern.startsWith('//')) {
    // `//etc/**` is absolute; on Windows `//C:/...` names a drive and must not keep a leading slash.
    pattern = pattern.slice(2);
    pattern = /^[a-zA-Z]:/.test(pattern) ? pattern : `/${pattern}`;
    candidates = [abs];
  } else if (pattern.startsWith('~/')) {
    pattern = norm(home) + pattern.slice(1);
    candidates = [abs];
  } else {
    pattern = pattern.replace(/^\.?\//, '');
    const rel = root ? norm(path.relative(root, abs)) : norm(target);
    candidates = rel.startsWith('..') ? [abs] : [rel, abs];
  }
  const hasMagic = /[*?{]/.test(pattern);
  // gitignore semantics: a plain directory name covers everything underneath it, and a pattern without `/`
  // (`*.env`, `secrets.json`) matches at any depth.
  const res = [globToRegExp(pattern, { prefix: !hasMagic })];
  if (!pattern.includes('/')) {
    res.push(globToRegExp(`**/${pattern}`, { prefix: !hasMagic }));
  }
  return candidates.some((c) => res.some((re) => re.test(c)));
}

/** Split a shell line into the simple commands it chains (`a && b | c`, `a & b`), outside quotes. */
export function splitCommandChain(command: string): string[] {
  const parts: string[] = [];
  let cur = '';
  let quote: string | undefined;
  const split = () => {
    parts.push(cur);
    cur = '';
  };
  for (let i = 0; i < command.length; i++) {
    const c = command[i];
    if (quote === "'") {
      // No escapes inside single quotes.
      cur += c;
      quote = c === "'" ? undefined : quote;
      continue;
    }
    if (c === '\\' && i + 1 < command.length) {
      cur += c + command[++i];
      continue;
    }
    if (quote) {
      cur += c;
      quote = c === quote ? undefined : quote;
      continue;
    }
    const prev = command[i - 1];
    const next = command[i + 1];
    if (c === '"' || c === "'") {
      quote = c;
      cur += c;
    } else if ((c === '&' && next === '&') || (c === '|' && (next === '|' || next === '&'))) {
      split();
      i++;
    } else if (c === ';' || c === '|' || c === '\n') {
      split();
    } else if (c === '&' && prev !== '>' && prev !== '<' && next !== '>') {
      // A lone `&` backgrounds and runs what follows; `2>&1`, `&>` and `<&` are redirects.
      split();
    } else {
      cur += c;
    }
  }
  split();
  return parts.map((p) => p.trim()).filter(Boolean);
}

/** Index of the `)` closing a group whose body starts at `from` (the end of the text when it is unbalanced). */
function closingParen(s: string, from: number): number {
  let depth = 1;
  let quote: string | undefined;
  for (let i = from; i < s.length; i++) {
    const c = s[i];
    if (quote === "'") {
      quote = c === "'" ? undefined : quote;
    } else if (c === '\\') {
      i++;
    } else if (quote) {
      quote = c === quote ? undefined : quote;
    } else if (c === '"' || c === "'") {
      quote = c;
    } else if (c === '(') {
      depth++;
    } else if (c === ')' && --depth === 0) {
      return i;
    }
  }
  return s.length;
}

/** The commands a shell line runs inside `$(...)`, backticks, `<(...)` and `>(...)` (outermost only). */
export function commandSubstitutions(command: string): string[] {
  const subs: string[] = [];
  let quote: string | undefined;
  for (let i = 0; i < command.length; i++) {
    const c = command[i];
    if (quote === "'") {
      quote = c === "'" ? undefined : quote;
      continue;
    }
    if (c === '\\') {
      i++;
      continue;
    }
    const next = command[i + 1];
    if ((c === '$' && next === '(') || (!quote && (c === '<' || c === '>') && next === '(')) {
      const end = closingParen(command, i + 2);
      subs.push(command.slice(i + 2, end));
      i = end;
    } else if (c === '`') {
      let end = i + 1;
      while (end < command.length && command[end] !== '`') {
        end += command[end] === '\\' ? 2 : 1;
      }
      subs.push(command.slice(i + 1, end));
      i = end;
    } else if (quote) {
      quote = c === quote ? undefined : quote;
    } else if (c === '"' || c === "'") {
      quote = c;
    }
  }
  return subs.filter((x) => x.trim());
}

/** True when the line runs or expands something a rule cannot see: `$(…)`, backticks, `<(…)`/`>(…)`, cmd `%VAR%`/`!VAR!`, PowerShell `@(…)`. */
export function hasSubstitution(command: string): boolean {
  return commandSubstitutions(command).length > 0 || /%[A-Za-z_]\w*%|![A-Za-z_]\w*!|@\(/.test(command);
}

/** `Bash(npm run test:*)` is a prefix; `Bash(git status)` exact; `*` wildcards anywhere. */
export function matchCommandRule(spec: string, command: string): boolean {
  const cmd = command.trim().replace(/\s+/g, ' ');
  const s = spec.trim().replace(/\s+/g, ' ');
  if (s.endsWith(':*')) {
    const prefix = s.slice(0, -2);
    // A word boundary: `git status:*` is not `git statusfoo` (`test:*` still covers `test:unit` scripts).
    return cmd === prefix || cmd.startsWith(prefix + ' ') || cmd.startsWith(prefix + ':');
  }
  if (s.includes('*')) {
    const re = new RegExp(`^${s.split('*').map((x) => x.replace(/[.+?^${}()|[\]\\]/g, '\\$&')).join('.*')}$`);
    return re.test(cmd);
  }
  return cmd === s;
}

export function matchDomainRule(spec: string, url: string): boolean {
  const m = /^domain:(.+)$/i.exec(spec.trim());
  let host: string;
  try {
    host = new URL(url).hostname.toLowerCase();
  } catch {
    host = url.toLowerCase();
  }
  if (m) {
    const d = m[1].trim().toLowerCase().replace(/^\*\./, '');
    return host === d || host.endsWith(`.${d}`);
  }
  return matchCommandRule(spec, url);
}

/** The argument a tool's specifier is compared against. */
export function specifierTarget(toolName: string, args: Record<string, unknown>): { kind: 'command' | 'path' | 'url' | 'text'; value: string } | undefined {
  const str = (k: string) => (typeof args[k] === 'string' ? (args[k] as string) : undefined);
  switch (toolName) {
    case 'run_command':
      return str('command') ? { kind: 'command', value: str('command')! } : undefined;
    case 'web_fetch':
    case 'open_browser':
    case 'browser_inspect':
    case 'browser_screenshot':
      return str('url') ? { kind: 'url', value: str('url')! } : undefined;
    case 'web_search':
      return str('query') ? { kind: 'text', value: str('query')! } : undefined;
    case 'file_search':
      return str('pattern') ? { kind: 'path', value: str('pattern')! } : undefined;
    case 'grep_search':
      return { kind: 'path', value: str('include_pattern') ?? str('path') ?? '.' };
    case 'run_subagent':
      return str('agent') ? { kind: 'text', value: str('agent')! } : undefined;
    case 'load_skill':
      return str('name') ? { kind: 'text', value: str('name')! } : undefined;
    default: {
      const p = str('path') ?? str('file_path') ?? str('file');
      if (p !== undefined) {
        return { kind: 'path', value: p };
      }
      const first = Object.values(args).find((v): v is string => typeof v === 'string');
      return first !== undefined ? { kind: 'text', value: first } : undefined;
    }
  }
}

export interface MatchContext {
  root?: string;
  home?: string;
}

/** Every path a read_file call will read; undefined when the arguments name none. */
function readPaths(args: Record<string, unknown>): string[] | undefined {
  const reqs = normalizeReadArgs(args);
  return typeof reqs === 'string' ? undefined : reqs.map((r) => r.path);
}

/** Does one rule apply to this call? `mode` decides how a chained command is judged (every part for allow, any for deny/ask). */
export function ruleMatches(rule: PermissionRule, toolName: string, args: Record<string, unknown>, ctx: MatchContext, mode: Decision): boolean {
  const names = toolNames(toolName);
  if (toolName === 'mcp_read_resource' && typeof args.server === 'string' && args.server.trim()) {
    // Reading a server's resources answers to that server's rules (`mcp__secrets` denies both).
    names.push(...mcpServerNames(args.server.trim()));
  }
  const ruleTool = rule.tool;
  const nameMatches = names.includes(ruleTool) || (ruleTool.startsWith('mcp__') && names.some((n) => n === ruleTool || n.startsWith(`${ruleTool}__`)));
  if (!nameMatches) {
    return false;
  }
  if (!rule.specifier) {
    return true;
  }
  if ((toolName === 'run_parallel_subagents' || toolName === 'run_todos_parallel') && Array.isArray(args.tasks)) {
    const agents = (args.tasks as unknown[]).map((t) => (t && typeof t === 'object' && typeof (t as { agent?: unknown }).agent === 'string' ? (t as { agent: string }).agent : ''));
    const one = (a: string) => matchCommandRule(rule.specifier!, a);
    return mode === 'allow' ? agents.length > 0 && agents.every(one) : agents.some(one);
  }
  const reads = toolName === 'read_file' ? readPaths(args) : toolName === 'apply_patch' ? patchPaths(patchArg(args)) : undefined;
  if (reads) {
    if (toolName === 'apply_patch' && !reads.length) {
      // No file found in the patch: fail closed for deny/ask rather than let a path rule miss.
      return mode !== 'allow';
    }
    // A batched read (or a patch over several files) is judged on every file it reads: deny/ask if any matches, allow only if all do.
    const one = (p: string) => matchPathRule(rule.specifier!, p, ctx.root, ctx.home);
    return mode === 'allow' ? reads.length > 0 && reads.every(one) : reads.some(one);
  }
  const target = specifierTarget(toolName, args);
  if (!target) {
    return false;
  }
  if (target.kind === 'command') {
    const one = (c: string) => matchCommandRule(rule.specifier!, c);
    if (mode === 'allow') {
      // What a substitution runs is not what the rule names: never allowed by a rule.
      const parts = splitCommandChain(target.value);
      return !hasSubstitution(target.value) && parts.length > 0 && parts.every(one);
    }
    const all = (cmd: string): string[] => [...splitCommandChain(cmd), ...commandSubstitutions(cmd).flatMap(all)];
    return all(target.value).some(one);
  }
  if (target.kind === 'url') {
    return matchDomainRule(rule.specifier, target.value);
  }
  if (target.kind === 'path' || PATH_TOOLS.has(ruleTool)) {
    return matchPathRule(rule.specifier, target.value, ctx.root, ctx.home);
  }
  return matchCommandRule(rule.specifier, target.value);
}

/** Evaluate the rule lists for a tool call. `extraAllow` are per-run rules (a slash command's `allowed-tools`). */
export function evaluatePermission(perm: PermissionSettings, toolName: string, args: Record<string, unknown>, ctx: MatchContext = {}, extraAllow: string[] = []): PermissionResult {
  const lists: [Decision, string[]][] = [
    ['deny', perm.deny],
    ['ask', perm.ask],
    ['allow', [...perm.allow, ...extraAllow]],
  ];
  for (const [decision, rules] of lists) {
    for (const raw of rules) {
      const rule = parseRule(raw);
      if (rule && ruleMatches(rule, toolName, args, ctx, decision)) {
        return { decision, rule: rule.raw };
      }
    }
  }
  return { decision: 'none' };
}

/** What `permissions.defaultMode` says when no rule matched. */
export function defaultModeDecision(mode: PermissionSettings['defaultMode'], toolName: string, approvalKind?: string, effectiveMode?: string): Decision | 'none' {
  if (mode === 'bypassPermissions') {
    return 'allow';
  }
  if (mode === 'acceptEdits' && (TOOL_ALIASES[toolName] ?? []).some((a) => EDIT_FAMILY.has(a))) {
    return 'allow';
  }
  if (mode === 'dontAsk') {
    // Only what would have prompted is refused; reads and auto-approved kinds run as usual.
    return !approvalKind || effectiveMode === 'always' ? 'none' : 'deny';
  }
  return 'none';
}

/** Maps a hook's `updatedInput` (Claude field names) back onto our tool's arguments. */
export function fromClaudeToolInput(toolName: string, updated: Record<string, unknown>, original: Record<string, unknown>): Record<string, unknown> {
  const out: Record<string, unknown> = { ...original };
  const aliases: Record<string, string> = { file_path: 'path', old_string: 'old_text', new_string: 'new_text', subagent_type: 'agent' };
  if (toolName === 'grep_search') {
    aliases.pattern = 'query';
    aliases.glob = 'include_pattern';
  }
  for (const [k, v] of Object.entries(updated)) {
    out[aliases[k] ?? k] = v;
  }
  return out;
}

/** Shapes our tool arguments the way Claude Code hooks expect (`tool_input.file_path`, `tool_input.command`, …). */
export function claudeToolInput(toolName: string, args: Record<string, unknown>): Record<string, unknown> {
  const out: Record<string, unknown> = { ...args };
  const p = args.path;
  if (typeof p === 'string' && out.file_path === undefined) {
    out.file_path = p;
  }
  if (toolName === 'read_file') {
    const reads = readPaths(args);
    if (reads) {
      out.file_path ??= reads[0];
      out.file_paths ??= reads;
    }
  }
  if (toolName === 'edit_file') {
    out.old_string ??= args.old_text;
    out.new_string ??= args.new_text;
  }
  if (toolName === 'file_search' && typeof args.pattern === 'string') {
    out.pattern = args.pattern;
  }
  if (toolName === 'grep_search') {
    out.pattern ??= args.query;
    out.glob ??= args.include_pattern;
  }
  if (toolName === 'run_subagent') {
    out.subagent_type ??= args.agent;
  }
  return out;
}
