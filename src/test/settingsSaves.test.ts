import * as assert from 'assert';
import * as fs from 'fs';
import * as path from 'path';
import * as vm from 'vm';
import { isUnregisteredSettingError, machineScopedKeys } from '../ui/settingsPanel';

const EXT_ROOT = path.resolve(__dirname, '..', '..');
const read = (rel: string) => fs.readFileSync(path.join(EXT_ROOT, rel), 'utf8');
/** Values made inside the vm context have that realm's prototypes; deepStrictEqual compares plain copies. */
const plain = <T>(v: T): T => (v === undefined ? v : (JSON.parse(JSON.stringify(v)) as T));

type Entry = { value?: unknown; default?: unknown; scope: string; userValue?: unknown; workspaceValue?: unknown };
interface Pipeline {
  set: (key: string, value: unknown) => void;
  reset: (key: string) => void;
  onSaved: (m: { id: number; key: string; ok: boolean; error?: string; action?: unknown }) => void;
  holdPending: (prev: Record<string, Entry>, next: Record<string, Entry>) => void;
  takeTouched: (changed: string[]) => string[];
  posts: { type: string; key: string; value?: unknown; scope: string; id: number }[];
  toasts: unknown[][];
  redrawn: string[];
  state: { scope: string; page: string; section: string; data: { settings: Record<string, Entry>; machineKeys?: string[] } };
}

/** The save pipeline of media/settings.js (set, reset, onSaved and the state-push helpers), lifted out of the IIFE and
 *  run as is against a fake page state, the way settingsRedesign.test.ts runs the search. */
function pipeline(settings: Record<string, Entry>, machineKeys: string[] = []): Pipeline {
  const src = read('media/settings.js');
  const start = src.indexOf('  const pendingSaves = new Map();');
  const end = src.indexOf('  const debounce = (fn, ms) =>');
  assert.ok(start > 0 && end > start, 'the save pipeline is found in media/settings.js');
  const sb: Record<string, unknown> = {
    posts: [], toasts: [], redrawn: [],
    state: { scope: 'user', page: 'settings', section: 'skills', data: { settings, machineKeys } },
    I: { check: '' },
    app: { querySelector: () => null, querySelectorAll: () => [] },
    STRUCTURAL_KEYS: new Set(['providers', 'mcpServers', 'models.disabled', 'webSearch.provider']),
    setTimeout, clearTimeout,
  };
  vm.runInNewContext(`
    const S = (key) => state.data.settings[key] || { value: undefined, default: undefined, scope: 'default' };
    const policyRefuses = () => '';
    const post = (m) => posts.push(m);
    const toast = (...a) => toasts.push(a);
    const refreshComponents = (keys) => redrawn.push(...keys);
    const render = () => redrawn.push('*render');
    const requestDashboard = () => undefined;
    const USER_ONLY = (k) => k.startsWith('approvals.');
    const MACHINE_ONLY = (k) => state.data.machineKeys.includes(k);
    ${src.slice(start, end)}
    out_ = { set, reset, onSaved, holdPending, takeTouched };`, sb, { timeout: 5_000 });
  return { ...(sb.out_ as object), posts: sb.posts, toasts: sb.toasts, redrawn: sb.redrawn, state: sb.state } as Pipeline;
}

