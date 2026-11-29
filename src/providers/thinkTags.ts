/**
 * Splits reasoning that a model writes inline as `<think>…</think>` (deepseek-r1, qwen3, QwQ… on servers or
 * templates that do not separate it) out of the content stream, so the UI shows it as thinking while it streams
 * instead of a long wait followed by a raw tag dump. Tags may arrive split across chunks; only a reply that
 * *starts* with `<think>` is treated as reasoning, so code that mentions the tag later is left alone.
 *
 * Chat templates that put the opening `<think>` into the prompt (qwen3, deepseek-r1 distills) make the model start
 * straight with its reasoning and close it with a bare `</think>`. To catch that, a reply that does not start with
 * `<think>` is held back for a bounded prefix (`probeChars`, 1,500 characters by default): a `</think>` inside it turns
 * everything before it into thinking. Past the bound, or at the first sign of an ordinary answer (a code fence, a tool
 * call, a mention of `<think>`), the text is released as it streams. `probeChars: 0` turns probing off, and a provider
 * that sees reasoning on its own channel calls `separateReasoning()`, which ends the probe at once.
 */
export class ThinkTagSplitter {
  private static readonly OPEN = '<think>';
  private static readonly CLOSE = '</think>';
  private mode: 'start' | 'think' | 'probe' | 'text' = 'start';
  private buf = '';
  private readonly probeChars: number;

  constructor(opts: { probeChars?: number } = {}) {
    this.probeChars = Math.max(0, opts.probeChars ?? 1500);
  }

  /** True while text is held back to look for a bare `</think>` (the provider may send liveness meanwhile). */
  get probing(): boolean {
    return this.mode === 'probe' || (this.mode === 'start' && this.buf.length > 0);
  }

  /** The server delivers reasoning separately (`reasoning_content`): the content is the answer, release it. */
  separateReasoning(): { type: 'thinking' | 'text'; text: string }[] {
    if (this.mode === 'probe' || this.mode === 'start') {
      this.mode = 'text';
      const text = this.buf;
      this.buf = '';
      return text ? [{ type: 'text', text }] : [];
    }
    return [];
  }

  push(chunk: string): { type: 'thinking' | 'text'; text: string }[] {
    if (typeof chunk !== 'string') {
      return [];
    }
    if (this.mode === 'text') {
      return chunk ? [{ type: 'text', text: chunk }] : [];
    }
    this.buf += chunk;
    const out: { type: 'thinking' | 'text'; text: string }[] = [];
    if (this.mode === 'start') {
      const lead = this.buf.trimStart();
      if (lead.startsWith(ThinkTagSplitter.OPEN)) {
        this.mode = 'think';
        this.buf = lead.slice(ThinkTagSplitter.OPEN.length);
      } else if (ThinkTagSplitter.OPEN.startsWith(lead)) {
        return out; // whitespace or a partial `<think` so far
      } else if (this.probeChars > 0) {
        this.mode = 'probe';
      } else {
        this.mode = 'text';
        const text = this.buf;
        this.buf = '';
        return [{ type: 'text', text }];
      }
    }
    if (this.mode === 'probe') {
      return this.probe();
    }
    const end = this.buf.indexOf(ThinkTagSplitter.CLOSE);
    if (end >= 0) {
      const thought = this.buf.slice(0, end);
      const rest = this.buf.slice(end + ThinkTagSplitter.CLOSE.length).replace(/^\s+/, '');
      this.mode = 'text';
      this.buf = '';
      if (thought) {
        out.push({ type: 'thinking', text: thought });
      }
      if (rest) {
        out.push({ type: 'text', text: rest });
      }
      return out;
    }
    // Hold back what could be the start of `</think>`.
    const keep = ThinkTagSplitter.CLOSE.length - 1;
    if (this.buf.length > keep) {
      out.push({ type: 'thinking', text: this.buf.slice(0, -keep) });
      this.buf = this.buf.slice(-keep);
    }
    return out;
  }

  /** The probe: a bare `</think>` in the held prefix relabels it as thinking; an answer-like prefix is released. */
  private probe(): { type: 'thinking' | 'text'; text: string }[] {
    const end = this.buf.indexOf(ThinkTagSplitter.CLOSE);
    // Quoted in code (`</think>`) or after an opening tag in prose: a mention, not the end of reasoning.
    const mention = end > 0 && this.buf[end - 1] === '`';
    if (end >= 0 && !mention && !this.buf.slice(0, end).includes(ThinkTagSplitter.OPEN)) {
      const thought = this.buf.slice(0, end).trim();
      const rest = this.buf.slice(end + ThinkTagSplitter.CLOSE.length).replace(/^\s+/, '');
      this.mode = 'text';
      this.buf = '';
      return [...(thought ? [{ type: 'thinking' as const, text: thought }] : []), ...(rest ? [{ type: 'text' as const, text: rest }] : [])];
    }
    const lead = this.buf.trimStart();
    const answerLike = end >= 0 || /```|<tool_call|<think>/.test(this.buf) || /^[{[]/.test(lead);
    if (answerLike || this.buf.length > this.probeChars) {
      this.mode = 'text';
      const text = this.buf;
      this.buf = '';
      return [{ type: 'text', text }];
    }
    return [];
  }

  /** Whatever is still buffered when the stream ends (an unterminated `<think>` stays reasoning, a probed prefix is text). */
  flush(): { type: 'thinking' | 'text'; text: string }[] {
    const text = this.buf;
    this.buf = '';
    if (!text) {
      return [];
    }
    return [{ type: this.mode === 'think' ? 'thinking' : 'text', text }];
  }
}
