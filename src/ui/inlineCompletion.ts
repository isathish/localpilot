import * as vscode from 'vscode';
import { Telemetry } from '../telemetry/telemetry';
import { getConfig } from '../config';
import { ProviderRegistry } from '../providers/registry';
import { meteredComplete } from '../providers/metered';
import { effectiveContextWindow } from '../context/contextManager';

const CACHE_TTL_MS = 5 * 60_000;
const CACHE_MAX = 200;

/**
 * Ghost-text completions powered by a local FIM-capable model (qwen2.5-coder, codestral, starcoder2,
 * deepseek-coder…). Uses Ollama's native `suffix` support or the OpenAI `/completions` endpoint; falls
 * back to a prompt-templated FIM when the server has no suffix support.
 *
 * Only one request is ever in flight: a new keystroke cancels the pending debounce *and* aborts the
 * request the previous keystroke started, so a slow local model never queues up work for cursor
 * positions that no longer exist.
 */
export class InlineCompletionProvider implements vscode.InlineCompletionItemProvider, vscode.Disposable {
  private generation = 0;
  private debounceTimer: ReturnType<typeof setTimeout> | undefined;
  /** Settles the pending debounce early, so a superseded call returns instead of hanging. */
  private wake?: () => void;
  private inflight: AbortController | undefined;
  private readonly cache = new Map<string, { text: string; at: number }>();
  /** Last seen length per document, to recognise deletions (backspace, cut) which should not trigger. */
  private readonly lastLength = new Map<string, number>();

  /** Local-only completion metrics (requested / shown / accepted) for the dashboard. */
  telemetry?: Pick<Telemetry, 'record'>;
  /** Command id run when a completion is accepted (registered by the extension). */
  static readonly ACCEPTED_COMMAND = 'localpilot.completionAccepted';

  constructor(private readonly providers: ProviderRegistry, private readonly log: vscode.LogOutputChannel) {}

  /** Called by the accepted-command with the model and language the item was produced with. */
  accepted(model?: string, language?: string): void {
    this.telemetry?.record({ type: 'completion', action: 'accepted', model, language });
  }

  dispose(): void {
    clearTimeout(this.debounceTimer);
    this.wake?.();
    this.inflight?.abort();
    this.cache.clear();
    this.lastLength.clear();
  }

  async provideInlineCompletionItems(
    document: vscode.TextDocument,
    position: vscode.Position,
    context: vscode.InlineCompletionContext,
    token: vscode.CancellationToken
  ): Promise<vscode.InlineCompletionItem[] | undefined> {
    const cfg = getConfig().inlineCompletion;
    if (!cfg.enabled || document.uri.scheme === 'output') {
      return;
    }
    const docKey = document.uri.toString();
    const length = document.getText().length;
    const shrank = (this.lastLength.get(docKey) ?? length) > length;
    this.lastLength.set(docKey, length);

    const line = document.lineAt(position.line).text;
    const linePrefix = line.slice(0, position.character);
    const lineSuffix = line.slice(position.character);
    if (context.triggerKind === vscode.InlineCompletionTriggerKind.Automatic && !shouldTrigger(linePrefix, lineSuffix, shrank)) {
      return;
    }

    // Supersede whatever the previous keystroke started, then debounce.
    const gen = ++this.generation;
    clearTimeout(this.debounceTimer);
    this.wake?.();
    this.inflight?.abort();
    this.inflight = undefined;
    await new Promise<void>((resolve) => {
      const sub = token.onCancellationRequested(() => wake());
      const wake = () => {
        sub.dispose();
        if (this.wake === wake) {
          clearTimeout(this.debounceTimer);
          this.wake = undefined;
        }
        resolve();
      };
      this.wake = wake;
      this.debounceTimer = setTimeout(wake, cfg.debounceMs);
    });
    if (token.isCancellationRequested || gen !== this.generation) {
      return;
    }

    const prefixRange = new vscode.Range(new vscode.Position(Math.max(0, position.line - 120), 0), position);
    const prefix = document.getText(prefixRange);
    const suffix = document.getText(suffixRange(document, position));
    const key = `${docKey}:${document.languageId}:${prefix.slice(-600)}|${suffix.slice(0, 300)}`;
    let completion = this.cached(key);
    const language = document.languageId;
    let modelId: string | undefined;
    const requestedAt = Date.now();
    const fromCache = completion !== undefined;
    this.telemetry?.record({ type: 'completion', action: 'requested', language });

    if (completion === undefined) {
      const abort = new AbortController();
      this.inflight = abort;
      const sub = token.onCancellationRequested(() => abort.abort());
      try {
        // A newer keystroke aborts this request (it supersedes it), so an aborted signal is also a stale generation.
        completion = await completeFim(this.providers, {
          file: vscode.workspace.asRelativePath(document.uri),
          language,
          prefix,
          suffix,
          lineSuffix,
          signal: abort.signal,
          onModel: (id) => (modelId = id),
        });
        if (completion === undefined || gen !== this.generation) {
          return;
        }
        this.remember(key, completion);
      } catch (e) {
        if (!abort.signal.aborted && !token.isCancellationRequested) {
          this.log.debug(`inline completion failed: ${String(e)}`);
          this.telemetry?.record({ type: 'completion', action: 'error', model: modelId, language, durationMs: Date.now() - requestedAt });
        }
        return;
      } finally {
        sub.dispose();
        if (this.inflight === abort) {
          this.inflight = undefined;
        }
      }
    }
    if (!completion || token.isCancellationRequested || gen !== this.generation) {
      if (!completion && !token.isCancellationRequested && gen === this.generation) {
        this.telemetry?.record({ type: 'completion', action: 'empty', model: modelId, language, durationMs: Date.now() - requestedAt });
      }
      return;
    }
    this.telemetry?.record({ type: 'completion', action: fromCache ? 'cached' : 'shown', model: modelId, language, durationMs: Date.now() - requestedAt });
    const item = new vscode.InlineCompletionItem(completion, new vscode.Range(position, position));
    item.command = { command: InlineCompletionProvider.ACCEPTED_COMMAND, title: 'LocalPilot completion accepted', arguments: [modelId, language] };
    return [item];
  }

