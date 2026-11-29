import * as assert from 'assert';
import { ThinkTagSplitter } from '../providers/thinkTags';

/** Feeds `chunks` through a splitter and returns the merged thinking / text it produced. */
function run(chunks: string[]): { thinking: string; text: string } {
  const s = new ThinkTagSplitter();
  const out = { thinking: '', text: '' };
  for (const ev of [...chunks.flatMap((c) => s.push(c)), ...s.flush()]) {
    out[ev.type === 'thinking' ? 'thinking' : 'text'] += ev.text;
  }
  return out;
}

suite('LocalPilot think-tag splitting', () => {
  test('inline <think> reasoning streams as thinking, even with tags split across chunks', () => {
    assert.deepStrictEqual(run(['<think>plan it</think>\n\nAnswer']), { thinking: 'plan it', text: 'Answer' });
    assert.deepStrictEqual(run(['\n<thi', 'nk>step 1, ', 'step 2</th', 'ink>', 'Done.']), { thinking: 'step 1, step 2', text: 'Done.' });
  });

  test('ordinary replies and later mentions of the tag pass through untouched', () => {
    assert.deepStrictEqual(run(['Hello ', 'world']), { thinking: '', text: 'Hello world' });
    assert.deepStrictEqual(run(['Use `<think>` tags', ' like this']), { thinking: '', text: 'Use `<think>` tags like this' });
    assert.deepStrictEqual(run(['<', 'b>bold</b>']), { thinking: '', text: '<b>bold</b>' });
  });

  test('an unterminated <think> stays reasoning; thinking is emitted before the closing tag arrives', () => {
    assert.deepStrictEqual(run(['<think>still going']), { thinking: 'still going', text: '' });
    const s = new ThinkTagSplitter();
    const early = s.push('<think>a long chain of thought');
    assert.ok(early.some((e) => e.type === 'thinking' && e.text.length > 0), 'streams before </think>');
  });

  test('a bare </think> (the opening tag was in the chat template) turns the text before it into thinking, even split across chunks', () => {
    assert.deepStrictEqual(run(['Okay, the user wants', ' a fix. Let me look.</th', 'ink>\n\nHere is the fix.']), { thinking: 'Okay, the user wants a fix. Let me look.', text: 'Here is the fix.' });
    assert.deepStrictEqual(run(['Reasoning…', '</think>', 'Answer']), { thinking: 'Reasoning…', text: 'Answer' });
  });

  test('the probe is bounded and ends early for answer-like text; a quoted tag is a mention; probeChars 0 and separate reasoning turn it off', () => {
    const long = 'x'.repeat(1600);
    const s = new ThinkTagSplitter();
    assert.deepStrictEqual(s.push(long), [{ type: 'text', text: long }], 'released once past the bound');
    assert.deepStrictEqual(s.push('then </think> later'), [{ type: 'text', text: 'then </think> later' }], 'too late to relabel');
    const fence = new ThinkTagSplitter();
    assert.deepStrictEqual(fence.push('Here:\n```ts\nx\n'), [{ type: 'text', text: 'Here:\n```ts\nx\n' }], 'a code fence is an answer');
    assert.deepStrictEqual(run(['Write `</think>` to close it.']), { thinking: '', text: 'Write `</think>` to close it.' });
    const off = new ThinkTagSplitter({ probeChars: 0 });
    assert.deepStrictEqual(off.push('Hello'), [{ type: 'text', text: 'Hello' }], 'no probe: streams at once');
    const sep = new ThinkTagSplitter();
    assert.deepStrictEqual(sep.push('Held'), []);
    assert.ok(sep.probing);
    assert.deepStrictEqual(sep.separateReasoning(), [{ type: 'text', text: 'Held' }]);
    assert.deepStrictEqual(sep.push(' more'), [{ type: 'text', text: ' more' }]);
  });
});
