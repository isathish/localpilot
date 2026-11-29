/**
 * Keeps text-protocol tool calls out of the streamed answer. Models without native tool calling (and small models that
 * have it but print the call anyway) write ```` ```tool_call ```` fences, `<tool_call>` tags or a bare
 * `{"name": …, "arguments": …}` object into their reply. Streamed as is, the JSON flashes up in the chat and the
 * terminal before the turn ends. This filter holds such a block back while it streams — until the fence, tag or object
 * closes — and drops it when it is a tool call; anything else (ordinary code fences, JSON that is not a call) is
 * released unchanged. Ordinary code fences stream as soon as their first line shows they are not a call.
 */
const OPEN_TAG = '<tool_call>';
const CLOSE_TAG = '</tool_call>';
const RESPONSE_TAG = '<tool_response>';
const RESPONSE_CLOSE = '</tool_response>';
const FENCE = '```';
/** `{"name":` as it may be cut off mid-stream. */
const NAME_PREFIX = /^\{\s*(?:"(?:n(?:a(?:m(?:e(?:"\s*)?)?)?)?)?)?$/;
const NAME_HEAD = /^\{\s*"name"\s*:/;

/** True when a held block's JSON body reads as a tool call: a `name` and its arguments. */
export function looksLikeToolCallJson(body: string): boolean {
  const b = body.trim();
  return b.startsWith('{') && /"name"\s*:/.test(b) && /"(arguments|parameters|args)"\s*:/.test(b);
}

type Mode = 'pass' | 'code' | 'fence' | 'tag' | 'response' | 'bare';

export class ToolCallStreamFilter {
  private buf = '';
  private mode: Mode = 'pass';
  /** The text released so far ends a line (or nothing was released): a `{` here starts a line. */
  private lineStart = true;
  /** Something was held back and dropped as a tool call. */
  dropped = false;

  push(delta: string): string {
    if (!delta) {
      return '';
    }
    this.buf += delta;
    return this.drain(false);
  }

  /** The rest at the end of the reply: an unfinished tool-call block is dropped, anything else released. */
  flush(): string {
    return this.drain(true);
  }

  private release(text: string): string {
    if (text) {
      this.lineStart = text.endsWith('\n');
    }
    return text;
  }

  private drain(final: boolean): string {
    let out = '';
    for (let guard = 0; guard < 10_000 && this.buf; guard++) {
      if (this.mode === 'code') {
        // Inside an ordinary code block: everything streams until its closing fence.
        const end = this.buf.indexOf(FENCE);
        if (end < 0) {
          const hold = final ? 0 : trailingPrefix(this.buf, [FENCE]);
          out += this.release(this.buf.slice(0, this.buf.length - hold));
          this.buf = this.buf.slice(this.buf.length - hold);
          break;
        }
        out += this.release(this.buf.slice(0, end + FENCE.length));
        this.buf = this.buf.slice(end + FENCE.length);
        this.mode = 'pass';
        continue;
      }
      if (this.mode === 'fence' || this.mode === 'tag' || this.mode === 'response') {
        const close = this.mode === 'fence' ? FENCE : this.mode === 'tag' ? CLOSE_TAG : RESPONSE_CLOSE;
        const openLen = this.mode === 'fence' ? FENCE.length : this.mode === 'tag' ? OPEN_TAG.length : RESPONSE_TAG.length;
        const end = this.buf.indexOf(close, openLen);
        if (end < 0) {
          if (final) {
            // Cut off inside a call: protocol junk, never prose.
            this.dropped = true;
            this.buf = '';
          }
          break;
        }
        const block = this.buf.slice(0, end + close.length);
        this.buf = this.buf.slice(end + close.length);
        const body = this.mode === 'fence' ? block.slice(FENCE.length, -FENCE.length).replace(/^[^\n]*\n/, '') : block.slice(openLen, -close.length);
        const isCall = this.mode === 'response' || this.mode === 'tag' || /^```tool_call\b/.test(block) || looksLikeToolCallJson(body);
        this.mode = 'pass';
        if (isCall) {
          this.dropped = true;
          this.skipNewline();
        } else {
          out += this.release(block);
        }
        continue;
      }
      if (this.mode === 'bare') {
        const end = balancedEnd(this.buf);
        if (end < 0) {
          if (final) {
            this.dropped = true;
            this.buf = '';
          }
          break;
        }
        const obj = this.buf.slice(0, end);
        this.buf = this.buf.slice(end);
        this.mode = 'pass';
        if (looksLikeToolCallJson(obj)) {
          this.dropped = true;
          this.skipNewline();
        } else {
          out += this.release(obj);
        }
        continue;
      }
      // pass: find the next place a call could start.
      if (this.skipNext) {
        this.skipNext = false;
        if (this.buf.startsWith('\n')) {
          this.buf = this.buf.slice(1);
          continue;
        }
      }
      const fence = this.buf.indexOf(FENCE);
      const tag = this.buf.indexOf(OPEN_TAG);
      const resp = this.buf.indexOf(RESPONSE_TAG);
      const brace = lineBrace(this.buf, this.lineStart);
      const hits = [fence, tag, resp, brace].filter((i) => i >= 0);
      if (!hits.length) {
        const hold = final ? 0 : Math.max(trailingPrefix(this.buf, [FENCE, OPEN_TAG, RESPONSE_TAG]), trailingIndent(this.buf, this.lineStart));
        out += this.release(this.buf.slice(0, this.buf.length - hold));
        this.buf = this.buf.slice(this.buf.length - hold);
        break;
      }
      const at = Math.min(...hits);
      out += this.release(this.buf.slice(0, at));
      this.buf = this.buf.slice(at);
      if (at === tag) {
        this.mode = 'tag';
        continue;
      }
      if (at === resp) {
        this.mode = 'response';
        continue;
      }
      if (at === fence) {
        const nl = this.buf.indexOf('\n');
        if (nl < 0) {
          if (final || this.buf.length > 64) {
            this.mode = this.buf.length > 64 ? 'code' : 'pass';
            if (final) {
              out += this.release(this.buf);
              this.buf = '';
            } else {
              out += this.release(FENCE);
              this.buf = this.buf.slice(FENCE.length);
            }
            continue;
          }
          break; // the info string is still streaming
        }
        const info = this.buf.slice(FENCE.length, nl).trim().toLowerCase();
        if (info === 'tool_call') {
          this.mode = 'fence';
          continue;
        }
        if (info === '' || info === 'json') {
          const body = this.buf.slice(nl + 1).replace(/^\s+/, '');
          if (!body || (body.startsWith('{') && NAME_PREFIX.test(body) && !NAME_HEAD.test(body))) {
            if (final) {
              out += this.release(this.buf);
              this.buf = '';
            }
            break; // cannot tell yet
          }
          if (NAME_HEAD.test(body)) {
            this.mode = 'fence';
            continue;
          }
        }
        // An ordinary code block: stream it.
        out += this.release(this.buf.slice(0, nl + 1));
        this.buf = this.buf.slice(nl + 1);
        this.mode = 'code';
        continue;
      }
      // A `{` at the start of a line (the buffer now starts with it).
      const lead = this.buf;
      if (NAME_HEAD.test(lead)) {
        this.mode = 'bare';
        continue;
      }
      if (NAME_PREFIX.test(lead) && !final) {
        break; // `{"na` so far
      }
      out += this.release('{');
      this.buf = this.buf.slice(1);
    }
    return out;
  }

  /** Drops the newline right after a removed block, so no blank line is left where the call was. */
  private skipNewline(): void {
    this.skipNext = this.lineStart;
  }
  private skipNext = false;
}

/** Length of the longest suffix of `s` that is a proper prefix of one of `markers`. */
function trailingPrefix(s: string, markers: string[]): number {
  const max = Math.min(s.length, Math.max(...markers.map((m) => m.length - 1)));
  for (let n = max; n > 0; n--) {
    const tail = s.slice(-n);
    if (markers.some((m) => m.startsWith(tail))) {
      return n;
    }
  }
  return 0;
}

/** Holds trailing indentation at a line start, so a `{` arriving next is still seen at the start of its line. */
function trailingIndent(s: string, lineStart: boolean): number {
  const ws = /[ \t]*$/.exec(s)![0].length;
  const before = s.length - ws;
  if (before === 0) {
    return lineStart ? ws : 0;
  }
  return s[before - 1] === '\n' ? ws : 0;
}

/** Index of a `{` that starts a line (after optional indentation), or -1. */
function lineBrace(s: string, lineStart: boolean): number {
  const re = /(^|\n)[ \t]*\{/g;
  let m: RegExpExecArray | null;
  while ((m = re.exec(s))) {
    if (m.index === 0 && m[1] === '' && !lineStart) {
      continue;
    }
    return m.index + m[0].length - 1;
  }
  return -1;
}

/** End (exclusive) of the balanced JSON object at the start of `s` (string-aware), or -1 while it is still open. */
function balancedEnd(s: string): number {
  let depth = 0;
  let inStr = false;
  for (let i = 0; i < s.length; i++) {
    const ch = s[i];
    if (inStr) {
      if (ch === '\\') {
        i++;
      } else if (ch === '"') {
        inStr = false;
      }
    } else if (ch === '"') {
      inStr = true;
    } else if (ch === '{') {
      depth++;
    } else if (ch === '}' && --depth === 0) {
      return i + 1;
    }
  }
  return -1;
}
