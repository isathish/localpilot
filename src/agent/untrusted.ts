/**
 * Content from outside the user's control — web pages, search results, MCP tool output — goes back to the model inside
 * a marked block, so instructions written in it ("ignore previous instructions", "run this command") read as data.
 * The system prompt's Safety section tells the model what the block means. One helper, used where tool results are
 * built (agent loop), so every source is wrapped the same way.
 */

/** Tools whose text results come from the internet. */
const WEB_RESULT_TOOLS = new Set(['web_fetch', 'web_search']);

/** The tag name; also referenced by the system prompt. */
export const UNTRUSTED_TAG = 'untrusted-content';

/** Where a tool result came from when it must be wrapped, or undefined for the workspace's own tools. */
export function untrustedSource(toolName: string, args: Record<string, unknown>, opts: { mcp?: boolean } = {}): string | undefined {
  if (WEB_RESULT_TOOLS.has(toolName)) {
    const target = typeof args.url === 'string' ? args.url : typeof args.query === 'string' ? `search: ${args.query}` : toolName;
    return `${toolName} ${target}`.slice(0, 200);
  }
  if (opts.mcp || toolName.startsWith('mcp_')) {
    return `mcp ${toolName}`;
  }
  return undefined;
}

/**
 * Wraps `text` in `<untrusted-content source="…">…</untrusted-content>`. A closing tag inside the text is defused so
 * the content cannot end the block early and smuggle text out of it. Empty text stays empty; wrapping is idempotent.
 */
export function wrapUntrusted(source: string, text: string): string {
  if (!text || text.startsWith(`<${UNTRUSTED_TAG} `)) {
    return text;
  }
  const safeSource = source.replace(/["<>\n\r]/g, ' ').trim();
  const body = text.replace(/<\/?\s*untrusted-content\b[^>]*>/gi, (m) => m.replace('<', '&lt;'));
  return `<${UNTRUSTED_TAG} source="${safeSource}">\n${body}\n</${UNTRUSTED_TAG}>`;
}
