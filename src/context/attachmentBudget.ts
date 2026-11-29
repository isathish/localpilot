// One budget for everything attached to a message (no vscode, so smoke tests can load it).

/** Share of the context window all attachments of one message may take together. */
export const ATTACHMENT_SHARE = 0.4;

export interface TrimmedAttachment {
  /** The `path="…"` of the block, or its tag name. */
  label: string;
  from: number;
  to: number;
}

/** The attachment budget in characters for a window (tokens): ~40% of it at ~4 characters per token. */
export function attachmentBudgetChars(windowTokens: number): number {
  return Math.max(8000, Math.floor((Number.isFinite(windowTokens) && windowTokens > 0 ? windowTokens : 32768) * ATTACHMENT_SHARE * 4));
}

function labelOf(block: string): string {
  const path = /^<[a-z_]+ [^>]*?path="([^"]*)"/.exec(block)?.[1];
  return path ? path.replace(/&quot;/g, '"') : (/^<([a-z_]+)/.exec(block)?.[1] ?? 'attachment');
}

/** `block` cut to about `max` characters: its opening tag, the start of its body, a note, and its closing tag. */
function trimBlock(block: string, max: number): string {
  const open = block.indexOf('\n');
  const close = block.lastIndexOf('\n</');
  const head = open > 0 && open < 500 ? block.slice(0, open + 1) : '';
  const tail = close > open && open > 0 ? block.slice(close) : '';
  const body = block.slice(head.length, block.length - tail.length);
  const note = `\n… [attachment trimmed to fit the context window: ${Math.max(0, max).toLocaleString()} of ${block.length.toLocaleString()} characters kept; read the rest with read_file]`;
  const room = Math.max(0, max - head.length - tail.length - note.length);
  return `${head}${body.slice(0, room)}${note}${tail}`;
}

/**
 * Caps the attachments of one message together at `maxChars`. When they are larger, the largest are trimmed first,
 * down to a common size (small ones stay whole), each with a note the model sees; `trimmed` lists them for the user.
 */
export function budgetAttachments(blocks: readonly (string | undefined)[], maxChars: number): { blocks: (string | undefined)[]; trimmed: TrimmedAttachment[] } {
  const sizes = blocks.map((b) => b?.length ?? 0);
  const total = sizes.reduce((a, n) => a + n, 0);
  if (total <= maxChars) {
    return { blocks: [...blocks], trimmed: [] };
  }
  // The largest common cap c with sum(min(size, c)) <= maxChars.
  const sorted = [...sizes].filter((n) => n > 0).sort((a, b) => a - b);
  let left = maxChars;
  let cap = 0;
  for (let i = 0; i < sorted.length; i++) {
    const even = Math.floor(left / (sorted.length - i));
    if (sorted[i] > even) {
      cap = even;
      break;
    }
    left -= sorted[i];
    cap = sorted[i];
  }
  const trimmed: TrimmedAttachment[] = [];
  const out = blocks.map((b) => {
    if (!b || b.length <= cap) {
      return b;
    }
    const t = trimBlock(b, cap);
    trimmed.push({ label: labelOf(b), from: b.length, to: t.length });
    return t;
  });
  return { blocks: out, trimmed };
}

/** The line for the user (toast / CLI note) about trimmed attachments. */
export function trimmedNotice(trimmed: readonly TrimmedAttachment[], windowTokens: number): string {
  const k = (n: number) => (n >= 1000 ? `${Math.round(n / 1000)}k` : String(n));
  return `Attachments trimmed to fit ${Math.round(ATTACHMENT_SHARE * 100)}% of the ${k(windowTokens)}-token context window: ${trimmed.map((t) => `${t.label} (${k(t.from)} → ${k(t.to)} chars)`).join(', ')}. The agent can read the rest with read_file.`;
}
