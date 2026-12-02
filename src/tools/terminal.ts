import * as vscode from 'vscode';
import * as cp from 'child_process';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { getConfig } from '../config';
import { checkReadOnlyCommand, destructiveReason, isReadOnlyOrSafe } from '../agent/commandGuard';
import { summarizeTests, type TestSummary } from '../agent/healing/parsers/testSummary';
import { profileInvocation } from '../terminal/profiles';
import { agentTerminalProfile } from '../terminal/profileSetting';
import { commandOutputSince, CommandOutcome, CommandRun, findCommand, formatCommandOutcome, OutputCapture, stopCommand, stripAnsi } from '../terminal/commandRun';
import { IntegratedRunOptions, IntegratedRunResult } from '../terminal/terminalManager';
import { Tool } from '../types';
import { displayPath, resolveWorkspacePath } from './fs';

/** Runner that executes in a visible, branded VS Code terminal (set by the extension; absent in the CLI). */
export interface IntegratedTerminalRunner {
  run(sessionId: string, command: string, cwd: string, signal: AbortSignal, timeoutMs: number, reveal: boolean, opts?: IntegratedRunOptions): Promise<IntegratedRunResult | undefined>;
  release?(sessionId: string): void;
}
let integrated: IntegratedTerminalRunner | undefined;
export function setIntegratedTerminalRunner(r: IntegratedTerminalRunner | undefined): void {
  integrated = r;
}
/** Close the agent terminal a chat or subagent ran its commands in. */
export function releaseIntegratedTerminal(sessionId: string): void {
  integrated?.release?.(sessionId);
}

/** How long a `background: true` command is watched (startup errors, the port it listens on) before it is detached. */
const BACKGROUND_GRACE_MS = 3000;

