import { newId } from '../providers/http';
import { ToolCall, ToolDefinition } from '../types';
import { repairJson } from './healing/jsonRepair';

/**
 * Tool calls in a model's native format that reached the reply text because the server did not parse them (a chat
 * template or tool parser that does not match the model, llama.cpp without --jinja, a gateway):
 *
 * - Qwen3-Coder XML: `<tool_call><function=read_file><parameter=path>src/a.ts</parameter></function></tool_call>`
 * - Mistral: `[TOOL_CALLS][{"name": "read_file", "arguments": {…}}]` and the v11 form `[TOOL_CALLS]read_file[ARGS]{…}`
 * - Llama 3.x: `<|python_tag|>{"name": "read_file", "parameters": {…}}` (several separated by `;`)
 * - DeepSeek V3/R1: `<｜tool▁call▁begin｜>function<｜tool▁sep｜>read_file\n```json\n{…}\n```<｜tool▁call▁end｜>` and
 *   V3.1's `<｜tool▁call▁begin｜>read_file<｜tool▁sep｜>{…}<｜tool▁call▁end｜>`
 *
 * (Hermes `<tool_call>{…}</tool_call>` and bare `{"name", "arguments"|"parameters"}` objects are parsed by
 * extractTextToolCalls itself.) Arguments go through the JSON repairs of self-healing. Only `known` tool names count.
 */
export function extractLeakedToolCalls(text: string, known?: ReadonlySet<string>, tools?: readonly ToolDefinition[]): { calls: ToolCall[]; remainder: string } {
  const calls: ToolCall[] = [];
  let remainder = text;
  const ok = (name: string) => !!name && (!known || known.has(name));
  const add = (name: string, args: unknown, raw: string) => {
    calls.push({ id: newId(), name, arguments: typeof args === 'string' ? args : JSON.stringify(args ?? {}) });
    remainder = remainder.replace(raw, '');
  };

  // Qwen3-Coder XML (the <tool_call> wrapper is optional: some templates strip it).
  const xml = /(?:<tool_call>\s*)?<function=([^>\s]+)>([\s\S]*?)<\/function>(?:\s*<\/tool_call>)?/g;
  for (let m: RegExpExecArray | null; (m = xml.exec(text)); ) {
    const name = m[1].trim();
    if (!ok(name)) {
      continue;
    }
    const props = schemaProps(tools, name);
    const args: Record<string, unknown> = {};
    const param = /<parameter=([^>\s]+)>([\s\S]*?)(?:<\/parameter>|(?=<parameter=)|$)/g;
    for (let p: RegExpExecArray | null; (p = param.exec(m[2])); ) {
      args[p[1].trim()] = xmlValue(p[2], props[p[1].trim()]);
    }
    add(name, args, m[0]);
  }
  if (calls.length) {
    return { calls, remainder };
  }

  // Mistral: a JSON list after [TOOL_CALLS], or name[ARGS]{…} pairs.
  const mistral = /\[TOOL_CALLS\]\s*/g;
  for (let m: RegExpExecArray | null; (m = mistral.exec(text)); ) {
    const rest = text.slice(m.index + m[0].length);
    if (rest.startsWith('[')) {
      const json = balanced(rest, 0);
      const list = json ? parse(json) : undefined;
      if (Array.isArray(list)) {
        const found = list.filter((c): c is { name: string; arguments?: unknown; parameters?: unknown } => !!c && typeof c === 'object' && typeof (c as { name?: unknown }).name === 'string' && ok((c as { name: string }).name));
        found.forEach((c, i) => add(c.name, c.arguments ?? c.parameters ?? {}, i === 0 ? m![0] + json! : ''));
        continue;
      }
    }
    const v11 = /^([\w.-]+)\[ARGS\]/.exec(rest);
    if (v11 && ok(v11[1])) {
      const json = balanced(rest, v11[0].length);
      const args = json ? parse(json) : undefined;
      if (args && typeof args === 'object') {
        add(v11[1], args, m[0] + v11[0] + json);
      }
    }
  }
  if (calls.length) {
    return { calls, remainder: remainder.replace(/\[TOOL_CALLS\]/g, '') };
  }

  // Llama 3.x: <|python_tag|> then one or more JSON objects separated by ';'.
  const tag = text.indexOf('<|python_tag|>');
  if (tag >= 0) {
    let i = tag + '<|python_tag|>'.length;
    for (;;) {
      while (i < text.length && /[\s;]/.test(text[i])) {
        i++;
      }
      const json = text[i] === '{' ? balanced(text, i) : undefined;
      if (!json) {
        break;
      }
      const obj = parse(json) as { name?: unknown; parameters?: unknown; arguments?: unknown } | undefined;
      if (obj && typeof obj.name === 'string' && ok(obj.name)) {
        calls.push({ id: newId(), name: obj.name, arguments: JSON.stringify(obj.parameters ?? obj.arguments ?? {}) });
      }
      i += json.length;
    }
    if (calls.length) {
      return { calls, remainder: (text.slice(0, tag) + text.slice(i).replace(/^\s*<\|eom_id\|>/, '')).replace(/<\|eom_id\|>|<\|eot_id\|>/g, '') };
    }
  }

  // DeepSeek: full-width bars and ▁ (U+2581); some servers print them as ASCII `|` and `_`.
  const ds = /<[｜|]tool[▁_]call[▁_]begin[｜|]>\s*(?:function\s*<[｜|]tool[▁_]sep[｜|]>\s*([\w.-]+)\s*```(?:json)?\s*([\s\S]*?)\s*```|([\w.-]+)\s*<[｜|]tool[▁_]sep[｜|]>\s*([\s\S]*?))\s*<[｜|]tool[▁_]call[▁_]end[｜|]>/g;
  for (let m: RegExpExecArray | null; (m = ds.exec(text)); ) {
    const name = (m[1] ?? m[3] ?? '').trim();
    const args = parse(m[2] ?? m[4] ?? '{}');
    if (ok(name) && args && typeof args === 'object') {
      add(name, args, m[0]);
    }
  }
  if (calls.length) {
    remainder = remainder.replace(/<[｜|]tool[▁_]calls[▁_](?:begin|end)[｜|]>/g, '');
  }
  return { calls, remainder };
}

