import { JsonSchema, ToolDefinition } from '../types';

/**
 * Which tool-schema dialect a request goes to. `openai`: OpenAI and most OpenAI-compatible clouds. `anthropic`: the
 * Messages API. `gemini`: Gemini's OpenAPI subset (through its OpenAI-compatible endpoint or a gateway). `local`:
 * Ollama, llama.cpp, vLLM, LM Studio… whose chat templates and grammar builders read only plain JSON Schema.
 */
export type SchemaFamily = 'openai' | 'anthropic' | 'gemini' | 'local';

export interface SanitizedSchema {
  schema: JsonSchema;
  /** What was changed, in words (logged for MCP tools). */
  repairs: string[];
  /** The schema cannot be turned into an object schema: the tool must not be offered. */
  error?: string;
}

type Obj = Record<string, unknown>;

/** Nesting below this is replaced by an open schema: deep schemas break grammar builders and bloat the prompt. */
export const MAX_SCHEMA_DEPTH = 8;

const META_KEYS = ['$schema', '$id', '$comment', '$defs', 'definitions', '$anchor', '$dynamicAnchor', '$vocabulary'];
/** Keywords Gemini's schema subset accepts; everything else is dropped for it. */
const GEMINI_KEYS = new Set(['type', 'format', 'description', 'nullable', 'enum', 'items', 'properties', 'required', 'minItems', 'maxItems', 'minimum', 'maximum', 'anyOf', 'title', 'minLength', 'maxLength', 'pattern', 'propertyOrdering']);
const TYPES = new Set(['object', 'array', 'string', 'number', 'integer', 'boolean', 'null']);

const isObj = (v: unknown): v is Obj => !!v && typeof v === 'object' && !Array.isArray(v);

/**
 * Normalizes one tool's parameter schema for a provider family: the top level becomes `{type: object, properties}`,
 * meta keywords go, local `$ref`s are inlined (cycles and remote refs become open schemas), arrays get `items`, type
 * lists become one type (Gemini: plus `nullable`), `required` only names real properties, nesting is capped, and Gemini
 * keeps only its OpenAPI subset with string enums. Never mutates the input.
 */
