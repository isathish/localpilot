/** Small HTTP helpers shared by providers (uses global fetch available in VS Code's Node runtime). */

export class HttpError extends Error {
  /** How long the server asked to wait before retrying (`retry-after` / `retry-after-ms`), when it said. */
  readonly retryAfterMs?: number;

  constructor(public status: number, public body: string, url: string, headers?: Headers) {
    super(`HTTP ${status} from ${url}: ${body.slice(0, 500)}`);
    this.retryAfterMs = (headers ? retryAfter(headers) : undefined) ?? retryHintInBody(body);
  }
}

/**
 * A wait the error body asks for when no header says it: Gemini's `"retryDelay": "41s"` / "Please retry in 41.7s",
 * Azure's "Please retry after 6 seconds", OpenAI's and LiteLLM's "try again in 1.5s" / "in 20ms" / "in 60 seconds".
 */
export function retryHintInBody(body: string): number | undefined {
  const m = /"retryDelay"\s*:\s*"(\d+(?:\.\d+)?)s"/i.exec(body) ?? /(?:retry|try again)(?: after| in)\s+(\d+(?:\.\d+)?)\s*(ms|milliseconds?|s|secs?|seconds?|m|mins?|minutes?)?\b/i.exec(body);
  if (!m) {
    return undefined;
  }
  const n = Number(m[1]);
  const unit = (m[2] ?? 's').toLowerCase();
  const ms = unit.startsWith('ms') || unit.startsWith('milli') ? n : unit.startsWith('m') ? n * 60_000 : n * 1000;
  return Number.isFinite(ms) && ms > 0 ? Math.round(ms) : undefined;
}

/** `retry-after-ms`, or `retry-after` as seconds or an HTTP date. */
export function retryAfter(headers: Headers): number | undefined {
  const ms = Number(headers.get('retry-after-ms'));
  if (ms > 0) {
    return ms;
  }
  const v = headers.get('retry-after')?.trim();
  if (!v) {
    return undefined;
  }
  const secs = Number(v);
  if (Number.isFinite(secs)) {
    return secs > 0 ? secs * 1000 : undefined;
  }
  const at = Date.parse(v);
  return Number.isFinite(at) ? Math.max(0, at - Date.now()) : undefined;
}

export async function postJson<T>(url: string, body: unknown, headers: Record<string, string>, signal?: AbortSignal): Promise<T> {
  const res = await fetch(url, {
    method: 'POST',
    headers: { 'content-type': 'application/json', ...headers },
    body: JSON.stringify(body),
    signal,
  });
  if (!res.ok) {
    throw new HttpError(res.status, await res.text().catch(() => ''), url, res.headers);
  }
  return (await res.json()) as T;
}

export async function getJson<T>(url: string, headers: Record<string, string>, signal?: AbortSignal): Promise<T> {
  const res = await fetch(url, { headers, signal });
  if (!res.ok) {
    throw new HttpError(res.status, await res.text().catch(() => ''), url, res.headers);
  }
  return (await res.json()) as T;
}

/** Yields each newline-delimited line of a streaming response body. `onHeaders` sees a successful response's headers (rate limits). */
export async function* streamLines(url: string, body: unknown, headers: Record<string, string>, signal?: AbortSignal, onHeaders?: (h: Headers) => void): AsyncGenerator<string> {
  const res = await fetch(url, {
    method: 'POST',
    headers: { 'content-type': 'application/json', ...headers },
    body: JSON.stringify(body),
    signal,
  });
  if (!res.ok || !res.body) {
    throw new HttpError(res.status, await res.text().catch(() => ''), url, res.headers);
  }
  try {
    onHeaders?.(res.headers);
  } catch {
    // a header reader never breaks the stream
  }
  const reader = res.body.getReader();
  const decoder = new TextDecoder();
  let buffer = '';
  let finished = false;
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) {
        finished = true;
        buffer += decoder.decode();
        break;
      }
      buffer += decoder.decode(value, { stream: true });
      let idx: number;
      while ((idx = buffer.indexOf('\n')) >= 0) {
        const line = buffer.slice(0, idx).replace(/\r$/, '');
        buffer = buffer.slice(idx + 1);
        if (line.length) {
          yield line;
        }
      }
    }
    if (buffer.trim().length) {
      yield buffer.replace(/\r$/, '');
    }
  } finally {
    // A consumer that stops early (Stop, a stall, `[DONE]` before the server closed): cancel the body so the server
    // sees the connection go and frees its slot instead of generating the rest of the answer for nobody.
    if (!finished) {
      await reader.cancel().catch(() => undefined);
    }
    reader.releaseLock();
  }
}

/**
 * Yields parsed JSON payloads from a Server-Sent-Events stream (`data: {...}` lines, with or without the space).
 * - A payload sent after `event: error` that is not already shaped as an error is yielded as `{ error: payload }`.
 * - A payload split over several `data:` lines is joined back.
 * - A server that ignored `stream: true` and answered with one JSON document (a completion, or an error with status
 *   200) has that document yielded, instead of an empty answer.
 */
export async function* streamSse<T>(url: string, body: unknown, headers: Record<string, string>, signal?: AbortSignal, onHeaders?: (h: Headers) => void): AsyncGenerator<T> {
  let event = '';
  let partial: string[] = [];
  let sawData = false;
  /** Lines of a body that is not SSE at all, kept (bounded) until the stream ends. */
  let plain: string[] | undefined = [];
  let plainSize = 0;
  const parse = (data: string): unknown => {
    const v = JSON.parse(data) as unknown;
    if (event === 'error' && v && typeof v === 'object' && !('error' in v) && (v as { type?: unknown }).type !== 'error') {
      return { error: v };
    }
    return v;
  };
  for await (const line of streamLines(url, body, headers, signal, onHeaders)) {
    if (line.startsWith('event:')) {
      event = line.slice(6).trim();
      continue;
    }
    if (!line.startsWith('data:')) {
      if (!sawData && plain && !line.startsWith(':') && !/^(id|retry):/.test(line)) {
        plainSize += line.length;
        if (plainSize > 4_000_000) {
          plain = undefined;
        } else {
          plain.push(line);
        }
      }
      continue;
    }
    sawData = true;
    const data = line.slice(5).trim();
    if (data === '[DONE]') {
      return;
    }
    let value: unknown;
    try {
      value = parse(data);
      partial = [];
    } catch {
      // Keep-alives, or one payload over several `data:` lines.
      partial.push(data);
      try {
        value = parse(partial.join('\n'));
        partial = [];
      } catch {
        if (partial.length > 200) {
          partial = [];
        }
        continue;
      }
    }
    event = '';
    yield value as T;
  }
  if (!sawData && plain?.length) {
    try {
      const doc = JSON.parse(plain.join('\n')) as unknown;
      // Gemini sends its errors as a one-element array.
      for (const d of Array.isArray(doc) ? doc : [doc]) {
        if (d && typeof d === 'object') {
          yield d as T;
        }
      }
    } catch {
      // not JSON either: nothing the caller could use
    }
  }
}

/**
 * A signal that aborts after `ms` or with `parent`. Built from AbortSignal.any/timeout, which hold no listener on the
 * parent once they are collected: a long run's signal used to gain one listener (and a live timer) per request.
 */
export function withTimeout(ms: number, parent?: AbortSignal): AbortSignal {
  const timeout = AbortSignal.timeout(ms);
  return parent ? AbortSignal.any([parent, timeout]) : timeout;
}

export function newId(prefix = 'call'): string {
  return `${prefix}_${Date.now().toString(36)}${Math.random().toString(36).slice(2, 8)}`;
}
