/**
 * Provider edge cases against mock servers (bundled into scripts/smoke.ts): SSE framing (split chunks, CRLF, `data:`
 * without a space, multi-line payloads, `[DONE]`), errors sent inside the stream, servers that ignore `stream: true`,
 * tool calls assembled across chunks, the parameter retries, Stop closing the connection, and how real error bodies
 * of each provider are classified.
 */
import * as http from 'http';
import { AnthropicProvider } from '../src/providers/anthropic';
import { HttpError, retryHintInBody } from '../src/providers/http';
import { OllamaProvider } from '../src/providers/ollama';
import { isResponsesOnly, OpenAICompatProvider, outputCapIn } from '../src/providers/openaiCompat';
import { classifyModelError, describeModelError, ModelFailure } from '../src/agent/resilience';
import { ChatRequestOptions, LLMProvider, StreamEvent } from '../src/types';

type Check = (name: string, cond: boolean, detail?: unknown) => void;

interface Mock {
  url: string;
  /** Request bodies received, parsed. */
  bodies: Record<string, unknown>[];
  paths: string[];
  /** Set when a client closed a response before the handler ended it. */
  closedEarly: boolean;
  close: () => void;
}

/** A server whose handler gets the parsed body; `closedEarly` notes a client that hung up mid-response. */
async function mock(handler: (req: http.IncomingMessage, res: http.ServerResponse, body: Record<string, unknown>, n: number) => void | Promise<void>): Promise<Mock> {
  const m: Mock = { url: '', bodies: [], paths: [], closedEarly: false, close: () => undefined };
  const srv = http.createServer((req, res) => {
    let raw = '';
    req.on('data', (d) => (raw += d));
    req.on('end', () => {
      let body: Record<string, unknown> = {};
      try {
        body = raw ? JSON.parse(raw) : {};
      } catch {
        /* not JSON */
      }
      m.bodies.push(body);
      m.paths.push(req.url ?? '');
      res.on('close', () => {
        if (!res.writableEnded) {
          m.closedEarly = true;
        }
      });
      void handler(req, res, body, m.bodies.length);
    });
  });
  await new Promise<void>((r) => srv.listen(0, '127.0.0.1', r));
  m.url = `http://127.0.0.1:${(srv.address() as { port: number }).port}`;
  m.close = () => {
    srv.closeAllConnections?.();
    srv.close();
  };
  return m;
}

/** Writes `text` in pieces of `size` bytes (splitting lines, CRLFs and multi-byte characters), then ends. */
async function writeSplit(res: http.ServerResponse, text: string, size: number): Promise<void> {
  const buf = Buffer.from(text, 'utf8');
  for (let i = 0; i < buf.length; i += size) {
    res.write(buf.subarray(i, i + size));
    await new Promise((r) => setTimeout(r, 1));
  }
  res.end();
}

async function collect(p: LLMProvider, opts: Partial<ChatRequestOptions> = {}): Promise<{ events: StreamEvent[]; text: string; thinking: string; error?: unknown }> {
  const events: StreamEvent[] = [];
  try {
    for await (const ev of p.chat({ model: 'm', messages: [{ role: 'user', content: 'hi' }], ...opts })) {
      events.push(ev);
    }
  } catch (error) {
    return { events, text: textOf(events), thinking: thinkingOf(events), error };
  }
  return { events, text: textOf(events), thinking: thinkingOf(events) };
}
const textOf = (evs: StreamEvent[]) => evs.map((e) => (e.type === 'text' ? e.text : '')).join('');
const thinkingOf = (evs: StreamEvent[]) => evs.map((e) => (e.type === 'thinking' ? e.text : '')).join('');
const sse = (o: unknown) => `data: ${JSON.stringify(o)}\n\n`;
const local = (url: string) => new OpenAICompatProvider({ id: 'mock', type: 'openai', baseUrl: `${url}/v1` });
const cloudCompat = (url: string) => new OpenAICompatProvider({ id: 'mock', type: 'openai', baseUrl: `${url}/v1`, cloud: true });

