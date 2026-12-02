// LocalPilot's management methods over the Agent Client Protocol, for editors that show a settings page (the Visual
// Studio extension). Every method calls the CLI's own code (`providers`, `secrets`, `mcp`, `/settings`, the model
// manager, telemetry, memory): nothing here re-implements what those commands do. Secret values are write-only: no
// method returns one.
import * as fs from 'fs/promises';
import * as path from 'path';
import * as vscode from 'vscode';
import { getConfig, setSkillEnabled } from '../config';
import { isCloudProvider, isRemoteUrl, keyStatus } from '../providers/cloud';
import { probeProvider } from '../providers/discovery';
import { PROVIDER_PRESETS } from '../providers/presets';
import type { ModelManager } from '../providers/modelManager';
import type { ProviderRegistry } from '../providers/registry';
import { cliSecretError, cliSecretsFile, cliSecretStore, openCliSecrets } from '../secrets/cliSecrets';
import { secretUsage, usedBy } from '../secrets/usage';
import type { MemoryStore } from '../agent/memory';
import type { WorkspaceContext } from '../context/workspaceContext';
import type { TelemetrySummary } from '../telemetry/telemetry';
import type { InstallTarget } from '../providers/catalog';
import { createGalleryRegistries, galleryInstallRef, GallerySource, isValidInstallRef } from '../providers/modelGallery';
import type { RegistryCapability, RegistrySort, RegistryTag } from '../providers/ollamaRegistry';
import type { SkillManager } from '../agent/skills';
import { getManagedPolicy, isManaged, policyLocks } from '../agent/managedPolicy';
import { signInMcpServer } from '../mcp/mcpManager';
import { cliMcpOAuth } from './mcpOAuth';
import { addProvider, configured, removeProvider, setProviderEnabled, setProviderKey, Style, testProviders } from './providers';
import { cmdMcp, McpCmdOptions, parseMcpArgs } from './mcpCmd';
import { CLI_SETTINGS_PATH, LOG_FILE, reloadSettingsIfChanged, savedSettings } from './vscodeShim';

type Json = Record<string, unknown>;
export type ManageHandler = (params: Json) => Promise<unknown>;

/** What the management methods need from the running CLI. */
export interface ManageDeps {
  version: string;
  providers: ProviderRegistry;
  telemetry?: { summary(days: number): Promise<TelemetrySummary> };
  memory?: MemoryStore;
  workspace?: WorkspaceContext;
  models?: ModelManager;
  /** Skills and subagents (the Skills & subagents section). */
  skills?: SkillManager;
  /** The folder project-scoped things (`.mcp.json`) belong to. */
  cwd(): string;
  /** Plugin servers and trust for `mcp list` (as `localpilot mcp` passes them). */
  mcp?(): Pick<McpCmdOptions, 'pluginServers' | 'isTrusted'>;
}

/** Plain text for messages: the editor shows them as they are. */
const PLAIN: Style = { bold: (t) => t, dim: (t) => t, red: (t) => t, green: (t) => t, yellow: (t) => t, amber: (t) => t, cyan: (t) => t };