suite('Settings saves: quick edits, refused writes, held pushes and machine settings', () => {
  test('two quick list edits both land: the second starts from the first, not from the last snapshot', () => {
    const p = pipeline({ skillsPaths: { value: ['~/a'], default: [], scope: 'user', userValue: ['~/a'] } });
    const own = () => (p.state.data.settings.skillsPaths.userValue as string[]) ?? [];
    p.set('skillsPaths', [...own(), '/one']);
    p.set('skillsPaths', [...own(), '/two']);
    assert.deepStrictEqual(plain(p.posts.map((m) => m.value)), [['~/a', '/one'], ['~/a', '/one', '/two']]);
    assert.deepStrictEqual(plain(p.state.data.settings.skillsPaths.value), ['~/a', '/one', '/two'], 'the page shows the edit at once');
  });

  test('a write in Workspace scope updates the workspace value and what is in effect; a user write under a workspace override does not', () => {
    const p = pipeline({ 'sessions.retention': { value: 30, default: 50, scope: 'workspace', userValue: 40, workspaceValue: 30 } });
    p.state.scope = 'user';
    p.set('sessions.retention', 60);
    assert.strictEqual(p.state.data.settings['sessions.retention'].value, 30, 'the workspace value still applies');
    assert.strictEqual(p.state.data.settings['sessions.retention'].userValue, 60);
    p.state.scope = 'workspace';
    p.set('sessions.retention', 10);
    assert.strictEqual(p.state.data.settings['sessions.retention'].value, 10);
    assert.strictEqual(p.state.data.settings['sessions.retention'].scope, 'workspace');
  });

  test('a machine-scoped key is written to User settings even in Workspace scope (VS Code refuses it there)', () => {
    const p = pipeline({ 'sync.deviceName': { value: '', default: '', scope: 'default' } }, ['sync.deviceName']);
    p.state.scope = 'workspace';
    p.set('sync.deviceName', 'laptop');
    const e = p.state.data.settings['sync.deviceName'];
    assert.strictEqual(e.userValue, 'laptop');
    assert.strictEqual(e.workspaceValue, undefined);
    assert.strictEqual(e.scope, 'user');
  });

  test('reset clears the scope in effect and shows the default', () => {
    const p = pipeline({ 'memory.enabled': { value: false, default: true, scope: 'user', userValue: false } });
    p.reset('memory.enabled');
    assert.strictEqual(p.posts[0].type, 'reset');
    assert.strictEqual(p.posts[0].scope, 'user');
    assert.strictEqual(p.state.data.settings['memory.enabled'].value, true);
    assert.strictEqual(p.state.data.settings['memory.enabled'].scope, 'default');
  });

  test('a state push while a write is in flight keeps the edit; the host value applies once the write is answered', () => {
    const before: Entry = { value: [], default: [], scope: 'default' };
    const p = pipeline({ 'plugins.marketplaces': before });
    p.set('plugins.marketplaces', ['a/b']);
    const edit = p.state.data.settings['plugins.marketplaces'];
    // A push read from the config before the write landed: it must not flip the list back.
    const next = { 'plugins.marketplaces': { ...before } };
    p.holdPending(p.state.data.settings, next);
    assert.deepStrictEqual(plain(next['plugins.marketplaces']), plain(edit), 'the push carries the page\'s copy while the write is pending');
    // The answer: the held host value applies and the list is rebuilt from it.
    p.state.data.settings = next;
    p.onSaved({ id: p.posts[0].id, key: 'plugins.marketplaces', ok: true });
    assert.deepStrictEqual(plain(p.state.data.settings['plugins.marketplaces']), plain(before));
    assert.ok(p.redrawn.includes('plugins.marketplaces'), 'rebuilt from the host value');
  });

  test('a written key is rebuilt by the push that follows even when the value matches; structural keys only on a difference', () => {
    const p = pipeline({ 'memory.enabled': { value: true, default: true, scope: 'default' }, providers: { value: [], default: [], scope: 'default' } });
    p.set('memory.enabled', false);
    p.set('providers', []);
    p.onSaved({ id: p.posts[0].id, key: 'memory.enabled', ok: true });
    p.onSaved({ id: p.posts[1].id, key: 'providers', ok: true });
    assert.deepStrictEqual(plain(p.takeTouched([])), ['memory.enabled']);
    assert.deepStrictEqual(plain(p.takeTouched([])), [], 'only once');
  });

  test('a refused write puts the stored value back and shows the host\'s action (Reload window) on the error', () => {
    const p = pipeline({ 'memory.enabled': { value: true, default: true, scope: 'default' } });
    p.set('memory.enabled', false);
    assert.strictEqual(p.state.data.settings['memory.enabled'].value, false);
    const action = { label: 'Reload window', command: 'workbench.action.reloadWindow' };
    p.onSaved({ id: p.posts[0].id, key: 'memory.enabled', ok: false, error: 'LocalPilot was updated in this window. Reload it to save new settings.', action });
    assert.strictEqual(p.state.data.settings['memory.enabled'].value, true, 'back to the stored value');
    assert.ok(p.redrawn.includes('memory.enabled'), 'the switch is rebuilt');
    assert.deepStrictEqual(plain(p.toasts[0]), ['LocalPilot was updated in this window. Reload it to save new settings.', 'error', action]);
  });

  test('a refused write while a later one of the same key is in flight leaves the later one to decide', () => {
    const p = pipeline({ 'webSearch.maxResults': { value: 5, default: 5, scope: 'default' } });
    p.set('webSearch.maxResults', 6);
    p.set('webSearch.maxResults', 7);
    p.onSaved({ id: p.posts[0].id, key: 'webSearch.maxResults', ok: false, error: 'nope' });
    assert.strictEqual(p.state.data.settings['webSearch.maxResults'].value, 7);
    p.onSaved({ id: p.posts[1].id, key: 'webSearch.maxResults', ok: true });
    assert.strictEqual(p.state.data.settings['webSearch.maxResults'].value, 7);
  });

  test('VS Code\'s "not a registered configuration" refusal is recognised (stale window after an in-place update)', () => {
    assert.ok(isUnregisteredSettingError('Unable to write localpilot.tools.timeouts because it is not a registered configuration.'));
    assert.ok(!isUnregisteredSettingError('Unable to write to Workspace Settings because no workspace is opened.'));
    const panel = read('src/ui/settingsPanel.ts');
    assert.match(panel, /action: \{ label: 'Reload window', command: 'workbench\.action\.reloadWindow' \}/, 'the refusal carries a Reload window action');
    assert.doesNotMatch(panel, /staleReloadOffered/, 'one toast per refusal (the page replaces a repeated one), not an extra warning');
    assert.match(read('media/settings.js'), /o\._text === String\(text\) && o\.classList\.contains\(lv\)/, 'an identical toast replaces the one on screen');
  });

  test('machine and application settings are found from package.json and forced to User scope', () => {
    const pkg = JSON.parse(read('package.json')) as { contributes: { configuration: unknown } };
    const keys = machineScopedKeys(pkg.contributes.configuration, ['sync.enabled', 'continuity.dataDir', 'approvals.terminal', 'memory.enabled']);
    assert.deepStrictEqual(keys, ['sync.enabled', 'continuity.dataDir', 'approvals.terminal']);
    assert.deepStrictEqual(machineScopedKeys([{ properties: { 'localpilot.a': { scope: 'machine' } } }, { properties: { 'localpilot.b': {} } }], ['a', 'b']), ['a']);
    const panel = read('src/ui/settingsPanel.ts');
    assert.match(panel, /if \(isUserOnlySetting\(key\) \|\| this\.machineKeys\(\)\.includes\(key\)\) \{\n\s*scope = 'user';/);
    assert.match(panel, /machineKeys: this\.machineKeys\(\),/, 'the page learns which keys are machine-scoped');
  });

  test('every localpilot.* setting in package.json can be reached from the Settings page', () => {
    const pkg = JSON.parse(read('package.json')) as { contributes: { configuration: { properties: Record<string, unknown> } | { properties: Record<string, unknown> }[] } };
    const all = ([] as { properties: Record<string, unknown> }[]).concat(pkg.contributes.configuration).flatMap((c) => Object.keys(c.properties)).map((k) => k.replace(/^localpilot\./, ''));
    const panel = read('src/ui/settingsPanel.ts');
    const settingKeys = new Set([...(/const SETTING_KEYS = \[([\s\S]*?)\] as const;/.exec(panel)?.[1] ?? '').matchAll(/'([^']+)'/g)].map((m) => m[1]));
    assert.deepStrictEqual(all.filter((k) => !settingKeys.has(k)), [], 'every contributed setting is on the page\'s allow-list');
    assert.match(read('media/settings.js'), /field\('tools\.timeouts', 'Time limit per tool', [^\n]*'json', \{ unit: 'tool' \}\)/, 'per-tool time limits have a row');
  });

  test('controls: temperature writes -1 for Model default and covers 0–2; sliders announce their words; dashboard ranges shorten', () => {
    const js = read('media/settings.js');
    assert.match(js, /field\('temperature', [^\n]*'range', \{ min: -0\.05, max: 2, step: 0\.05, [^\n]*cast: \(v\) => \(v < 0 \? -1 : v\) \}\)/);
    assert.match(js, /r\.setAttribute\('aria-valuetext', String\(t\)\)/);
    assert.match(js, /r\.onchange = \(\) => set\(key, opts\.cast \? opts\.cast\(Number\(r\.value\)\) : Number\(r\.value\)\);/);
    assert.match(js, /const short = l\.replace\(\/\^\(\\d\+\) days\$\/, '\$1d'\)/, 'dashboard ranges get 7d / 30d / 90d');
    assert.ok(read('media/settings.css').includes('.dash-bar .seg .long { display: none; } .dash-bar .seg .short { display: inline; }'));
  });

  test('destructive provider buttons confirm; a folded section\'s status mark moves onto ⋯; anchors without href get a tab stop', () => {
    const js = read('media/settings.js');
    assert.match(js, /confirmClick\(foot\.querySelector\('#rm'\), `Remove \$\{p\.displayName \|\| p\.id\}\?`/, 'Remove provider asks first');
    assert.equal((js.match(/confirmClick\(forget, 'Remove the key\?'/g) || []).length, 2, 'both Remove key buttons ask first');
    assert.match(js, /const hidden = items\.filter\(\(a\) => a\.classList\.contains\('ovf'\) && a\.querySelector\('\.navst'\)\);/);
    assert.match(js, /for \(const a of root\.querySelectorAll\('a:not\(\[href\]\):not\(\[tabindex\]\)'\)\) \{ a\.tabIndex = 0;/);
    assert.match(js, /if \(\/ResizeObserver loop\/i\.test\(String\(e\.message \|\| ''\)\)\) \{ return; \}/, 'Chromium\'s ResizeObserver notice is not logged as an error');
  });
});