export function sanitizeToolSchema(input: unknown, family: SchemaFamily): SanitizedSchema {
  const repairs: string[] = [];
  if (input === undefined || input === null) {
    return { schema: { type: 'object', properties: {} }, repairs: ['no schema: no parameters'] };
  }
  if (!isObj(input)) {
    return { schema: { type: 'object', properties: {} }, repairs, error: `the input schema is ${Array.isArray(input) ? 'an array' : `a ${typeof input}`}, not an object` };
  }
  const root = input;
  const defs: Obj = { ...(isObj(root.definitions) ? root.definitions : {}), ...(isObj(root.$defs) ? root.$defs : {}) };
  const note = (r: string) => {
    if (!repairs.includes(r)) {
      repairs.push(r);
    }
  };

  const resolveRef = (ref: string, seen: string[]): Obj | undefined => {
    const m = /^#\/(?:\$defs|definitions)\/(.+)$/.exec(ref);
    if (!m) {
      // `#` (the whole schema, i.e. recursion) and remote refs are not inlined.
      return undefined;
    }
    const target = m[1].split('/').reduce<unknown>((o, k) => (isObj(o) ? o[decodeURIComponent(k.replace(/~1/g, '/').replace(/~0/g, '~'))] : undefined), defs);
    return isObj(target) && !seen.includes(ref) ? target : undefined;
  };

  const open = (description?: string): Obj => {
    // An open schema: anything goes. Gemini needs a type on every schema.
    const out: Obj = family === 'gemini' ? { type: 'string' } : {};
    if (description) {
      out.description = description;
    }
    return out;
  };

  const walk = (node: unknown, depth: number, seen: string[]): Obj => {
    if (node === true || node === undefined) {
      return open();
    }
    if (!isObj(node)) {
      note('replaced a non-object sub-schema');
      return open();
    }
    let s: Obj = node;
    if (typeof s.$ref === 'string') {
      const ref = s.$ref;
      const target = resolveRef(ref, seen);
      const { $ref: _ref, ...rest } = s;
      if (!target) {
        note(`dropped ${ref.startsWith('#') ? 'a recursive or missing' : 'a remote'} $ref`);
        return walk({ ...open(typeof rest.description === 'string' ? rest.description : undefined), ...rest }, depth, seen);
      }
      note('inlined $ref');
      return walk({ ...target, ...rest }, depth, [...seen, ref]);
    }
    if (depth > MAX_SCHEMA_DEPTH) {
      note(`capped nesting at ${MAX_SCHEMA_DEPTH} levels`);
      return family === 'gemini' ? { type: 'object' } : open(typeof s.description === 'string' ? s.description : undefined);
    }
    s = { ...s };
    for (const k of META_KEYS) {
      if (k in s) {
        delete s[k];
        note(`dropped ${k}`);
      }
    }
    // allOf: merged into one schema (properties and required united).
    if (Array.isArray(s.allOf)) {
      const parts = s.allOf.map((p) => walk(p, depth, seen));
      delete s.allOf;
      for (const p of parts) {
        const { properties, required, ...rest } = p;
        s = { ...rest, ...s };
        if (isObj(properties)) {
          s.properties = { ...(isObj(s.properties) ? s.properties : {}), ...properties };
        }
        if (Array.isArray(required)) {
          s.required = [...new Set([...(Array.isArray(s.required) ? s.required : []), ...required])];
        }
      }
      note('merged allOf');
    }
    if (Array.isArray(s.oneOf) && !Array.isArray(s.anyOf)) {
      s.anyOf = s.oneOf;
      delete s.oneOf;
      if (family === 'gemini' || family === 'local') {
        note('oneOf → anyOf');
      }
    }
    let nullable = false;
    if (Array.isArray(s.anyOf)) {
      const branches = s.anyOf.filter((b) => !(isObj(b) && b.type === 'null'));
      nullable = branches.length < s.anyOf.length;
      if (family === 'local' || branches.length <= 1) {
        // Local templates and grammar builders read one type per property: the first real branch wins.
        delete s.anyOf;
        const first = branches.length ? walk(branches[0], depth, seen) : open();
        s = { ...first, ...s, ...(typeof s.description === 'string' ? {} : typeof first.description === 'string' ? { description: first.description } : {}) };
        if (branches.length > 1) {
          note('anyOf → first branch');
        }
      } else {
        s.anyOf = branches.map((b) => walk(b, depth + 1, seen));
      }
    }
    if (Array.isArray(s.type)) {
      const types = s.type.filter((t): t is string => typeof t === 'string' && TYPES.has(t));
      const real = types.filter((t) => t !== 'null');
      nullable ||= real.length < types.length;
      s.type = real[0] ?? 'string';
      note('type list → one type');
    } else if (typeof s.type === 'string' && !TYPES.has(s.type)) {
      note(`unknown type "${s.type}" → string`);
      s.type = 'string';
    }
    if ('const' in s) {
      if (!Array.isArray(s.enum)) {
        s.enum = [s.const];
      }
      delete s.const;
      note('const → enum');
    }
    if (Array.isArray(s.enum)) {
      const values = s.enum.filter((v) => v !== null);
      nullable ||= values.length < s.enum.length;
      if (family === 'gemini') {
        s.enum = [...new Set(values.map((v) => (typeof v === 'string' ? v : JSON.stringify(v))))];
        if (s.type !== 'string') {
          note('enum values → strings');
        }
        s.type = 'string';
      } else {
        s.enum = values;
      }
      if (!(s.enum as unknown[]).length) {
        delete s.enum;
      }
    }
    if (s.type === undefined && !Array.isArray(s.anyOf)) {
      if (isObj(s.properties)) {
        s.type = 'object';
      } else if ('items' in s) {
        s.type = 'array';
      } else if (Array.isArray(s.enum)) {
        const kinds = new Set((s.enum as unknown[]).map((v) => typeof v));
        s.type = kinds.size === 1 && kinds.has('number') ? 'number' : kinds.size === 1 && kinds.has('boolean') ? 'boolean' : 'string';
      } else if (family === 'gemini') {
        s.type = 'string';
        note('gave an untyped schema a type');
      }
    }
    if (s.type === 'object' || isObj(s.properties)) {
      const props = isObj(s.properties) ? s.properties : {};
      s.properties = Object.fromEntries(Object.entries(props).map(([k, v]) => [k, walk(v, depth + 1, seen)]));
      if (Array.isArray(s.required)) {
        const req = s.required.filter((r): r is string => typeof r === 'string' && r in (s.properties as Obj));
        if (req.length !== s.required.length) {
          note('dropped required names that are not properties');
        }
        if (req.length) {
          s.required = [...new Set(req)];
        } else {
          delete s.required;
        }
      } else if (s.required !== undefined) {
        delete s.required;
      }
      if (isObj(s.additionalProperties)) {
        s.additionalProperties = walk(s.additionalProperties, depth + 1, seen);
      }
    }
    if (s.type === 'array') {
      if (Array.isArray(s.items)) {
        // Tuple form: the first item schema stands for all.
        s.items = s.items.length ? walk(s.items[0], depth + 1, seen) : open();
        note('tuple items → one item schema');
      } else if (!isObj(s.items)) {
        s.items = open();
        note('gave an array items');
      } else {
        s.items = walk(s.items, depth + 1, seen);
      }
    }
    if (family === 'gemini') {
      for (const k of Object.keys(s)) {
        if (!GEMINI_KEYS.has(k)) {
          delete s[k];
          note(`dropped ${k} (not in Gemini's schema subset)`);
        }
      }
      if (typeof s.format === 'string' && !(s.type === 'string' && (s.format === 'enum' || s.format === 'date-time'))) {
        delete s.format;
        note('dropped format');
      }
      if (nullable) {
        s.nullable = true;
      }
    } else {
      for (const k of ['patternProperties', 'unevaluatedProperties', 'dependentSchemas', 'dependentRequired', 'if', 'then', 'else', 'not']) {
        if (k in s) {
          delete s[k];
          note(`dropped ${k}`);
        }
      }
    }
    return s;
  };

  let top = walk(root, 0, []);
  if (Array.isArray(top.anyOf)) {
    // A top level that is one of several objects (OpenAI rejects anyOf there): their properties, none required.
    const props: Obj = {};
    for (const b of top.anyOf) {
      if (isObj(b) && isObj(b.properties)) {
        Object.assign(props, b.properties);
      }
    }
    const { anyOf: _a, ...rest } = top;
    top = { ...rest, type: 'object', properties: { ...props, ...(isObj(rest.properties) ? rest.properties : {}) } };
    note('top-level anyOf → merged properties');
  }
  if (top.type !== 'object') {
    if (top.type === undefined || (isObj(top.properties) && top.type !== 'array')) {
      top.type = 'object';
      note('top level → type object');
    } else {
      return { schema: { type: 'object', properties: {} }, repairs, error: `the input schema's top-level type is "${String(top.type)}", not "object"` };
    }
  }
  if (!isObj(top.properties)) {
    top.properties = {};
  }
  delete top.nullable;
  if (family === 'gemini') {
    delete top.additionalProperties;
  }
  return { schema: top as unknown as JsonSchema, repairs };
}

