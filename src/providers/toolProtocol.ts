import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';

/**
 * Models LocalPilot learned to give tools through the text protocol (tool calls written in the reply) instead of the
 * server's native tool calls: the server refused `tools`, or the model kept writing its calls as text. Kept in
 * `~/.localpilot/tool-protocol.json` by provider-qualified model id, so the next chat starts in the right protocol.
 * A provider's `modelOverrides.<model>.protocol` setting wins over what was learned.
 */
export interface LearnedProtocol {
  protocol: 'text';
  reason: string;
  at: number;
}

const file = () => process.env.LOCALPILOT_TOOL_PROTOCOL_FILE || path.join(os.homedir(), '.localpilot', 'tool-protocol.json');

let cache: { path: string; data: Record<string, LearnedProtocol> } | undefined;

function load(): Record<string, LearnedProtocol> {
  const p = file();
  if (cache?.path === p) {
    return cache.data;
  }
  let data: Record<string, LearnedProtocol> = {};
  try {
    const raw: unknown = JSON.parse(fs.readFileSync(p, 'utf8'));
    if (raw && typeof raw === 'object' && !Array.isArray(raw)) {
      data = Object.fromEntries(Object.entries(raw as Record<string, LearnedProtocol>).filter(([, v]) => v?.protocol === 'text'));
    }
  } catch {
    /* none learned yet */
  }
  cache = { path: p, data };
  return data;
}

function save(data: Record<string, LearnedProtocol>): void {
  const p = file();
  cache = { path: p, data };
  try {
    fs.mkdirSync(path.dirname(p), { recursive: true });
    fs.writeFileSync(p, `${JSON.stringify(data, null, 2)}\n`);
  } catch {
    /* kept for this process only */
  }
}

/** The learned protocol of a model (`provider/model`), if any. */
export function learnedProtocol(modelId: string): LearnedProtocol | undefined {
  return load()[modelId];
}

/** Remembers that `modelId` takes tools through the text protocol. */
export function learnTextProtocol(modelId: string, reason: string): void {
  const data = { ...load(), [modelId]: { protocol: 'text' as const, reason: reason.slice(0, 300), at: Date.now() } };
  save(data);
}

/** Forgets what was learned about a model (or every model). */
export function forgetProtocol(modelId?: string): void {
  if (!modelId) {
    save({});
    return;
  }
  const data = { ...load() };
  delete data[modelId];
  save(data);
}

/** Text-parsed calls, with no native call at all, after which a model is switched to the text protocol for good. */
export const TEXT_CALLS_TO_SWITCH = 4;

/**
 * Counts, per model, tool calls that arrived natively and ones parsed out of the reply text. A model with native
 * tools that keeps writing its calls as text ({@link TEXT_CALLS_TO_SWITCH} of them and not one native call) is better
 * served by the text protocol, whose prompt describes the format it is using anyway.
 */
export class ToolProtocolTracker {
  private readonly counts = new Map<string, { native: number; text: number }>();

  /** Records one step's calls; true when the model just crossed the threshold. */
  record(modelId: string, native: number, text: number): boolean {
    const c = this.counts.get(modelId) ?? { native: 0, text: 0 };
    const before = c.native === 0 && c.text >= TEXT_CALLS_TO_SWITCH;
    c.native += native;
    c.text += text;
    this.counts.set(modelId, c);
    return !before && c.native === 0 && c.text >= TEXT_CALLS_TO_SWITCH;
  }

  get(modelId: string): { native: number; text: number } {
    return this.counts.get(modelId) ?? { native: 0, text: 0 };
  }
}

/** Shared by every run: what one chat sees of a model applies to the next. */
export const toolProtocolTracker = new ToolProtocolTracker();
