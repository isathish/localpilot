// LocalPilot's management methods over the Agent Client Protocol, for editors that show a settings page (the Visual
// Studio extension). Every method calls the CLI's own code (`providers`, `secrets`, `mcp`, `/settings`, the model
// manager, telemetry, memory): nothing here re-implements what those commands do. Secret values are write-only: no
// method returns one.
import * as path from 'path';
import * as vscode from 'vscode';
import { getConfig } from '../config';
import { isCloudProvider, keyStatus } from '../providers/cloud';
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
import { getManagedPolicy, isManaged } from '../agent/managedPolicy';
import { addProvider, configured, removeProvider, setProviderEnabled, setProviderKey, Style, testProviders } from './providers';
import { cmdMcp, McpCmdOptions, parseMcpArgs } from './mcpCmd';
import { CLI_SETTINGS_PATH, LOG_FILE, savedSettings } from './vscodeShim';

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

/** The settings the panel may change (others stay in config.json / VS Code settings). */
export const MANAGED_SETTINGS: Record<string, (v: unknown) => boolean> = {
  defaultModel: (v) => typeof v === 'string',
  'approvals.terminal': (v) => ['always', 'safe', 'ask', 'never'].includes(String(v)),
  'approvals.write': (v) => ['always', 'ask', 'never'].includes(String(v)),
  'approvals.delete': (v) => ['always', 'ask', 'never'].includes(String(v)),
  'approvals.network': (v) => ['always', 'ask', 'never'].includes(String(v)),
  'approvals.mcp': (v) => ['always', 'ask', 'never'].includes(String(v)),
  'approvals.dangerousAlwaysAsk': (v) => typeof v === 'boolean',
  maxIterations: (v) => typeof v === 'number' && Number.isInteger(v) && v >= 1 && v <= 1000,
  memoryEnabled: (v) => typeof v === 'boolean',
  'telemetry.enabled': (v) => typeof v === 'boolean',
};

/** The settings the panel shows, as the CLI reads them (VS Code settings < config.json; editor flags excluded). */
function settingsSnapshot(): Json {
  const cfg = getConfig();
  // `--acp` overrides approvals for its own run (every action asks the editor); the page shows what is saved.
  const files = savedSettings();
  const saved = (key: string, fallback: unknown) => files[key] ?? fallback;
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
    maxIterations: saved('maxIterations', 40),
    memoryEnabled: saved('memoryEnabled', cfg.memoryEnabled) !== false,
    telemetryEnabled: saved('telemetry.enabled', true),
    configFile: CLI_SETTINGS_PATH,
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
      void d.models.pull(target, model).catch(() => undefined);
      const job = d.models.allJobs.find((j) => j.kind === 'pull' && j.model === model);
      return { job: job ?? null };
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

    '_localpilot/settings/get': async () => settingsSnapshot(),
    '_localpilot/settings/set': async (p) => {
      const key = str(p, 'key');
      const check = MANAGED_SETTINGS[key];
      if (!check) {
        throw Object.assign(new Error(`${key} cannot be changed here; edit ${CLI_SETTINGS_PATH}`), { code: -32602 });
      }
      if (p.value !== null && p.value !== undefined && !check(p.value)) {
        throw Object.assign(new Error(`Invalid value for ${key}: ${JSON.stringify(p.value)}`), { code: -32602 });
      }
      // The same write as `/settings set`: ~/.localpilot/config.json (null removes the key).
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
  };
  return methods;
}

/** Pure: a command line as an argv (double and single quotes group, backslash escapes). */
export function splitCommandLine(line: string): string[] {
  const out: string[] = [];
  let cur = '';
  let quote: string | undefined;
  let any = false;
  for (let i = 0; i < line.length; i++) {
    const c = line[i];
    if (c === '\\' && i + 1 < line.length && quote !== "'") {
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