/** Runs one of the CLI's commands and returns its exit code with what it printed (ANSI-free). */
async function run(fn: (out: (s: string) => void) => Promise<number>): Promise<{ ok: boolean; code: number; message: string }> {
  const lines: string[] = [];
  const code = await fn((s) => lines.push(s));
  return { ok: code === 0, code, message: lines.join('\n').replace(/\u001b\[[0-9;]*m/g, '').trim() };
}

/**
 * The settings the panel may change (others stay in config.json / VS Code settings), with the values each accepts:
 * the same as package.json declares (`maxIterations` is clamped to 5–500 when read, so other numbers are refused).
 */
export const MANAGED_SETTINGS: Record<string, (v: unknown) => boolean> = {
  defaultModel: (v) => typeof v === 'string',
  'approvals.terminal': (v) => ['always', 'safe', 'ask', 'never'].includes(String(v)),
  'approvals.write': (v) => ['always', 'ask', 'never'].includes(String(v)),
  'approvals.delete': (v) => ['always', 'ask', 'never'].includes(String(v)),
  'approvals.network': (v) => ['always', 'ask', 'never'].includes(String(v)),
  'approvals.mcp': (v) => ['always', 'ask', 'never'].includes(String(v)),
  'approvals.dangerousAlwaysAsk': (v) => typeof v === 'boolean',
  maxIterations: (v) => typeof v === 'number' && Number.isInteger(v) && v >= 5 && v <= 500,
  'memory.enabled': (v) => typeof v === 'boolean',
  'telemetry.enabled': (v) => typeof v === 'boolean',
  // Shared with VS Code (localpilot.appearance.*), Visual Studio and SSMS: each editor shows the chat this way.
  'appearance.density': (v) => ['comfortable', 'compact'].includes(String(v)),
  'appearance.textSize': (v) => ['small', 'default', 'large'].includes(String(v)),
  'appearance.motion': (v) => ['system', 'reduced'].includes(String(v)),
};

/** Names older clients sent for a setting (Visual Studio 1.x sent `memoryEnabled`, which nothing reads). */
const SETTING_ALIASES: Record<string, string> = { memoryEnabled: 'memory.enabled' };

/** Pure: the setting key a client's name stands for. */
export function settingKey(name: string): string {
  return SETTING_ALIASES[name] ?? name;
}

/** What the organization's policy decides for the panel's settings: locked keys and refused values, with the reason. */
export interface SettingLocks {
  locked: Record<string, string>;
  disabledOptions: Record<string, string[]>;
}

/** Pure: why the policy refuses `value` for `key`, or undefined (VS Code's Settings page refuses the same). */
export function policyRefusal(locks: SettingLocks | undefined, key: string, value: unknown): string | undefined {
  if (!locks) {
    return undefined;
  }
  if (locks.locked[key]) {
    return `${key} is set by your organization: ${locks.locked[key]}`;
  }
  if (value !== null && value !== undefined && locks.disabledOptions[key]?.includes(String(value))) {
    return `Your organization does not allow ${key} = ${String(value)}`;
  }
  return undefined;
}

function settingLocks(): SettingLocks | undefined {
  const l = policyLocks(getManagedPolicy());
  return l ? { locked: l.locked, disabledOptions: l.disabledOptions } : undefined;
}

/** Pure: the downloads a gallery tag offers, one per runtime that can install it (`qwen3:8b` for Ollama…). */
export function galleryInstalls(source: GallerySource, tag: Pick<RegistryTag, 'model' | 'tag'>): { target: InstallTarget; ref: string }[] {
  const out: { target: InstallTarget; ref: string }[] = [];
  for (const target of ['ollama', 'docker', 'lmstudio'] as InstallTarget[]) {
    const ref = galleryInstallRef(source, target, tag);
    if (ref && isValidInstallRef(target, ref)) {
      out.push({ target, ref });
    }
  }
  return out;
}

const GALLERY_SOURCES: readonly GallerySource[] = ['ollama', 'docker', 'huggingface'];
const GALLERY_CAPABILITIES = new Set(['tools', 'vision', 'thinking', 'embedding']);
const GALLERY_SORTS = new Set(['popular', 'newest', 'name']);

/** The provider a runtime's download refreshes (as VS Code's Settings page picks it). */
function runtimeProvider(target: InstallTarget): string | undefined {
  const providers = getConfig().providers;
  return target === 'ollama'
    ? providers.find((p) => p.type === 'ollama' && !isRemoteUrl(p.baseUrl))?.id
    : target === 'docker'
      ? providers.find((p) => /:12434\//.test(p.baseUrl) || p.id === 'docker')?.id
      : providers.find((p) => /:1234\//.test(p.baseUrl) || p.id === 'lmstudio')?.id;
}

/** The settings the panel shows, as the CLI reads them (VS Code settings < config.json; editor flags excluded). */
function settingsSnapshot(): Json {
  const cfg = getConfig();
  // `--acp` overrides approvals for its own run (every action asks the editor); the page shows what is saved.
  const files = savedSettings();
  const saved = (key: string, fallback: unknown) => files[key] ?? fallback;
  const locks = settingLocks();
  return {
    defaultModel: cfg.defaultModel,
    approvals: {
      terminal: saved('approvals.terminal', 'ask'),
      write: saved('approvals.write', 'always'),
      delete: saved('approvals.delete', 'ask'),
      network: saved('approvals.network', 'always'),
      mcp: saved('approvals.mcp', 'always'),
    },
    dangerousAlwaysAsk: saved('approvals.dangerousAlwaysAsk', true) !== false,
    maxIterations: Math.max(5, Math.min(500, Math.floor(Number(saved('maxIterations', 40)) || 40))),
    memoryEnabled: saved('memory.enabled', true) !== false,
    telemetryEnabled: saved('telemetry.enabled', true) !== false,
    // The chat's look, shared by every editor (as getConfig() reads it: unknown values fall back to the defaults).
    appearance: { ...cfg.appearance },
    configFile: CLI_SETTINGS_PATH,
    // Only the panel's keys: what the organization locks, and the values it refuses.
    locked: Object.fromEntries(Object.entries(locks?.locked ?? {}).filter(([k]) => k in MANAGED_SETTINGS)),
    disabledOptions: Object.fromEntries(Object.entries(locks?.disabledOptions ?? {}).filter(([k]) => k in MANAGED_SETTINGS)),
  };
}

async function secretStore() {
  return cliSecretStore() ?? (await openCliSecrets());
}

function secretUse(): Map<string, string[]> {
  const ws = vscode.workspace.getConfiguration('localpilot');
  return secretUsage({ providers: configured(), webSearchApiKey: ws.get<string>('webSearch.apiKey', ''), mcpServers: getConfig().mcpServers });
}

const NAME = /^[A-Za-z0-9_.:-]+$/;

/** The `_localpilot/…` management methods, by name. */
export function manageMethods(d: ManageDeps): Record<string, ManageHandler> {
  const str = (p: Json, k: string): string => {
    const v = p[k];
    if (typeof v !== 'string' || !v.trim()) {
      throw Object.assign(new Error(`${k} is required`), { code: -32602 });
    }
    return v.trim();
  };
  const gallery = createGalleryRegistries();
  const mcpOpts = (p: Json, out: (s: string) => void): McpCmdOptions => ({ cwd: typeof p.cwd === 'string' && p.cwd ? p.cwd : d.cwd(), st: PLAIN, out, err: out, ...(d.mcp?.() ?? {}) });
  const methods: Record<string, ManageHandler> = {
    '_localpilot/manage/info': async () => ({
      version: d.version,
      node: process.version,
      cli: process.argv[1] ?? '',
      configFile: CLI_SETTINGS_PATH,
      logFile: LOG_FILE,
      secretsFile: cliSecretsFile(),
      mcpUserFile: path.join(path.dirname(CLI_SETTINGS_PATH), 'mcp.json'),
      cwd: d.cwd(),
      managed: isManaged(getManagedPolicy()),
    }),

    '_localpilot/manage/dashboard': async (p) => {
      const days = typeof p.days === 'number' && p.days > 0 ? Math.min(365, p.days) : 30;
      if (!d.telemetry) {
        return { days, available: false };
      }
      const s = await d.telemetry.summary(days);
      const t = s.totals;
      return {
        days,
        available: true,
        runs: t.runs, done: t.done, stopped: t.stopped, failed: t.failed,
        modelCalls: t.modelCalls, modelErrors: t.modelErrors,
        promptTokens: t.promptTokens, completionTokens: t.completionTokens,
        costUsd: t.costUsd, unpricedCalls: t.unpricedCalls ?? 0,
        toolCalls: t.toolCalls, toolErrors: t.toolErrors, tokPerSec: t.tokPerSec, activeDays: t.activeDays,
        models: s.models.slice(0, 8).map((m) => ({ model: m.model, calls: m.calls, promptTokens: m.promptTokens, completionTokens: m.completionTokens, costUsd: m.costUsd ?? null, remote: !!m.remote })),
      };
    },

    '_localpilot/providers/list': async (p) => {
      reloadSettingsIfChanged();
      const list = configured();
      const probes = p.probe === false ? new Map() : new Map((await Promise.all(list.filter((x) => x.enabled !== false).map((x) => probeProvider(x, true)))).map((r) => [r.id, r]));
      const org = getManagedPolicy();
      return {
        providers: list.map((x) => {
          const k = keyStatus(x);
          const r = probes.get(x.id);
          return {
            id: x.id, name: x.displayName || x.id, type: x.type, baseUrl: x.baseUrl, enabled: x.enabled !== false, cloud: isCloudProvider(x),
            key: { source: k.source, ok: k.ok, env: k.env ?? null },
            managed: isManaged(org) && !!org.providers?.some((m) => m.id === x.id),
            probe: r ? { ok: r.ok, latencyMs: r.latencyMs, models: r.models.length, error: r.error ?? null } : null,
          };
        }),
      };
    },

    '_localpilot/providers/presets': async () => {
      const have = new Set(configured().map((x) => x.id));
      return { presets: PROVIDER_PRESETS.map((x) => ({ key: x.key, label: x.label, group: x.group, baseUrl: x.cfg.baseUrl, configured: have.has(x.cfg.id), keyUrl: x.keyUrl ?? null, needsKey: x.group === 'cloud' })) };
    },

    // A key given here is stored in the secret store (never returned); without one, a cloud preset is added keyless.
    '_localpilot/providers/add': async (p) => run((out) => addProvider(str(p, 'target'), { id: typeof p.id === 'string' && p.id ? p.id : undefined, key: typeof p.key === 'string' && p.key ? p.key : undefined, name: typeof p.name === 'string' && p.name ? p.name : undefined }, PLAIN, out)),
    '_localpilot/providers/test': async (p) => run((out) => testProviders(str(p, 'id'), PLAIN, out)),
    '_localpilot/providers/setKey': async (p) => {
      const id = str(p, 'id');
      if (p.remove === true) {
        return run((out) => setProviderKey(id, undefined, { removeKey: true }, PLAIN, out));
      }
      return run((out) => setProviderKey(id, str(p, 'key'), {}, PLAIN, out));
    },
    '_localpilot/providers/setEnabled': async (p) => run((out) => setProviderEnabled(str(p, 'id'), p.enabled === true, PLAIN, out)),
    '_localpilot/providers/remove': async (p) => run((out) => removeProvider(str(p, 'id'), PLAIN, out)),

    '_localpilot/models/list': async (p) => {
      reloadSettingsIfChanged();
      const models = await d.providers.listModels(p.refresh === true);
      const def = getConfig().defaultModel;
      return { defaultModel: def, models: models.map((m) => ({ id: m.id, name: m.name, providerId: m.providerId, remote: !!m.remote, contextWindow: m.contextWindow, sizeBytes: m.sizeBytes ?? null, isDefault: m.id === def })) };
    },
    '_localpilot/models/setDefault': async (p) => {
      const id = str(p, 'id');
      await vscode.workspace.getConfiguration('localpilot').update('defaultModel', id, vscode.ConfigurationTarget.Global);
      return { ok: true, message: `Default model: ${id}` };
    },
    // Starts the download and returns its job at once; `models/jobs` reports progress until it ends.
    '_localpilot/models/pull': async (p) => {
      if (!d.models) {
        throw Object.assign(new Error('Model downloads are not available here.'), { code: -32601 });
      }
      const target = (['ollama', 'docker', 'lmstudio'].includes(String(p.target)) ? p.target : 'ollama') as InstallTarget;
      const model = str(p, 'model');
      if (!isValidInstallRef(target, model)) {
        throw Object.assign(new Error(`Not a valid ${target === 'lmstudio' ? 'LM Studio' : target === 'docker' ? 'Docker Model Runner' : 'Ollama'} model name: ${model}`), { code: -32602 });
      }
      // The job is registered before pull() first awaits, so it is in allJobs right away (a running duplicate is reused).
      void d.models.pull(target, model, runtimeProvider(target)).catch(() => undefined);
      const job = d.models.allJobs.find((j) => j.kind === 'pull' && j.model === model);
      return { job: job ?? null };
    },
    // The model gallery: the Ollama library, Docker Hub's ai/ models and Hugging Face GGUF repositories.
    '_localpilot/models/gallery': async (p) => {
      const source = GALLERY_SOURCES.includes(p.source as GallerySource) ? (p.source as GallerySource) : 'ollama';
      const q = typeof p.q === 'string' ? p.q.slice(0, 100) : '';
      const capability = GALLERY_CAPABILITIES.has(String(p.capability)) ? (p.capability as RegistryCapability) : '';
      const sort = GALLERY_SORTS.has(String(p.sort)) ? (p.sort as RegistrySort) : 'popular';
      const page = Math.max(1, Math.min(50, Math.floor(Number(p.page) || 1)));
      try {
        const r = await gallery[source].search({ q, capability, sort, page });
        return { source, q, page, hasMore: r.hasMore, models: r.models.map((m) => ({ name: m.name, description: m.description, capabilities: m.capabilities, sizes: m.sizes, pulls: m.pulls ?? null, cloud: m.cloud, url: m.url })) };
      } catch (e) {
        return { source, q, page, hasMore: false, models: [], error: `Could not search ${source === 'huggingface' ? 'Hugging Face' : source === 'docker' ? 'Docker Hub' : 'the Ollama library'}: ${e instanceof Error ? e.message : String(e)}` };
      }
    },
    '_localpilot/models/galleryTags': async (p) => {
      const source = GALLERY_SOURCES.includes(p.source as GallerySource) ? (p.source as GallerySource) : 'ollama';
      const name = str(p, 'name');
      try {
        const r = await gallery[source].tags(name);
        return {
          source, name, description: r.description ?? null,
          tags: r.tags.map((t) => ({ tag: t.tag, model: t.model, sizeGb: t.sizeGb ?? null, context: t.context ?? null, isLatest: t.isLatest, installs: galleryInstalls(source, t) })),
        };
      } catch (e) {
        return { source, name, tags: [], error: e instanceof Error ? e.message : String(e) };
      }
    },
    '_localpilot/models/jobs': async () => ({ jobs: d.models?.allJobs ?? [] }),
    '_localpilot/models/cancel': async (p) => {
      d.models?.cancel(str(p, 'jobId'));
      return { ok: true };
    },
    '_localpilot/models/startOllama': async () => {
      if (!d.models) {
        throw Object.assign(new Error('Starting Ollama is not available here.'), { code: -32601 });
      }
      const job = await d.models.startOllama();
      return { ok: job.status === 'done', message: job.status === 'done' ? 'Ollama is running.' : job.error ?? job.detail };
    },

    '_localpilot/settings/get': async () => {
      reloadSettingsIfChanged();
      return settingsSnapshot();
    },
    '_localpilot/settings/set': async (p) => {
      const key = settingKey(str(p, 'key'));
      const check = MANAGED_SETTINGS[key];
      if (!check) {
        throw Object.assign(new Error(`${key} cannot be changed here; edit ${CLI_SETTINGS_PATH}`), { code: -32602 });
      }
      if (p.value !== null && p.value !== undefined && !check(p.value)) {
        throw Object.assign(new Error(`Invalid value for ${key}: ${JSON.stringify(p.value)}`), { code: -32602 });
      }
      const refused = policyRefusal(settingLocks(), key, p.value);
      if (refused) {
        throw Object.assign(new Error(refused), { code: -32602 });
      }
      // The same write as `/settings set`: ~/.localpilot/config.json (null removes the key). The write re-reads the
      // file first, so a change another window or a terminal run saved meanwhile is kept.
      await vscode.workspace.getConfiguration('localpilot').update(key, p.value ?? undefined, vscode.ConfigurationTarget.Global);
      return settingsSnapshot();
    },

    '_localpilot/mcp/list': async (p) => {
      const lines: string[] = [];
      await cmdMcp({ ...parseMcpArgs(['list', '--json']) }, mcpOpts(p, (s) => lines.push(s)));
      const json = lines.find((l) => l.trim().startsWith('{'));
      return json ? JSON.parse(json) : { servers: [], problems: [] };
    },
    '_localpilot/mcp/add': async (p) => {
      const name = str(p, 'name');
      const target = str(p, 'target');
      const argv = ['add', name, ...(p.scope === 'project' ? ['--scope', 'project'] : []), ...(/^https?:\/\//i.test(target) ? [target] : ['--', ...splitCommandLine(target)])];
      return run((out) => cmdMcp(parseMcpArgs(argv), mcpOpts(p, out)));
    },
    '_localpilot/mcp/remove': async (p) => run((out) => cmdMcp(parseMcpArgs(['remove', str(p, 'name'), ...(p.scope === 'project' ? ['--scope', 'project'] : [])]), mcpOpts(p, out))),
    '_localpilot/mcp/setEnabled': async (p) => run((out) => cmdMcp(parseMcpArgs([p.enabled === true ? 'enable' : 'disable', str(p, 'name')]), mcpOpts(p, out))),
    // Signs in to a remote server in the system browser (OAuth; tokens go to the secret store), as `localpilot mcp auth`.
    '_localpilot/mcp/auth': async (p) => {
      await secretStore();
      const log = vscode.window.createOutputChannel('LocalPilot MCP sign-in', { log: true });
      return run((out) => cmdMcp(parseMcpArgs(['auth', str(p, 'name')]), {
        ...mcpOpts(p, out),
        authenticate: async (name, cfg) => {
          const oauth = cliMcpOAuth((m) => log.info(m));
          try {
            const r = await signInMcpServer(name, cfg, oauth, log, d.version);
            return `${r.signedIn ? 'Signed in to' : 'Connected to'} "${name}": ${r.tools} tool${r.tools === 1 ? '' : 's'}`;
          } finally {
            oauth.dispose();
          }
        },
      }));
    },

    '_localpilot/secrets/list': async () => {
      const store = await secretStore();
      if (!store) {
        return { locked: true, error: cliSecretError() ?? 'the secret store could not be opened', file: cliSecretsFile(), secrets: [] };
      }
      const use = secretUse();
      const st = store.status();
      return {
        locked: false, file: st.file, cipher: st.cipher, unlockedBy: st.unlockedBy, count: st.count,
        secrets: store.list().map((m) => ({ name: m.name, usedBy: usedBy(m.name, use), source: m.source, updatedAt: m.updatedAt, lastUsedAt: m.lastUsedAt ?? null })),
      };
    },
    '_localpilot/secrets/set': async (p) => {
      const name = str(p, 'name');
      const value = typeof p.value === 'string' ? p.value.trim() : '';
      if (!NAME.test(name) || !value) {
        throw Object.assign(new Error('A name (letters, digits, . _ - :) and a value are required.'), { code: -32602 });
      }
      const store = await secretStore();
      if (!store) {
        throw new Error(cliSecretError() ?? 'the secret store could not be opened');
      }
      store.set(name, value, 'visualstudio');
      return { ok: true, message: `Stored ${name}. Reference it as \${secret:${name}}.` };
    },
    '_localpilot/secrets/delete': async (p) => {
      const name = str(p, 'name');
      const store = await secretStore();
      if (!store) {
        throw new Error(cliSecretError() ?? 'the secret store could not be opened');
      }
      const users = usedBy(name, secretUse());
      if (!store.delete(name)) {
        throw Object.assign(new Error(`No secret named "${name}"`), { code: -32602 });
      }
      return { ok: true, message: `Deleted ${name}.${users.length ? ` Still referenced by ${users.join(', ')}.` : ''}` };
    },

    '_localpilot/memory/list': async () => {
      const [files, notes] = await Promise.all([d.workspace?.instructionFiles().catch(() => []) ?? [], d.memory?.list().catch(() => []) ?? []]);
      return {
        enabled: getConfig().memoryEnabled,
        instructionFiles: files.map((f) => ({ label: f.label, scope: f.scope, path: f.file })),
        notes: notes.map((n) => ({ name: n.name, scope: n.scope, summary: n.summary, updatedAt: n.updatedAt, chars: n.chars, path: d.memory?.folder(n.scope) ? path.join(d.memory.folder(n.scope)!, `${n.name}.md`) : null })),
      };
    },
    '_localpilot/memory/delete': async (p) => {
      const ok = (await d.memory?.delete(str(p, 'name'), p.scope === 'global' ? 'global' : 'project')) ?? false;
      if (!ok) {
        throw Object.assign(new Error(`No memory note "${String(p.name)}"`), { code: -32602 });
      }
      return { ok: true };
    },
    // Creates or replaces a note (the user wrote it: never pruned as the agent's own).
    '_localpilot/memory/save': async (p) => {
      if (!d.memory) {
        throw Object.assign(new Error('Memory is not available here.'), { code: -32601 });
      }
      const name = str(p, 'name');
      const content = typeof p.content === 'string' ? p.content : '';
      if (!content.trim()) {
        throw Object.assign(new Error('A note needs some text.'), { code: -32602 });
      }
      const r = await d.memory.write(name, content, p.scope === 'global' ? 'global' : 'project', 'replace', 'user');
      return { ok: true, message: `Saved ${path.basename(r.path)}.`, path: r.path };
    },

    '_localpilot/skills/list': async () => {
      if (!d.skills) {
        return { available: false, skills: [], agents: [] };
      }
      reloadSettingsIfChanged();
      await d.skills.refresh();
      return {
        available: true,
        skills: d.skills.allSkills
          .map((x) => ({ name: x.name, description: x.description, source: x.source, disabled: !!x.disabled, alwaysEnabled: !!x.alwaysEnabled, path: x.path, removable: x.source !== 'builtin' && x.source !== 'managed' }))
          .sort((a, b) => Number(a.disabled) - Number(b.disabled) || a.name.localeCompare(b.name)),
        agents: d.skills.allAgents.map((a) => ({ name: a.name, description: a.description, source: a.source })).sort((a, b) => a.name.localeCompare(b.name)),
      };
    },
    // The same switch as VS Code's Skills page: `skills.disabled` in config.json; the skill stays on disk.
    '_localpilot/skills/setEnabled': async (p) => {
      const skills = d.skills;
      if (!skills) {
        throw Object.assign(new Error('Skills are not available here.'), { code: -32601 });
      }
      const skill = skills.getSkill(str(p, 'name'));
      if (!skill) {
        throw Object.assign(new Error(`Unknown skill "${String(p.name)}"`), { code: -32602 });
      }
      const enabled = p.enabled === true;
      if (!enabled && skill.alwaysEnabled) {
        return { ok: false, message: `"${skill.name}" is always on: your organization requires it.` };
      }
      reloadSettingsIfChanged();
      await setSkillEnabled(skill.name, enabled);
      await skills.refresh();
      return { ok: true, message: enabled ? `"${skill.name}" enabled.` : `"${skill.name}" disabled: the agent no longer sees it.` };
    },
    '_localpilot/skills/remove': async (p) => {
      const skills = d.skills;
      if (!skills) {
        throw Object.assign(new Error('Skills are not available here.'), { code: -32601 });
      }
      const skill = skills.getSkill(str(p, 'name'));
      if (!skill) {
        throw Object.assign(new Error(`Unknown skill "${String(p.name)}"`), { code: -32602 });
      }
      if (skill.source === 'managed' || skill.source === 'builtin') {
        return { ok: false, message: skill.source === 'managed' ? `"${skill.name}" is provided by your organization and cannot be deleted.` : 'Bundled skills cannot be deleted; disable them instead.' };
      }
      await fs.rm(skill.dir, { recursive: true, force: true });
      reloadSettingsIfChanged();
      await setSkillEnabled(skill.name, true);
      await skills.refresh();
      return { ok: true, message: `Deleted "${skill.name}" (${skill.dir}).` };
    },
  };
  return methods;
}

/**
 * Pure: a command line as an argv (double and single quotes group). A backslash escapes only a quote or a space
 * (`a\ b`, `\"`): anywhere else it is a Windows path separator (`C:\tools\server.js`, `\\host\share`), which the
 * Visual Studio settings page sends as typed.
 */
export function splitCommandLine(line: string): string[] {
  const out: string[] = [];
  let cur = '';
  let quote: string | undefined;
  let any = false;
  for (let i = 0; i < line.length; i++) {
    const c = line[i];
    if (c === '\\' && i + 1 < line.length && quote !== "'" && /["'\s]/.test(line[i + 1])) {
      cur += line[++i];
      any = true;
    } else if (quote) {
      if (c === quote) {
        quote = undefined;
      } else {
        cur += c;
      }
    } else if (c === '"' || c === "'") {
      quote = c;
      any = true;
    } else if (/\s/.test(c)) {
      if (any || cur) {
        out.push(cur);
      }
      cur = '';
      any = false;
    } else {
      cur += c;
      any = true;
    }
  }
  if (any || cur) {
    out.push(cur);
  }
  return out;
}