/** Memoized per definition and family, so the same tool always sends the identical schema (prompt-cache friendly). */
const memo = new WeakMap<ToolDefinition, Map<SchemaFamily, ToolDefinition>>();

/** The tool definitions with their parameters sanitized for `family`. */
export function sanitizeTools(tools: readonly ToolDefinition[], family: SchemaFamily): ToolDefinition[] {
  return tools.map((t) => {
    let byFamily = memo.get(t);
    const hit = byFamily?.get(family);
    if (hit) {
      return hit;
    }
    const out: ToolDefinition = { ...t, parameters: sanitizeToolSchema(t.parameters, family).schema };
    if (!byFamily) {
      byFamily = new Map();
      memo.set(t, byFamily);
    }
    byFamily.set(family, out);
    return out;
  });
}

/** The schema family of an OpenAI-compatible request: Gemini by URL or model name, local servers, else OpenAI. */
export function openAiCompatFamily(baseUrl: string, model: string, remote: boolean): SchemaFamily {
  let host = '';
  try {
    host = new URL(baseUrl).hostname;
  } catch {
    /* no host */
  }
  if (host === 'generativelanguage.googleapis.com' || /(^|[/:-])gemini/i.test(model)) {
    return 'gemini';
  }
  return remote ? 'openai' : 'local';
}
