import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';

const script = await readFile(new URL('../website/site.js', import.meta.url), 'utf8');

for (const [name, body, expected] of [
  ['mainland', 'colo=ABC\r\nloc=CN\r\n', true],
  ['other country', 'loc=US', false],
  ['Hong Kong', 'loc=HK', false],
  ['unrelated response', 'otherloc=CN', false],
  ['HTTP error', 'loc=CN', false],
  ['offline', null, false],
  ['local file', null, false],
]) {
  test(name, async () => {
    const local = name === 'local file';
    const links = [{ hidden: true }, { hidden: true }];
    const calls = [];
    const document = {
      links: [], addEventListener() {},
      querySelector: () => ({ addEventListener() {} }),
      querySelectorAll: selector => selector === '[data-cn]' ? links : [],
    };
    await runInNewContext(script, {
      document, location: { protocol: local ? 'file:' : 'https:' }, AbortSignal,
      async fetch(url) {
        calls.push(url);
        if (!body) throw new Error('offline');
        return { ok: name !== 'HTTP error', text: async () => body };
      },
    });
    assert.deepEqual(calls, local ? [] : ['/cdn-cgi/trace']);
    assert.ok(links.every(link => link.hidden === !expected));
  });
}