const DANGEROUS = /\b(rm\s+-rf\s+[\/~]|sudo\b|mkfs|dd\s+if=|:\(\)\s*\{|shutdown|reboot|git\s+push\s+--force|git\s+reset\s+--hard|chmod\s+-R\s+777)/i;

export const runCommandTool: Tool = {
  approvalKind: 'terminal',
  definition: {
    name: 'run_command',
    description:
      'Run a shell command in the workspace root and return its stdout/stderr. Use for builds, tests, git, package managers. Long-running servers should be started with background=true. A command that keeps running past the detach timer (or that the user lets proceed) returns its output so far and keeps running; its later output is appended to a log file you can read with read_file.',
    parameters: {
      type: 'object',
      properties: {
        command: { type: 'string', description: 'Shell command line' },
        cwd: { type: 'string', description: 'Working directory relative to workspace (optional)' },
        timeout_seconds: { type: 'integer', description: 'Default 120' },
        background: { type: 'boolean', description: 'Start it, return its first few seconds of output and do not wait (for servers/watchers); later output goes to a log file' },
        requires_approval: { type: 'boolean', description: 'Set true for an impactful command (installs, deletes, deploys, pushes, system changes) so the user confirms it even when commands are auto-approved' },
      },
      required: ['command'],
    },
  },
  async execute(args, ctx) {
    let command = String(args.command ?? '').trim();
    if (!command) {
      return { content: 'command is required', isError: true };
    }
    const root = ctx.workspaceRoot ?? vscode.workspace.workspaceFolders?.[0]?.uri.fsPath ?? os.homedir();
    // Models often pass the workspace root itself (absolute) as cwd; joining that onto root gave a nonexistent path.
    let cwd = typeof args.cwd === 'string' && args.cwd.trim() ? path.resolve(root, args.cwd.trim()) : root;
    if ((ctx.workspaceRoot || vscode.workspace.workspaceFolders?.length) && cwd !== root) {
      // Isolated worktree: the real checkout maps onto the copy; either way never run outside the workspace.
      try {
        cwd = resolveWorkspacePath(cwd, ctx).fsPath;
      } catch {
        return { content: `cwd must be inside the ${ctx.isolatedFrom ? 'isolated ' : ''}workspace (${root}): ${cwd}`, isError: true };
      }
    }
    if (!fs.existsSync(cwd) || !fs.statSync(cwd).isDirectory()) {
      return { content: `cwd does not exist or is not a directory: ${cwd}. Omit cwd to run in the workspace root (${root}).`, isError: true };
    }
    if (ctx.readOnly) {
      // Plan/Ask: read-only commands only, refused before any approval card is shown.
      const guard = checkReadOnlyCommand(command);
      if (!guard.ok) {
        return { content: `${ctx.mode === 'ask' ? 'Ask' : 'Plan'} mode: ${guard.reason}. Only read-only commands run in ${ctx.mode === 'ask' ? 'Ask' : 'Plan'} mode.`, isError: true };
      }
    }
    // Synthetic self-healing check: set by the engine only, never derived from the model's arguments.
    const healing = ctx.healingExec?.origin === 'healing' ? ctx.healingExec : undefined;
    // The regex catches the classic shapes; the tokenised check sees through quoting, `&&`, subshells, `sh -c` and wrappers.
    const dangerous = DANGEROUS.test(command) || destructiveReason(command) !== undefined;
    const confirm = args.requires_approval === true || args.requires_approval === 'true';
    const ok = await ctx.requestApproval(
      dangerous ? 'Potentially destructive command' : 'Run command',
      `$ ${command}\nin ${displayPath(vscode.Uri.file(cwd), ctx) || cwd}`,
      'terminal',
      { dangerous, confirm, safeCommand: !dangerous && !confirm && (isReadOnlyOrSafe(command).ok || healing?.checkSpecMatch === true) }
    );
    if (!ok) {
      return { content: 'User declined to run the command.', isError: true };
    }
    if (ctx.signal.aborted) {
      return { content: 'Not run: the user stopped the run.', isError: true };
    }
    // The user rewrote the command in the approval prompt: that is what runs (still read-only in Ask/Plan), and the model is told.
    const edited = ctx.approvalEdit?.()?.trim();
    let editNote = '';
    if (edited && edited !== command) {
      if (ctx.readOnly) {
        const guard = checkReadOnlyCommand(edited);
        if (!guard.ok) {
          return { content: `${ctx.mode === 'ask' ? 'Ask' : 'Plan'} mode: ${guard.reason}. The edited command was not run.`, isError: true };
        }
      }
      editNote = `[The user edited the command before running it. Ran: ${edited}]\n`;
      command = edited;
    }
    const noted = <T extends { content: string }>(r: T): T => (editNote ? { ...r, content: editNote + r.content } : r);

    const termCfg = getConfig().terminal;
    const explicit = Number(args.timeout_seconds) > 0;
    const timeoutMs = healing
      ? Math.min(3600, Number(healing.timeoutSeconds) > 0 ? Number(healing.timeoutSeconds) : 120) * 1000
      : Math.min(600, explicit ? Number(args.timeout_seconds) : 120) * 1000;
    // Background commands detach after a short look at their startup output; others after the auto-detach timer
    // (sooner when the model asked for a shorter timeout). With the timer off the old hard kill at the timeout applies.
    // Healing checks never detach: a detached build would keep running and corrupt later checks.
    const auto = Math.max(0, termCfg.autoDetachSeconds) * 1000;
    const detachAfterMs = healing ? 0 : args.background ? BACKGROUND_GRACE_MS : auto ? (explicit ? Math.min(auto, timeoutMs) : auto) : 0;
    const report = (o: CommandOutcome) => {
      try {
        healing?.rawOutcome({ ...o, output: stripAnsi(o.output) });
      } catch {
        /* the engine's collector must not break the tool */
      }
    };
    const id = ctx.callId ?? `cmd-${Date.now().toString(36)}`;
    const onOutput = ctx.output;
    if (integrated && termCfg.runInIntegratedTerminal) {
      // Visible, branded terminal via shell integration; the user sees the command run live.
      const opts: IntegratedRunOptions = healing ? { id, onOutput, detachAfterMs, killOnTimeout: true, capture: new OutputCapture(50_000, 150_000) } : { id, onOutput, detachAfterMs };
      const r = await integrated.run(ctx.sessionId, command, cwd, ctx.signal, timeoutMs, termCfg.reveal, opts).catch(() => undefined);
      if (r) {
        report(r);
        const res = noted(formatCommandOutcome(command, r));
        return { ...res, data: { ...res.data, terminal: true, ...testData(command, r.output, root) } };
      }
    }
    const profile = agentTerminalProfile();
    const sh = profileInvocation(command, profile, { login: true });
    const child = cp.spawn(sh.file, sh.args, {
      cwd,
      windowsVerbatimArguments: sh.windowsVerbatimArguments,
      env: { ...process.env, ...profileEnv(profile?.env), CI: '1', GIT_PAGER: 'cat', PAGER: 'cat', FORCE_COLOR: '0', NO_COLOR: '1' },
      // Own process group so a timeout/stop can take down everything the command started, not just the shell.
      detached: process.platform !== 'win32',
      stdio: ['ignore', 'pipe', 'pipe'],
      windowsHide: true,
    });
    const run = new CommandRun({ id, sessionId: ctx.sessionId, command, kill: () => killTree(child), onOutput, detachAfterMs, timeoutMs, signal: ctx.signal, capture: new OutputCapture(50_000, 150_000), noDetach: !!healing });
    const push = (d: string) => run.push(d);
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', push);
    child.stderr.on('data', push);
    child.on('error', (e) => run.fail(e.message));
    child.on('close', (code) => run.finish(code));
    const outcome = await run.result;
    report(outcome);
    const res = noted(formatCommandOutcome(command, outcome));
    return { ...res, data: { ...res.data, ...testData(command, outcome.output, root) } };
  },
};

/** `{ tests }` for the chat's result badge when the output is a test run's (counts and the failing tests), else nothing. */
function testData(command: string, output: string | undefined, root: string): { tests?: TestSummary } {
  try {
    const tests = output ? summarizeTests(stripAnsi(output), root, command) : undefined;
    return tests ? { tests } : {};
  } catch {
    return {};
  }
}

/** A profile's env for a child process: null entries unset the variable, so they become undefined. */
function profileEnv(env: Record<string, string | null> | undefined): NodeJS.ProcessEnv {
  return Object.fromEntries(Object.entries(env ?? {}).map(([k, v]) => [k, v ?? undefined]));
}

/** Kill the shell and every process it started (servers, watchers, test runners). */
export function killTree(child: cp.ChildProcess): void {
  // No exitCode check: the shell may be gone while a backgrounded child still holds the output pipes.
  if (child.pid === undefined) {
    return;
  }
  try {
    if (process.platform === 'win32') {
      cp.spawn('taskkill', ['/pid', String(child.pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true }).on('error', () => child.kill('SIGKILL'));
    } else {
      process.kill(-child.pid, 'SIGKILL');
    }
  } catch {
    child.kill('SIGKILL');
  }
}

export { stripAnsi } from '../terminal/commandRun';

/** Most a single command_output call waits for a background command to finish or print something. */
const MAX_OUTPUT_WAIT_S = 60;

export const commandOutputTool: Tool = {
  // Reads only: it can run beside other read-only calls (never served from the per-turn cache).
  parallelSafe: true,
  definition: {
    name: 'command_output',
    description: 'Check on a command that keeps running in the background (run_command with background=true, or one that kept running after the detach timer): whether it is still running or exited (with its exit code), and the output it printed since the last check. Pass the id from the run_command result.',
    parameters: {
      type: 'object',
      properties: {
        id: { type: 'string', description: 'The command id run_command returned' },
        wait_seconds: { type: 'integer', description: `Wait up to this long (max ${MAX_OUTPUT_WAIT_S}) for new output or the exit before answering (default 0)` },
      },
      required: ['id'],
    },
  },
  async execute(args, ctx) {
    const id = String(args.id ?? args._raw ?? '').trim();
    if (!id) {
      return { content: 'command_output needs "id": the command id from the run_command result.', isError: true };
    }
    const wait = Math.min(MAX_OUTPUT_WAIT_S, Math.max(0, Number(args.wait_seconds) || 0)) * 1000;
    let r = commandOutputSince(id);
    const until = Date.now() + wait;
    let collected = r?.output ?? '';
    while (r && r.status === 'running' && !collected && Date.now() < until && !ctx.signal.aborted) {
      await new Promise((res) => setTimeout(res, 500));
      r = commandOutputSince(id);
      collected += r?.output ?? '';
    }
    if (!r) {
      return { content: `No command with id "${id}". Ids are shown in run_command results ("Its id is …"); commands from earlier sessions are gone.`, isError: true };
    }
    if (r.status === 'waiting') {
      return { content: `${id} ($ ${r.command}) is still running and its run_command call is waiting for it; the output arrives with that result.` };
    }
    const shown = stripAnsi(collected || r.output);
    const skipped = r.skipped ? `[${r.skipped.toLocaleString()} earlier characters skipped; the whole log is ${r.logPath}]\n` : '';
    const state = r.status === 'running' ? 'still running' : r.failed ? `failed: ${r.failed}` : `exited with code ${r.exitCode ?? 'unknown'}`;
    return { content: `$ ${r.command}\n[${state}]\n${skipped}${shown.trim() ? shown.trimEnd() : '(no new output since the last check)'}`, data: { status: r.status, exitCode: r.exitCode } };
  },
};

export const killCommandTool: Tool = {
  // Ends a process: governed by the terminal approval (approvals.terminal = safe runs it without asking).
  approvalKind: 'terminal',
  definition: {
    name: 'kill_command',
    description: 'Stop a command that keeps running in the background (a dev server, a watcher) and everything it started. Pass the id from the run_command result.',
    parameters: {
      type: 'object',
      properties: { id: { type: 'string', description: 'The command id run_command returned' } },
      required: ['id'],
    },
  },
  async execute(args, ctx) {
    const id = String(args.id ?? args._raw ?? '').trim();
    const found = id ? findCommand(id) : undefined;
    if (!found) {
      return { content: `No command with id "${id}". Ids are shown in run_command results ("Its id is …").`, isError: true };
    }
    if (!found.run) {
      return { content: `${id} ($ ${found.ended!.command}) already exited (code ${found.ended!.exitCode ?? 'unknown'}). Nothing to stop.` };
    }
    if (!(await ctx.requestApproval('Stop background command', `$ ${found.run.command}\n(id ${id})`, 'terminal', { safeCommand: true }))) {
      return { content: 'User declined to stop the command.', isError: true };
    }
    stopCommand(id);
    // The process tree is killed at once; wait briefly for the exit to be recorded.
    for (let i = 0; i < 20 && findCommand(id)?.run; i++) {
      await new Promise((res) => setTimeout(res, 100));
    }
    return { content: `Stopped ${id} ($ ${found.run.command}).` };
  },
};

export const terminalTools: Tool[] = [runCommandTool, commandOutputTool, killCommandTool];