  private cached(key: string): string | undefined {
    const hit = this.cache.get(key);
    if (!hit) {
      return undefined;
    }
    if (Date.now() - hit.at > CACHE_TTL_MS) {
      this.cache.delete(key);
      return undefined;
    }
    // Refresh recency so the LRU eviction below keeps hot entries.
    this.cache.delete(key);
    this.cache.set(key, hit);
    return hit.text;
  }

  private remember(key: string, text: string): void {
    this.cache.set(key, { text, at: Date.now() });
    while (this.cache.size > CACHE_MAX) {
      const oldest = this.cache.keys().next();
      if (oldest.done) {
        break;
      }
      this.cache.delete(oldest.value);
    }
  }
}

/** One fill-in-the-middle request: the code around the cursor in, the text to insert out. */
export interface FimRequest {
  /** The file's workspace-relative path (shown to the model in a header comment). */
  file: string;
  language: string;
  /** The text before the cursor (the caller keeps it to a window of lines). */
  prefix: string;
  /** The text after the cursor. */
  suffix: string;
  /** The rest of the cursor's line: a mid-line completion is one line and must not repeat it. */
  lineSuffix: string;
  signal?: AbortSignal;
  /**
   * The user asked for this one completion (a command, not a pause in typing), so it may go to the cloud model routing
   * picks. Ghost text asks on every pause in typing: it goes to a cloud model only when one is chosen for it explicitly.
   */
  explicit?: boolean;
  /** Told the model's id as soon as routing picks it. */
  onModel?: (id: string) => void;
}

/**
 * Asks the completion model (routing: the configured completion model, else the smallest FIM-capable model that fits
 * this machine) to fill in the middle, and post-processes the answer for insertion at the cursor. Undefined when the
 * request is skipped (aborted, or a cloud model ghost text may not use). Shared by VS Code's ghost text and the editors
 * that ask the CLI over ACP (`_localpilot/complete`: Visual Studio's Complete Here).
 */
