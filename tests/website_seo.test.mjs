import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const build = fileURLToPath(new URL('../website/build.mjs', import.meta.url));
const origin = 'https://example.org/';

async function render(t, ...args) {
  const out = await mkdtemp(join(tmpdir(), 'mirract-test-'));
  t.after(() => rm(out, { recursive: true, force: true }));
  execFileSync(process.execPath, [build, '--out', out, ...args]);
  return path => readFile(join(out, path), 'utf8');
}

test('sitemap, canonical URLs, translations and structured data agree', async t => {
  const read = await render(t, '--origin', origin);
  assert.equal(await read('robots.txt'), `User-agent: *\nAllow: /\n\nSitemap: ${origin}sitemap.xml\n`);
  const map = await read('sitemap.xml');
  const urls = [...map.matchAll(/<loc>([^<]+)<\/loc>/g)].map(m => m[1]);
  const paths = { 'zh-CN': '', 'zh-Hant': 'zh-hant/', en: 'en/', ja: 'ja/' };
  assert.equal(urls.length, 12);
  for (const [lang, path] of Object.entries(paths)) {
    for (const suffix of ['', 'docs/', 'support/']) {
      const url = origin + path + suffix;
      assert.ok(urls.includes(url));
      const page = await read(path + suffix + 'index.html');
      assert.doesNotMatch(page, /site-verification/);
      assert.ok(page.includes(`<link rel="canonical" href="${url}">`));
      assert.doesNotMatch(page, /noindex|nofollow/i);
      for (const [code, prefix] of Object.entries({ ...paths, 'x-default': '' })) {
        assert.ok(page.includes(`hreflang="${code}" href="${origin + prefix + suffix}"`));
      }
      const graph = JSON.parse(page.match(/<script type="application\/ld\+json">(.+?)<\/script>/s)[1])['@graph'];
      const entity = graph.at(-1);
      assert.equal(entity.url, url);
      assert.equal(entity.inLanguage, lang);
      assert.equal(entity['@type'], suffix === 'docs/' ? 'TechArticle' : suffix ? 'WebPage' : 'SoftwareApplication');
      if (url === origin) assert.equal(graph[0]['@type'], 'WebSite');
    }
  }
});

test('Baidu and 360 verification are restricted to the production homepage', async t => {
  const read = await render(t, '--origin', 'https://mirract.cn');
  const home = await read('index.html');
  assert.match(home, /<meta name="baidu-site-verification" content="[^"]+"/);
  assert.match(home, /<meta name="360-site-verification" content="[a-f0-9]{32}"/);
  for (const page of ['docs/index.html', 'en/index.html', 'support/index.html']) {
    assert.doesNotMatch(await read(page), /site-verification/);
  }
});

test('a fresh local preview does not advertise the production site', async t => {
  const read = await render(t);
  assert.doesNotMatch(await read('index.html'), /rel="canonical"|application\/ld\+json/);
  for (const name of ['robots.txt', 'sitemap.xml']) await assert.rejects(read(name), { code: 'ENOENT' });
});