export async function providersSmoke(check: Check): Promise<void> {
  console.log('\n[Providers: streaming edge cases, retries and errors]');

  // SSE framing: CRLF, `data:` without a space, a comment, a payload over two `data:` lines, pieces of 7 bytes that
  // split lines and a multi-byte character, reasoning, a repeated usage block, and `[DONE]` with trailing text after it.
  {
    const stream =
      ': keep-alive\r\n\r\n' +
      `data:${JSON.stringify({ choices: [{ delta: { reasoning_content: 'pondering' } }] })}\r\n\r\n` +
      `data: ${JSON.stringify({ choices: [{ delta: { content: 'héllo ' } }], usage: { prompt_tokens: 1, completion_tokens: 1 } })}\r\n\r\n` +
      'data: {"choices":[{"delta":\r\ndata: {"content":"wörld"}}]}\r\n\r\n' +
      `data: ${JSON.stringify({ choices: [{ delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 12, completion_tokens: 5, prompt_tokens_details: { cached_tokens: 4 } } })}\r\n\r\n` +
      'data: [DONE]\r\n\r\n' +
      `data: ${JSON.stringify({ choices: [{ delta: { content: 'AFTER DONE' } }] })}\n\n`;
    const m = await mock((_q, res) => {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      void writeSplit(res, stream, 7);
    });
    const r = await collect(local(m.url));
    const usage = r.events.filter((e) => e.type === 'usage');
    const done = r.events.find((e) => e.type === 'done');
    check('SSE: split pieces, CRLF, `data:` without space, multi-line payload and UTF-8 reassemble', !r.error && r.text === 'héllo wörld', r);
    check('SSE: reasoning_content streams as thinking', r.thinking === 'pondering', r.thinking);
    check('SSE: one usage event with the last counts (cache reads beside them)', usage.length === 1 && usage[0].type === 'usage' && usage[0].promptTokens === 12 && usage[0].completionTokens === 5 && usage[0].cacheReadTokens === 4, usage);
    check('SSE: nothing after [DONE]; finish reason kept', !r.text.includes('AFTER') && done?.type === 'done' && done.finishReason === 'stop', done);
    m.close();
  }

  // Tool calls: fragments by index with the name repeated on each (some gateways), a second call on index 1, and a
  // third whose id-less fragments carry no index at all.
  {
    const m = await mock((_q, res) => {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      const tc = (o: unknown) => sse({ choices: [{ delta: { tool_calls: [o] } }] });
      res.end(
        tc({ index: 0, id: 'call_a', function: { name: 'read_file', arguments: '' } }) +
          tc({ index: 0, function: { name: 'read_file', arguments: '{"path":' } }) +
          tc({ index: 0, function: { name: 'read_file', arguments: '"a.ts"}' } }) +
          tc({ index: 1, id: 'call_b', function: { name: 'grep', arguments: '{"q":"x"}' } }) +
          sse({ choices: [{ delta: {}, finish_reason: 'tool_calls' }] }) +
          'data: [DONE]\n\n'
      );
    });
    const r = await collect(local(m.url), { tools: [{ name: 'read_file', description: '', parameters: { type: 'object', properties: {} } }] });
    const calls = r.events.flatMap((e) => (e.type === 'tool_call' ? [e.call] : []));
    check('tool calls: a name repeated on every fragment is not doubled; arguments join across chunks', calls.length === 2 && calls[0].name === 'read_file' && calls[0].arguments === '{"path":"a.ts"}' && calls[0].id === 'call_a' && calls[1].name === 'grep' && calls[1].arguments === '{"q":"x"}', calls);
    check('tool calls: each call is announced once while its arguments stream', r.events.filter((e) => e.type === 'tool_call_start').length === 2);
    m.close();
  }

  // Errors inside the stream, in the shapes servers send them.
  {
    const shapes: [string, string, (e: unknown) => boolean][] = [
      ['OpenAI-style `error` after some text (OpenRouter mid-stream)', sse({ choices: [{ delta: { content: 'partial' } }] }) + sse({ error: { message: 'Upstream overloaded', code: 502 } }), (e) => e instanceof HttpError && e.status === 502],
      ['vLLM/SGLang `object: error` chunk', sse({ object: 'error', message: 'This model\'s maximum context length is 4096 tokens', type: 'BadRequestError', code: 400 }), (e) => e instanceof HttpError && e.status === 400 && classifyModelError(e) === 'overflow'],
      ['`event: error` with a bare payload', 'event: error\ndata: {"message":"rate limit exceeded","type":"rate_limit_error"}\n\n', (e) => e instanceof HttpError && e.status === 429],
    ];
    for (const [name, body, ok] of shapes) {
      const m = await mock((_q, res) => {
        res.writeHead(200, { 'content-type': 'text/event-stream' });
        res.end(body);
      });
      const r = await collect(local(m.url));
      check(`stream error: ${name} is thrown, not swallowed`, !!r.error && ok(r.error), r.error);
      m.close();
    }
  }

  // A server that ignores `stream: true`: one JSON completion (text, tool call, usage), or a JSON error sent with 200.
  {
    const m = await mock((_q, res, _b, n) => {
      res.writeHead(200, { 'content-type': 'application/json' });
      res.end(
        n === 1
          ? JSON.stringify({ choices: [{ message: { role: 'assistant', content: 'whole answer', tool_calls: [{ id: 'c1', type: 'function', function: { name: 'ls', arguments: '{}' } }] }, finish_reason: 'tool_calls' }], usage: { prompt_tokens: 9, completion_tokens: 3 } })
          : JSON.stringify({ error: { message: 'Invalid API key', code: 401 } })
      );
    });
    const ok = await collect(local(m.url));
    const call = ok.events.find((e) => e.type === 'tool_call');
    const usage = ok.events.find((e) => e.type === 'usage');
    check('non-streamed reply: its text, tool call and usage come through', ok.text === 'whole answer' && call?.type === 'tool_call' && call.call.name === 'ls' && usage?.type === 'usage' && usage.promptTokens === 9, ok.events);
    const bad = await collect(local(m.url));
    check('non-streamed JSON error with status 200: thrown and classified', bad.error instanceof HttpError && classifyModelError(bad.error) === 'auth', bad.error);
    m.close();
  }

  // Parameter retries: a too-large output limit is lowered to what the error allows (and remembered); Gemini Pro's
  // refusal to turn thinking off drops `reasoning_effort: none`; OpenRouter without a tool-capable endpoint drops tools.
  {
    const m = await mock((_q, res, body) => {
      const fail = (msg: string) => {
        res.writeHead(400, { 'content-type': 'application/json' });
        res.end(JSON.stringify({ error: { message: msg, type: 'invalid_request_error' } }));
      };
      if (Number(body.max_tokens) > 4096) {
        return fail(`max_tokens is too large: ${body.max_tokens}. This model supports at most 4096 completion tokens, whereas you provided ${body.max_tokens}.`);
      }
      if (body.reasoning_effort === 'none') {
        return fail('Budget 0 is invalid. This model only works in thinking mode.');
      }
      if (body.tools) {
        res.writeHead(404, { 'content-type': 'application/json' });
        return res.end(JSON.stringify({ error: { message: 'No endpoints found that support tool use. To learn more about provider routing, visit: https://openrouter.ai/docs/provider-routing', code: 404 } }));
      }
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      res.end(sse({ choices: [{ delta: { content: 'ok' }, finish_reason: 'stop' }] }) + 'data: [DONE]\n\n');
    });
    const p = cloudCompat(m.url);
    const r = await collect(p, { maxTokens: 32000, think: false, tools: [{ name: 't', description: '', parameters: { type: 'object', properties: {} } }] });
    check('param retries: output limit capped, reasoning "none" and tools dropped, answer streams', !r.error && r.text === 'ok' && r.events.some((e) => e.type === 'tools_unsupported'), r.error ?? r.events);
    const sent = m.bodies.length;
    await collect(p, { maxTokens: 32000 });
    check('param retries: the learned cap is applied up front on the next request', m.bodies.length === sent + 1 && m.bodies[m.bodies.length - 1].max_tokens === 4096, m.bodies.slice(sent));
    m.close();
  }

  // Stop / an early `break`: the response is closed, so the server stops generating.
  {
    let stopTimer: NodeJS.Timeout | undefined;
    const m = await mock((_q, res) => {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      let i = 0;
      stopTimer = setInterval(() => {
        if (res.destroyed || i++ > 200) {
          clearInterval(stopTimer);
          res.end();
          return;
        }
        res.write(sse({ choices: [{ delta: { content: `t${i} ` } }] }));
      }, 5);
    });
    for await (const ev of local(m.url).chat({ model: 'm', messages: [{ role: 'user', content: 'hi' }] })) {
      // A local server's first words are held back a moment (bare `</think>` probing): progress is the first sign.
      if (ev.type === 'text' || ev.type === 'progress') {
        break;
      }
    }
    await new Promise((r) => setTimeout(r, 100));
    check('stopping a stream early closes the connection (server sees the client go)', m.closedEarly);
    clearInterval(stopTimer);
    m.close();

    const ctl = new AbortController();
    const m2 = await mock((_q, res) => {
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      res.write(sse({ choices: [{ delta: { content: 'first' } }] }));
      // never ends
    });
    const started = Date.now();
    const r = await (async () => {
      try {
        for await (const ev of local(m2.url).chat({ model: 'm', messages: [{ role: 'user', content: 'hi' }], signal: ctl.signal })) {
          if ((ev.type === 'text' || ev.type === 'progress') && !ctl.signal.aborted) {
            setTimeout(() => ctl.abort(), 20);
          }
        }
        return undefined;
      } catch (e) {
        return e;
      }
    })();
    check('Stop (abort signal) ends a stream that would never finish', !!r && Date.now() - started < 3000 && classifyModelError(r) !== 'server', r);
    m2.close();
  }

  // Ollama: a model without tool support says so before streaming; the request goes again without tools.
  {
    const m = await mock((_q, res, body) => {
      if (body.tools) {
        res.writeHead(400, { 'content-type': 'application/json' });
        return res.end(JSON.stringify({ error: 'registry.ollama.ai/library/gemma3:1b does not support tools' }));
      }
      res.writeHead(200, { 'content-type': 'application/x-ndjson' });
      res.end(JSON.stringify({ message: { role: 'assistant', content: 'plain' }, done: false }) + '\n' + JSON.stringify({ message: { role: 'assistant', content: '' }, done: true, done_reason: 'stop', prompt_eval_count: 3, eval_count: 1 }) + '\n');
    });
    const r = await collect(new OllamaProvider({ id: 'o', type: 'ollama', baseUrl: m.url }), { tools: [{ name: 't', description: '', parameters: { type: 'object', properties: {} } }] });
    check('Ollama: "does not support tools" → tools_unsupported and an answer without them', !r.error && r.text === 'plain' && r.events.some((e) => e.type === 'tools_unsupported') && m.bodies.length === 2 && !m.bodies[1].tools, r.error ?? r.events);
    m.close();
  }

  // Anthropic: an output limit above the model's is lowered to the one the error names; an error in a proxy's shape.
  {
    const m = await mock((_q, res, body) => {
      if (Number(body.max_tokens) > 32000) {
        res.writeHead(400, { 'content-type': 'application/json' });
        return res.end(JSON.stringify({ type: 'error', error: { type: 'invalid_request_error', message: `max_tokens: ${body.max_tokens} > 32000, which is the maximum allowed number of output tokens for claude-opus-4-1-20250805` } }));
      }
      res.writeHead(200, { 'content-type': 'text/event-stream' });
      res.end(
        'event: message_start\ndata: {"type":"message_start","message":{"usage":{"input_tokens":5}}}\n\n' +
          'event: content_block_start\ndata: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}\n\n' +
          'event: content_block_delta\ndata: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"capped"}}\n\n' +
          (body.stream_error ? 'event: error\ndata: {"message":"Overloaded"}\n\n' : '') +
          'event: message_delta\ndata: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}\n\n' +
          'event: message_stop\ndata: {"type":"message_stop"}\n\n'
      );
    });
    const a = new AnthropicProvider({ id: 'a', type: 'anthropic', baseUrl: `${m.url}/v1`, apiKey: 'k' });
    const r = await collect(a, { model: 'claude-opus-4-1-20250805', maxTokens: 64000 } as Partial<ChatRequestOptions>);
    check('Anthropic: max_tokens above the model limit is lowered and the request answered', !r.error && r.text === 'capped' && m.bodies[m.bodies.length - 1].max_tokens === 32000, r.error ?? m.bodies.map((b) => b.max_tokens));
    const withErr = new AnthropicProvider({ id: 'a', type: 'anthropic', baseUrl: `${m.url}/v1`, apiKey: 'k', extraBody: { stream_error: true } });
    const e = await collect(withErr, { model: 'claude-sonnet-4-5', maxTokens: 1000 } as Partial<ChatRequestOptions>);
    check('Anthropic: an `event: error` without the envelope is thrown', e.error instanceof HttpError, e.error);
    m.close();
  }

  // Listings: an Azure deployment URL lists its deployment; OpenAI's Responses-only models are left out.
  {
    check('Responses-only models recognised', ['o1-pro', 'o3-pro-2025-06-10', 'gpt-5-pro', 'gpt-5.2-pro', 'gpt-5-codex', 'codex-mini-latest', 'o3-deep-research'].every(isResponsesOnly) && !['gpt-5', 'o3', 'gpt-4o', 'gpt-5-mini', 'o4-mini', 'openai/gpt-oss-120b'].some(isResponsesOnly));
    const m = await mock((_q, res) => {
      res.writeHead(200, { 'content-type': 'application/json' });
      res.end(JSON.stringify({ data: [{ id: 'gpt-5' }, { id: 'o3-pro' }, { id: 'gpt-5-codex' }, { id: 'text-embedding-3-small' }] }));
    });
    // An OpenAI-hosted listing cannot be mocked by host name, so the filter is checked on the predicate above and the
    // local listing must keep every chat model (the filter applies to OpenAI and Azure only).
    const listed = (await cloudCompat(m.url).listModels()).map((x) => x.modelId);
    check('Responses-only filter does not touch other hosts', listed.includes('o3-pro') && listed.includes('gpt-5') && !listed.includes('text-embedding-3-small'), listed);
    m.close();
  }

  // Error classification against real error bodies of each provider.
  {
    const h = (status: number, body: string, headers?: Record<string, string>) => new HttpError(status, body, 'u', headers ? new Headers(headers) : undefined);
    const cases: [string, unknown, ModelFailure][] = [
      ['OpenAI bad key (401)', h(401, '{"error":{"message":"Incorrect API key provided: sk-proj-****abcd.","type":"invalid_request_error","code":"invalid_api_key"}}'), 'auth'],
      ['OpenAI quota (429 insufficient_quota)', h(429, '{"error":{"message":"You exceeded your current quota, please check your plan and billing details.","type":"insufficient_quota","code":"insufficient_quota"}}'), 'quota'],
      ['OpenAI TPM rate limit (429)', h(429, '{"error":{"message":"Rate limit reached for gpt-4o in organization org-x on tokens per min (TPM): Limit 30000, Used 29000, Requested 2000. Please try again in 2s.","type":"tokens","code":"rate_limit_exceeded"}}'), 'ratelimit'],
      ['OpenAI request above TPM (429 request too large)', h(429, '{"error":{"message":"Request too large for gpt-4o in organization org-x on tokens per min (TPM): Limit 30000, Requested 45000. The input or output tokens must be reduced in order to run successfully.","type":"tokens","code":"rate_limit_exceeded"}}'), 'overflow'],
      ['OpenAI context overflow (400)', h(400, '{"error":{"message":"This model\'s maximum context length is 128000 tokens. However, your messages resulted in 130000 tokens.","code":"context_length_exceeded"}}'), 'overflow'],
      ['OpenAI unknown model (404)', h(404, '{"error":{"message":"The model `gpt-9` does not exist or you do not have access to it.","code":"model_not_found"}}'), 'other'],
      ['OpenAI server error (500)', h(500, '{"error":{"message":"The server had an error while processing your request.","type":"server_error"}}'), 'server'],
      ['Azure bad key (401)', h(401, '{"error":{"code":"401","message":"Access denied due to invalid subscription key or wrong API endpoint."}}'), 'auth'],
      ['Azure rate limit (429, retry-after)', h(429, '{"error":{"code":"429","message":"Requests to the ChatCompletions_Create Operation under Azure OpenAI API version 2024-10-21 have exceeded token rate limit of your current OpenAI S0 pricing tier. Please retry after 6 seconds."}}', { 'retry-after': '6' }), 'ratelimit'],
      ['Azure deployment missing (404)', h(404, '{"error":{"code":"DeploymentNotFound","message":"The API deployment for this resource does not exist."}}'), 'other'],
      ['Anthropic bad key (401)', h(401, '{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}'), 'auth'],
      ['Anthropic credit (400)', h(400, '{"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API."}}'), 'quota'],
      ['Anthropic overloaded (529)', h(529, '{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}'), 'server'],
      ['Anthropic prompt too long (400)', h(400, '{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}'), 'overflow'],
      ['Anthropic rate limit (429)', h(429, '{"type":"error","error":{"type":"rate_limit_error","message":"Number of request tokens has exceeded your per-minute rate limit"}}', { 'retry-after': '20' }), 'ratelimit'],
      ['Gemini bad key (400)', h(400, '[{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT","details":[{"reason":"API_KEY_INVALID"}]}}]'), 'auth'],
      ['Gemini per-minute limit worded as quota (429 + retryDelay)', h(429, '[{"error":{"code":429,"message":"You exceeded your current quota, please check your plan and billing details. Quota exceeded for metric: generate_content_free_tier_requests, limit: 10. Please retry in 41.7s.","status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"41s"}]}}]'), 'ratelimit'],
      ['OpenRouter no credits (402)', h(402, '{"error":{"message":"This request requires more credits, or fewer max_tokens. You requested up to 65536 tokens, but can only afford 1200.","code":402}}'), 'quota'],
      ['OpenRouter no auth (401)', h(401, '{"error":{"message":"No auth credentials found","code":401}}'), 'auth'],
      ['Groq bad key (401)', h(401, '{"error":{"message":"Invalid API Key","type":"invalid_request_error","code":"invalid_api_key"}}'), 'auth'],
      ['Groq request over TPM (413)', h(413, '{"error":{"message":"Request too large for model `llama-3.3-70b-versatile` on tokens per minute (TPM): Limit 6000, Requested 9000, please reduce your message size and try again.","type":"tokens","code":"rate_limit_exceeded"}}'), 'overflow'],
      ['Mistral bad key (401)', h(401, '{"message":"Unauthorized","request_id":"x"}'), 'auth'],
      ['Mistral rate limit (429)', h(429, '{"message":"Requests rate limit exceeded"}'), 'ratelimit'],
      ['DeepSeek balance (402)', h(402, '{"error":{"message":"Insufficient Balance","type":"unknown_error"}}'), 'quota'],
      ['xAI bad key (400)', h(400, '{"code":"Client specified an invalid argument","error":"Incorrect API key provided: xa***cd. You can obtain an API key from https://console.x.ai."}'), 'auth'],
      ['xAI team without credits (403)', h(403, '{"code":"The caller does not have permission to execute the specified operation","error":"Your newly created team doesn\'t have any credits yet."}'), 'quota'],
      ['Together credit limit (402)', h(402, '{"error":{"message":"Credit limit exceeded","type":"credit_limit"}}'), 'quota'],
      ['Fireworks unknown model (404)', h(404, '{"error":{"object":"error","type":"invalid_request_error","message":"Model not found, inaccessible, and/or not deployed"}}'), 'other'],
      ['LiteLLM unknown model (400)', h(400, '{"error":{"message":"litellm.BadRequestError: Invalid model name passed in model=gpt-x","code":"400"}}'), 'unroutable'],
      ['LiteLLM all deployments cooling down (429)', h(429, '{"error":{"message":"No deployments available for selected model, Try again in 60 seconds. Passed model=gpt-4o.","code":"429"}}'), 'ratelimit'],
      ['OmniRoute no provider (503)', h(503, '{"error":{"message":"No available provider for model auto"}}'), 'unroutable'],
      ['Ollama model missing (404)', h(404, '{"error":"model \\"llama3\\" not found, try pulling it first"}'), 'other'],
      ['Ollama OOM (500)', h(500, '{"error":"llama runner process has terminated: cudaMalloc failed: out of memory"}'), 'overload'],
      ['llama.cpp context (400)', h(400, '{"error":{"code":400,"message":"the request exceeds the available context size, try increasing it","type":"exceed_context_size_error"}}'), 'overflow'],
      ['LM Studio context (400)', h(400, '{"error":"Trying to keep the first 9000 tokens when context the overflows. However, the model is loaded with context length of only 4096 tokens"}'), 'overflow'],
      ['vLLM context (400)', h(400, '{"object":"error","message":"This model\'s maximum context length is 32768 tokens. However, you requested 40000 tokens","type":"BadRequestError","code":400}'), 'overflow'],
      ['stream text: rate limit exceeded', new Error('Rate limit exceeded: you have exceeded the limit of 10 requests'), 'ratelimit'],
      ['VS Code LM: Copilot quota', new Error('You have reached your monthly chat messages quota. Upgrade to Copilot Pro.'), 'quota'],
      ['network: connection refused', Object.assign(new TypeError('fetch failed'), { cause: { code: 'ECONNREFUSED', message: 'connect ECONNREFUSED' } }), 'network'],
    ];
    const wrong = cases.filter(([, e, kind]) => classifyModelError(e) !== kind).map(([name, e, kind]) => `${name}: got ${classifyModelError(e)}, want ${kind}`);
    check(`classification: ${cases.length} real error bodies map to the right kind`, !wrong.length, wrong);

    check('Retry hint in the body: Gemini retryDelay, Azure "retry after", OpenAI "try again in", LiteLLM seconds', retryHintInBody('"retryDelay": "41s"') === 41000 && retryHintInBody('Please retry after 6 seconds.') === 6000 && retryHintInBody('Please try again in 1.5s.') === 1500 && retryHintInBody('try again in 20ms') === 20 && retryHintInBody('Try again in 60 seconds.') === 60000 && retryHintInBody('try again later') === undefined);
    check('Retry-After header wins over a hint in the body', h(429, 'Please try again in 2s', { 'retry-after': '9' }).retryAfterMs === 9000 && h(429, 'Please try again in 2s').retryAfterMs === 2000);
    const missing = describeModelError('other', 'HTTP 404 from http://x/api/chat: {"error":"model \\"llama3\\" not found, try pulling it first"}', 'llama3');
    check('describe: Ollama "model not found" with JSON-escaped quotes names the model', missing.includes('The model llama3 is not installed'), missing);
    const responses = describeModelError('other', 'HTTP 404 from u: {"error":{"message":"This model is only supported in v1/responses and not in v1/chat/completions."}}', 'gpt-5-codex');
    check('describe: a Responses-only model says so', /Responses API/.test(responses), responses);
    check('output caps read from errors', outputCapIn('max_tokens is too large: 200000. This model supports at most 16384 completion tokens')?.max === 16384 && outputCapIn('`max_tokens` must be less than or equal to `8192`, the maximum value for `max_tokens` is less than the `context_window` for this model')?.max === 8192 && outputCapIn('Invalid max_tokens value, the valid range of max_tokens is [1, 8192]')?.max === 8192 && outputCapIn("'max_tokens' or 'max_completion_tokens' is too large: 32000. This model's maximum context length is 32768 tokens and your request has 2000 input tokens (32000 > 32768 - 2000)")?.lasting === false && outputCapIn('prompt is too long') === undefined);
  }
}