export async function completeFim(providers: ProviderRegistry, req: FimRequest): Promise<string | undefined> {
  const cfg = getConfig().inlineCompletion;
  const { provider, model, fallback } = await providers.route({ role: 'completion' });
  req.onModel?.(model.id);
  if (req.signal?.aborted || (!req.explicit && model.remote && (fallback || !cfg.model))) {
    return undefined;
  }
  const header = `// File: ${req.file} (${req.language})\n`;
  // Metered as `completion` (a completion belongs to no chat).
  const raw = await meteredComplete(provider, {
    model: model.modelId,
    prompt: header + req.prefix,
    suffix: req.suffix,
    // Mid-line requests only ever show one line, so do not pay for more.
    maxTokens: req.lineSuffix.trim() ? Math.min(cfg.maxTokens, 48) : cfg.maxTokens,
    temperature: 0.1,
    stop: ['\n\n\n', '<|endoftext|>', '<|fim_pad|>', '<|file_sep|>', '</s>'],
    keepAlive: getConfig().keepAlive || undefined,
    // Same window (num_ctx) as chat and prewarm, so switching between chat and completions never reloads the model.
    contextWindow: effectiveContextWindow(model, getConfig().contextWindow),
    signal: req.signal,
  }, { purpose: 'completion', model, owner: null });
  return postProcess(raw, req.lineSuffix);
}

/**
 * Cheap pre-flight for automatic triggers. Every request costs a model round-trip on the user's own machine,
 * so positions where a completion is almost never accepted are skipped outright.
 */
export function shouldTrigger(linePrefix: string, lineSuffix: string, deleting: boolean): boolean {
  if (deleting) {
    return false;
  }
  // Cursor inside an identifier ("fo|o") — the model would just repeat the rest of the word.
  if (/\w$/.test(linePrefix) && /^\w/.test(lineSuffix)) {
    return false;
  }
  return true;
}

/** Text after the cursor sent as the FIM suffix: up to 40 lines, ending at the end of the last one (not its start). */
export function suffixRange(document: vscode.TextDocument, position: vscode.Position): vscode.Range {
  const endLine = Math.min(document.lineCount - 1, position.line + 40);
  return new vscode.Range(position, document.lineAt(endLine).range.end);
}

/** Indexes of closing brackets and quotes in `t` that pair an opener earlier in `t`. */
function matchedClosers(t: string): number[] {
  const pairs: Record<string, string> = { ')': '(', ']': '[', '}': '{' };
  const stack: string[] = [];
  const out: number[] = [];
  let quote: string | undefined;
  for (let i = 0; i < t.length; i++) {
    const c = t[i];
    if (c === '\\') {
      i++;
    } else if (quote) {
      if (c === quote) {
        out.push(i);
        quote = undefined;
      }
    } else if (c === '"' || c === "'" || c === '`') {
      quote = c;
    } else if (c === '(' || c === '[' || c === '{') {
      stack.push(c);
    } else if (pairs[c] && stack[stack.length - 1] === pairs[c]) {
      stack.pop();
      out.push(i);
    }
  }
  return out;
}

export function postProcess(text: string, lineSuffix: string): string {
  let t = text.replace(/\r/g, '');
  // Strip FIM sentinel tokens some servers echo back.
  t = t.replace(/<\|(?:fim_(?:prefix|suffix|middle|pad)|endoftext|file_sep|repo_name)\|>/g, '').replace(/<(?:PRE|SUF|MID|EOT)>/g, '');
  const after = lineSuffix.trim();
  if (after) {
    // Mid-line: ghost text is a single line, and must not repeat what already follows the cursor —
    // either verbatim ("foo(|)" → "bar)") or as an overlapping tail ("foo(|)" → "bar(x))").
    // A closer that pairs an opener inside the completion ("getValue()") is part of it, never a repeat.
    t = t.split('\n')[0];
    const matched = matchedClosers(t);
    const free = (from: number, to: number) => !matched.some((i) => i >= from && i < to);
    let overlap = 0;
    for (let k = Math.min(t.length, after.length); k > 0; k--) {
      if (t.endsWith(after.slice(0, k)) && free(t.length - k, t.length)) {
        overlap = k;
        break;
      }
    }
    if (overlap) {
      t = t.slice(0, t.length - overlap);
    } else {
      const idx = t.indexOf(after);
      if (idx >= 0 && free(idx, t.length)) {
        t = t.slice(0, idx);
      }
    }
  }
  // Cap at a reasonable number of lines for ghost text.
  const lines = t.split('\n');
  if (lines.length > 12) {
    t = lines.slice(0, 12).join('\n');
  }
  return t.replace(/\s+$/, '');
}
