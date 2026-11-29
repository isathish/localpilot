import { ChatMessage, ToolDefinition } from '../types';

/**
 * Fast heuristic tokenizer. Local models use different BPE vocabularies, so an exact count is impossible without the
 * model's tokenizer, and this estimate can be off by a third or more either way (code tokenizes denser than prose).
 * ContextManager scales it by what the server reports (TokenCalibration) once the model has answered a request.
 */
export function estimateTokens(text: string): number {
  if (!text) {
    return 0;
  }
  // Code and non-Latin text tokenize denser than prose; blend char- and word-based estimates.
  // Counted in one pass without allocating word/symbol arrays: this runs over the whole history on every agent step.
  const chars = text.length;
  let words = 0;
  let symbols = 0;
  let inWord = false;
  for (let i = 0; i < chars; i++) {
    const c = text.charCodeAt(i);
    const ws = c === 32 || (c >= 9 && c <= 13) || c === 160;
    if (ws) {
      inWord = false;
    } else {
      if (!inWord) {
        words++;
        inWord = true;
      }
      if (SYMBOL[c]) {
        symbols++;
      }
    }
  }
  return Math.ceil(chars / 3.6 + words * 0.15 + symbols * 0.3);
}
const SYMBOL: Record<number, 1> = {};
for (const ch of '{}()[];:,.<>=+-*/\\|&^%$#@!~`"\'?') {
  SYMBOL[ch.charCodeAt(0)] = 1;
}

/** How a provider bills an image: Anthropic by pixel area, OpenAI by 512-px tiles, anything else a fixed block. */
export type ImageTokenKind = 'anthropic' | 'openai' | 'default';
/** Tokens assumed for an image whose size or provider is unknown (local vision models use roughly this many). */
export const DEFAULT_IMAGE_TOKENS = 768;
const IMAGE_KINDS: ImageTokenKind[] = ['default', 'anthropic', 'openai'];

/** Width and height from the first bytes of a base64 PNG, GIF, WebP or JPEG (undefined when not recognised). */
export function base64ImageSize(data: string): { width: number; height: number } | undefined {
  const b64 = data.startsWith('data:') ? data.slice(data.indexOf(',') + 1) : data;
  let b: Buffer;
  try {
    // JPEG frames can sit behind large EXIF blocks: look at up to 64 KB.
    b = Buffer.from(b64.slice(0, 87_384), 'base64');
  } catch {
    return undefined;
  }
  const u16be = (i: number) => (b[i] << 8) | b[i + 1];
  const u16le = (i: number) => b[i] | (b[i + 1] << 8);
  if (b.length >= 24 && b[0] === 0x89 && b.toString('latin1', 1, 4) === 'PNG') {
    return { width: b.readUInt32BE(16), height: b.readUInt32BE(20) };
  }
  if (b.length >= 10 && /^GIF8[79]a$/.test(b.toString('latin1', 0, 6))) {
    return { width: u16le(6), height: u16le(8) };
  }
  if (b.length >= 30 && b.toString('latin1', 0, 4) === 'RIFF' && b.toString('latin1', 8, 12) === 'WEBP') {
    const chunk = b.toString('latin1', 12, 16);
    if (chunk === 'VP8X') {
      return { width: 1 + (b[24] | (b[25] << 8) | (b[26] << 16)), height: 1 + (b[27] | (b[28] << 8) | (b[29] << 16)) };
    }
    if (chunk === 'VP8 ') {
      return { width: u16le(26) & 0x3fff, height: u16le(28) & 0x3fff };
    }
    return undefined;
  }
  if (b.length >= 4 && b[0] === 0xff && b[1] === 0xd8) {
    let i = 2;
    while (i + 9 < b.length && b[i] === 0xff) {
      const marker = b[i + 1];
      if (marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc) {
        return { width: u16be(i + 7), height: u16be(i + 5) };
      }
      i += 2 + u16be(i + 2);
    }
  }
  return undefined;
}

/**
 * Tokens an image costs, by provider and size: Anthropic ≈ width × height / 750 after scaling the long side to at
 * most 1568 px (so at most ~1,600); OpenAI 85 + 170 per 512-px tile after fitting 2048 px and a 768-px short side;
 * otherwise (or when the size cannot be read) a fixed 768.
 */
export function estimateImageTokens(data: string | undefined, kind: ImageTokenKind = 'default', size?: { width: number; height: number }): number {
  const dims = size ?? (data && kind !== 'default' ? base64ImageSize(data) : undefined);
  if (kind === 'default' || !dims || dims.width <= 0 || dims.height <= 0) {
    return DEFAULT_IMAGE_TOKENS;
  }
  let { width: w, height: h } = dims;
  if (kind === 'anthropic') {
    const f = Math.min(1, 1568 / Math.max(w, h));
    w *= f;
    h *= f;
    return Math.max(1, Math.min(1600, Math.ceil((w * h) / 750)));
  }
  const fit = Math.min(1, 2048 / Math.max(w, h));
  w *= fit;
  h *= fit;
  const short = Math.min(1, 768 / Math.min(w, h));
  w *= short;
  h *= short;
  return 85 + 170 * Math.ceil(w / 512) * Math.ceil(h / 512);
}

/** Per-message counts are memoised: messages never change once in the history (pruning replaces them). */
const messageTokens = new WeakMap<ChatMessage, { key: number; n: number }>();

export function estimateMessageTokens(m: ChatMessage, images: ImageTokenKind = 'default'): number {
  const tc = m.meta?.turnContext;
  const key = (m.content.length * 31 + (m.toolCalls?.length ?? 0) * 7 + (m.images?.length ?? 0) + (tc?.length ?? 0) * 131) * 3 + IMAGE_KINDS.indexOf(images);
  const hit = messageTokens.get(m);
  if (hit && hit.key === key) {
    return hit.n;
  }
  let n = 4; // role / separators
  n += estimateTokens(m.content);
  // The turn context stored with a user message is sent in front of it on every request.
  if (tc) {
    n += estimateTokens(tc) + 1;
  }
  if (m.toolCalls) {
    for (const c of m.toolCalls) {
      n += estimateTokens(c.name) + estimateTokens(c.arguments) + 8;
    }
  }
  for (const img of m.images ?? []) {
    n += estimateImageTokens(img, images);
  }
  messageTokens.set(m, { key, n });
  return n;
}

export function estimateMessagesTokens(messages: readonly ChatMessage[], images: ImageTokenKind = 'default'): number {
  return messages.reduce((acc, m) => acc + estimateMessageTokens(m, images), 0);
}

export function estimateToolsTokens(tools: readonly ToolDefinition[]): number {
  return tools.reduce((acc, t) => acc + estimateTokens(JSON.stringify(t)) + 6, 0);
}