function parse(json: string): unknown {
  try {
    return JSON.parse(json);
  } catch {
    const fixed = repairJson(json);
    return fixed.ok ? fixed.value : undefined;
  }
}

/** The balanced JSON object or array starting at `from` (string-aware), or undefined when it does not close. */
function balanced(text: string, from: number): string | undefined {
  const open = text[from];
  if (open !== '{' && open !== '[') {
    return undefined;
  }
  let depth = 0;
  let inStr = false;
  for (let i = from; i < text.length; i++) {
    const ch = text[i];
    if (inStr) {
      if (ch === '\\') {
        i++;
      } else if (ch === '"') {
        inStr = false;
      }
    } else if (ch === '"') {
      inStr = true;
    } else if (ch === '{' || ch === '[') {
      depth++;
    } else if ((ch === '}' || ch === ']') && --depth === 0) {
      return text.slice(from, i + 1);
    }
  }
  return undefined;
}

function schemaProps(tools: readonly ToolDefinition[] | undefined, name: string): Record<string, { type?: unknown }> {
  const props = tools?.find((t) => t.name === name)?.parameters?.properties;
  return (props && typeof props === 'object' ? props : {}) as Record<string, { type?: unknown }>;
}

/** A Qwen XML parameter value: text for string parameters (one surrounding newline removed), else parsed JSON when it parses. */
function xmlValue(raw: string, schema: { type?: unknown } | undefined): unknown {
  const v = raw.replace(/^\r?\n/, '').replace(/\r?\n$/, '');
  if (schema?.type === 'string') {
    return v;
  }
  const t = v.trim();
  if (/^(?:-?\d+(?:\.\d+)?|true|false|null)$/.test(t) || /^[[{]/.test(t)) {
    const parsed = parse(t);
    if (parsed !== undefined) {
      return parsed;
    }
  }
  return v;
}
