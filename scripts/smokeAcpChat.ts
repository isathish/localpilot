/**
 * Smoke checks (bundled into scripts/smoke.ts) for the ACP chat extras the Visual Studio chat uses (acpChatExtra.ts):
 * Auto and specialist modes over session/set_mode, chat events for clients that ask for them (and none for others),
 * tool-call `_meta` (exit code, tests), live command output, steering a running prompt, mentions, usage and plan events.
 */
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { AcpHost } from '../src/cli/acp';
import { ACP_EVENT_METHOD, ACP_MODE_IDS, acpModes, applyModeId, autoRoute, chatEvent, chatMethods, CHAT_EXT, endRun, expandMentions, listFiles, LiveOutput, mentionItems, mentionReader, modeIdOf, registerRun, savePlan, specialMentions, toolMeta, usageEvent } from '../src/cli/acpChatExtra';
import { RunControl } from '../src/agent/runControl';
import { Session } from '../src/types';
import { acpClient, stubAcpHost, stubSession } from './smokeAutomation';

type Check = (name: string, cond: boolean, detail?: unknown) => void;

export async function acpChat(check: Check): Promise<void> {
  // Modes: the five core modes, Auto, then the specialists; a specialist runs in its base mode.
  const ids = acpModes().map((m) => m.id);
  check('acp chat: modes are core, auto, then the specialists', ids.slice(0, 6).join() === 'agent,multitask,debug,plan,ask,auto' && ids.includes('review') && ids.includes('test') && ids.length === ACP_MODE_IDS.length, ids);
  const s = stubSession('m1');
  check('acp chat: review runs in ask mode', applyModeId(s, 'review') && s.mode === 'ask' && s.specialist === 'review' && modeIdOf(s) === 'review');
  check('acp chat: auto keeps the chat in auto', applyModeId(s, 'auto') && s.autoMode === true && modeIdOf(s) === 'auto');
  check('acp chat: a core mode clears auto and the specialist', applyModeId(s, 'plan') && !s.autoMode && !s.specialist && modeIdOf(s) === 'plan');
  check('acp chat: an unknown mode is refused', !applyModeId(s, 'wizard') && s.mode === 'plan');
  applyModeId(s, 'auto');
  const routed = autoRoute(s, 'What does this project do?', 0);
  check('acp chat: auto routes a question to Ask and says why', routed?.route.mode === 'ask' && routed.event.kind === 'auto_mode' && typeof routed.event.reason === 'string' && modeIdOf(s) === 'auto', routed);
  check('acp chat: no auto route outside auto mode', autoRoute(stubSession('m2'), 'Fix it', 0) === undefined);

  // Tool meta, live output.
  const meta = toolMeta({ durationMs: 1200, data: { exitCode: 1, tests: { passed: 6, failed: 1, skipped: 0, runner: 'jest', failures: [{ name: 'adds', file: 'a.test.ts', line: 3, message: 'expected 2' }] } } });
  check('acp chat: tool meta has the exit code, duration and test counts', meta?.exitCode === 1 && meta.durationMs === 1200 && (meta.tests as { failed: number; failures: unknown[] }).failed === 1 && (meta.tests as { failures: unknown[] }).failures.length === 1, meta);
  check('acp chat: no tool meta for a plain read', toolMeta({ data: {} }) === undefined);
  const live = new LiveOutput(10, 250);
  check('acp chat: live output is throttled and bounded', live.push('c', 'hello ', 1000) === 'hello ' && live.push('c', 'world', 1100) === undefined && live.push('c', 'abcdefghijklmn', 1400)!.endsWith('jklmn') && live.push('c', '', 1700)!.length <= 12);

  // Chat events.
  const ctx = chatEvent({ sessionId: 's', type: 'context', payload: { contextTokens: 900, contextWindow: 4096 } });
  check('acp chat: the context meter event', ctx?.kind === 'context' && ctx.contextTokens === 900 && ctx.contextWindow === 4096, ctx);
  const w1 = chatEvent({ sessionId: 's', type: 'subagent_start', payload: { childId: 'k1', agent: 'coder', prompt: 'Fix the parser\nmore', label: '' } });
  const w2 = chatEvent({ sessionId: 's', type: 'tool_start', payload: { childId: 'k1', id: 't', name: 'read_file', args: { path: 'src/p.ts' } } });
  const w3 = chatEvent({ sessionId: 's', type: 'subagent_end', payload: { childId: 'k1', agent: 'coder', error: 'Stopped by user' } });
  check('acp chat: worker lanes start, report activity and stop', w1?.kind === 'worker' && w1.label === 'Fix the parser' && w2?.activity === 'Reading src/p.ts' && w3?.status === 'stopped', [w1, w2, w3]);
  check('acp chat: a main-run tool call is no worker event', chatEvent({ sessionId: 's', type: 'tool_start', payload: { id: 't', name: 'read_file', args: {} } }) === undefined);
  check('acp chat: memory and compaction events', chatEvent({ sessionId: 's', type: 'memory', payload: { saved: ['Uses pnpm'] } })?.kind === 'memory' && chatEvent({ sessionId: 's', type: 'compaction', payload: { before: 9000, after: 2000, removed: 12 } })?.after === 2000);

  // Usage and the plan card.
  const us = stubSession('u1');
  us.messages.push({ role: 'user', content: 'x' }, { role: 'assistant', content: 'y', meta: { usage: { in: 1200, out: 300, cached: 0, costUsd: 0.0042, requests: 2 }, model: 'openai/gpt' } });
  us.usage = { promptTokens: 5000, completionTokens: 900, cacheReadTokens: 0, costUsd: 0.02 } as Session['usage'];
  const ue = usageEvent(us, 0, { durationMs: 8000, steps: 3, toolCalls: 2 });
  check('acp chat: usage per turn with cost, time and the chat total', ue?.in === 1200 && ue.out === 300 && ue.costUsd === 0.0042 && ue.durationMs === 8000 && ue.model === 'openai/gpt' && ue.totalCostUsd === 0.02, ue);
  const ps = stubSession('plan-session-abcdef');
  ps.mode = 'plan';
  ps.todos = [{ id: '1', title: 'Add the parser', status: 'pending' }, { id: '2', title: 'Test it', status: 'pending' }] as Session['todos'];
  const written: string[] = [];
  const pe = savePlan(ps, '# Parser plan\n\nAdd a parser and test it.\n', '/ws', (f) => written.push(f));
  check('acp chat: a plan-mode checklist becomes a saved plan card', pe?.kind === 'plan_ready' && pe.title === 'Parser plan' && (pe.steps as string[]).length === 2 && written[0]?.endsWith('.plan.md') && ps.plan?.title === 'Parser plan', pe);
  check('acp chat: no plan card outside plan mode', savePlan(stubSession('x'), '# T', '/ws', () => undefined) === undefined);

  // Mentions.
  check('acp chat: special mentions and links in a prompt', specialMentions('see @codebase and #git, @https://example.com/a. and @src/a.ts').join() === 'codebase,git,https://example.com/a');
  const expanded = await expandMentions('look at @workspace', async (r) => `<${r}/>`);
  check('acp chat: special mentions are read and attached in front', expanded === '<workspace/>\n\nlook at @workspace', expanded);
  const readRefs: string[] = [];
  let asked = '';
  const reader = mentionReader({ readAttachment: async (ref: string) => (readRefs.push(ref), `<${ref}/>`) }, '/ws', 'q', async (url) => ((asked = url), false));
  const urlBlock = await reader('http://127.0.0.1:9/docs');
  const gitBlock = await reader('git');
  check('acp chat: an @URL is fetched by the URL reader (with the network approval); other mentions go to the workspace reader', !readRefs.some((r) => r.startsWith('http')) && urlBlock.startsWith('<url_content url="http://127.0.0.1:9/docs"') && gitBlock === '<git/>', { urlBlock, asked, readRefs });
  const items = mentionItems('par', ['src/parser.ts', 'src/app.ts', 'docs/parsing.md']);
  check('acp chat: @ menu ranks files and folders by fuzzy match', items[0]?.ref === 'src/parser.ts' && items.every((i) => i.kind !== 'special'), items);
  check('acp chat: @ menu offers @codebase first for "co"', mentionItems('co', ['src/a.ts'])[0]?.ref === 'codebase');
  check('acp chat: @ menu takes a URL as typed', mentionItems('https://example.com', [])[0]?.kind === 'url');
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'lp-acp-mentions-'));
  fs.mkdirSync(path.join(dir, 'src'));
  fs.writeFileSync(path.join(dir, 'src', 'main.cs'), '');
  fs.mkdirSync(path.join(dir, 'node_modules'));
  fs.writeFileSync(path.join(dir, 'node_modules', 'x.js'), '');
  const files = listFiles(dir);
  check('acp chat: the folder listing skips dependency folders', files.includes('src/main.cs') && !files.some((f) => f.startsWith('node_modules')), files);

  // Steering and stopping a worker, through the methods.
  const sessions = new Map<string, Session>();
  const methods = chatMethods({ storeFor: async () => { throw new Error('no store'); }, session: (id) => sessions.get(id), tracker: { restoreTurn: async () => ({ restored: 0, failed: 0 }), dropTurnsFrom: () => undefined, turnOriginals: () => new Map(), settle: async () => undefined }, running: () => false, cwd: () => dir });
  const ctl = new RunControl('s1');
  const child = ctl.child('k1', 'coder');
  registerRun('s1', ctl);
  const st = (await methods[CHAT_EXT.steer]({ sessionId: 's1', text: 'also update the docs' })) as { queued: boolean; id: string };
  check('acp chat: steering queues a message for the running prompt', st.queued && ctl.pendingSteers().length === 1 && ctl.pendingSteers()[0].content === 'also update the docs', st);
  const un = (await methods[CHAT_EXT.unsteer]({ sessionId: 's1', id: st.id })) as { removed: boolean };
  check('acp chat: a steering message can be withdrawn before it is read', un.removed && ctl.pendingSteers().length === 0);
  await methods[CHAT_EXT.steer]({ sessionId: 's1', text: 'left over' });
  const stopW = (await methods[CHAT_EXT.stopWorker]({ sessionId: 's1', childId: 'k1' })) as { stopped: boolean };
  check('acp chat: stopping one worker leaves the run going', stopW.stopped && child.aborted && !ctl.aborted);
  check('acp chat: the run ends with its unread steering messages', endRun('s1', ctl).join() === 'left over');
  check('acp chat: no steering once the run ended', ((await methods[CHAT_EXT.steer]({ sessionId: 's1', text: 'late' })) as { queued: boolean }).queued === false);
  const ts = stubSession('t1');
  ts.messages.push({ role: 'user', content: 'first', meta: { checkpoint: 5 } }, { role: 'assistant', content: 'ok' }, { role: 'user', content: 'second' });
  sessions.set('t1', ts);
  const turns = (await methods[CHAT_EXT.turns]({ sessionId: 't1' })) as { turns: { n: number; index: number; checkpoint: boolean }[] };
  check('acp chat: turns list the chat\'s prompts with their checkpoints', turns.turns.length === 2 && turns.turns[0].checkpoint && !turns.turns[1].checkpoint && turns.turns[1].index === 2, turns);
  fs.rmSync(dir, { recursive: true, force: true });

  // Over the wire: events go only to clients that ask; set_mode takes auto and specialists; tool meta and live output.
  const host: AcpHost = {
    ...stubAcpHost(),
    run: async (r) => {
      r.emit({ sessionId: r.session.id, type: 'context', payload: { contextTokens: 100, contextWindow: 1000 } });
      r.emit({ sessionId: r.session.id, type: 'tool_start', payload: { id: 'c1', name: 'run_command', args: { command: 'npm test' } } });
      r.emit({ sessionId: r.session.id, type: 'tool_progress', payload: { id: 'c1', chunk: 'PASS a.test.ts\n' } });
      r.emit({ sessionId: r.session.id, type: 'tool_end', payload: { id: 'c1', name: 'run_command', content: 'ok', durationMs: 5, data: { exitCode: 0, tests: { passed: 2, failed: 0, skipped: 0, runner: 'jest', failures: [] } } } });
      r.notify?.({ kind: 'usage', in: 1, out: 2 });
      return { text: '', completed: true };
    },
  };
  for (const optIn of [true, false]) {
    const { out, call } = acpClient(host, () => 'allow_once');
    await call('initialize', { protocolVersion: 1, clientCapabilities: optIn ? { _meta: { localpilot: { events: true } } } : {} });
    const sid = String((await call('session/new', { cwd: os.tmpdir() })).result?.sessionId);
    await call('session/prompt', { sessionId: sid, prompt: [{ type: 'text', text: 'go' }] });
    const events = out.filter((m) => m.method === ACP_EVENT_METHOD).map((m) => ((m.params as { event: { kind: string } }).event.kind));
    if (optIn) {
      check('acp chat: an opted-in client gets chat events', events.join() === 'context,usage', events);
      const updates = out.filter((m) => m.method === 'session/update').map((m) => (m.params as { update: Record<string, unknown> }).update);
      const progress = updates.find((u) => u.sessionUpdate === 'tool_call_update' && u.status === 'in_progress');
      const end = updates.find((u) => u.sessionUpdate === 'tool_call_update' && u.status === 'completed');
      check('acp chat: a running command streams its output', JSON.stringify(progress?.content ?? '').includes('PASS a.test.ts'), progress);
      check('acp chat: a finished command carries its exit code and tests in _meta', ((end?._meta as { localpilot?: { exitCode?: number; tests?: { passed: number } } })?.localpilot?.tests?.passed === 2) && (end?._meta as { localpilot: { exitCode: number } }).localpilot.exitCode === 0, end);
      const r1 = await call('session/set_mode', { sessionId: sid, modeId: 'review' });
      const modeUpdate = out.filter((m) => m.method === 'session/update').map((m) => (m.params as { update: Record<string, unknown> }).update).reverse().find((u) => u.sessionUpdate === 'current_mode_update');
      check('acp chat: set_mode takes a specialist and reports it', !r1.error && modeUpdate?.currentModeId === 'review', modeUpdate);
      const r2 = await call('session/set_mode', { sessionId: sid, modeId: 'auto' });
      const state = await call('session/set_config_option', { sessionId: sid, configId: 'mode', value: 'auto' });
      check('acp chat: auto is a mode of the chat', !r2.error && JSON.stringify(state.result).includes('"currentValue":"auto"'), state);
    } else {
      check('acp chat: a client that did not ask gets no chat events', events.length === 0, events);
    }
  }
}
