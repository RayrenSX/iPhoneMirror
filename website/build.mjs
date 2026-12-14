import { copyFile, mkdir, readFile, writeFile } from 'node:fs/promises';
import { join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createHash } from 'node:crypto';
import { parseArgs } from 'node:util';
import { handbook, topics } from './handbook.mjs';
import { languages } from './content.mjs';

const { values } = parseArgs({
  options: { out: { type: 'string' }, origin: { type: 'string' } },
});

const source = fileURLToPath(new URL('.', import.meta.url));
const repo = resolve(source, '..');
const output = resolve(values.out ?? join(repo, 'outputs/iPhoneMirror-main/website'));
const repository = 'https://github.com/RayrenSX/iPhoneMirror';
const template = await readFile(join(source, 'page.html'), 'utf8');
const css = await readFile(join(source, 'site.css'), 'utf8');
const javascript = await readFile(join(source, 'site.js'));
const version = data => createHash('sha256').update(data).digest('hex').slice(0, 12);
const assetVersions = { cssVersion: version(css), jsVersion: version(javascript) };
const templates = Object.fromEntries(await Promise.all(['home', 'docs', 'support'].map(async (name) =>
  [name, await readFile(join(source, name + '.html'), 'utf8')])));
const origin = values.origin ? new URL(values.origin) : null;

if (origin && (!['http:', 'https:'].includes(origin.protocol) || origin.href !== `${origin.origin}/`)) {
  throw new Error('--origin must be an HTTP(S) site origin, for example https://example.com');
}

function escapeHtml(value) {
  return String(value)
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

function languagePath(language) {
  return language.path ? `${language.path}/` : '';
}

function metadataFor(language, suffix) {
  if (!origin) return '';

  const page = escapeHtml(new URL(languagePath(language) + suffix, origin).href);
  const alternates = languages.map((alternate) =>
    `<link rel="alternate" hreflang="${alternate.lang}" href="${escapeHtml(new URL(languagePath(alternate) + suffix, origin).href)}">`);
  return [
    `<link rel="canonical" href="${page}">`,
    ...alternates,
    `<link rel="alternate" hreflang="x-default" href="${escapeHtml(new URL(suffix, origin).href)}">`,
    `<meta property="og:url" content="${page}">`,
    `<meta property="og:image" content="${escapeHtml(new URL('assets/mirract.png', origin).href)}">`,
  ].join('\n  ');
}

function render(language, section) {
  const book = handbook[language.lang];
  const homeUrl = section === 'home' ? './' : '../';
  const suffix = section === 'home' ? '' : section + '/';
  const base = '../'.repeat(Number(Boolean(language.path)) + Number(Boolean(suffix))) || './';
  const icon = (id) => `<svg class="icon${['windows', 'github'].includes(id) ? ' icon-solid' : ''}" aria-hidden="true"><use href="${base}assets/icons.svg#${id}"></use></svg>`;
  const menu = languages.map((item) => {
    const current = item === language ? ' aria-current="page"' : '';
    return `<li><a href="${base}${languagePath(item)}${suffix}" lang="${item.lang}" hreflang="${item.lang}"${current}>${escapeHtml(item.name)}</a></li>`;
  }).join('\n            ');
  const featureIcons = ['mirroring', 'control', 'record'];
  const cards = language.cards.map(([title, body], index) => `
          <article class="feature-card">
            <span class="feature-icon">${icon(featureIcons[index])}</span>
            <div><h3>${escapeHtml(title)}</h3><p>${escapeHtml(body)}</p></div>
          </article>`).join('');

  const values = {
    ...assetVersions,
    ...Object.fromEntries(Object.entries(language).map(([key, value]) => [key, escapeHtml(value)])),
    ...Object.fromEntries(Object.entries(book).filter(([, value]) => typeof value === 'string').map(([key, value]) => [key, escapeHtml(value)])),
    title: escapeHtml(section === 'home' ? language.title : (section === 'docs' ? language.guide : book.support) + ' · Mirract'),
    description: escapeHtml(section === 'home' ? language.description : section === 'docs' ? book.intro : book.supportIntro),
    base, homeUrl,
    guideUrl: homeUrl + 'docs/', supportUrl: homeUrl + 'support/',
    docsCurrent: section === 'docs' ? ' aria-current="page"' : '',
    supportCurrent: section === 'support' ? ' aria-current="page"' : '',
    repository,
    metadata: metadataFor(language, suffix),
    menu,
    cards,
    ...Object.fromEntries(['external', 'download', 'globe', 'chevron', 'windows', 'usb', 'wifi', 'book', 'arrow', 'phone'].map((id) => [`${id}Icon`, icon(id)])),
  };
  if (section === 'docs') {
    values.topicLinks = topics.map(([id, glyph]) => `<a href="#${id}">${icon(glyph)} ${escapeHtml(book.docs[id][0])}</a>`).join('');
    values.chapters = topics.map(([id]) => {
      const [title, lead, ...steps] = book.docs[id];
      const content = id === 'help'
        ? steps.map(([q, a]) => `<details><summary>${escapeHtml(q)}</summary><p>${escapeHtml(a)}</p></details>`).join('')
        : `<ol>${steps.map(step => `<li>${escapeHtml(step)}</li>`).join('')}</ol>`;
      const download = id === 'install' ? `<a class="text-link" href="${repository}/releases">${escapeHtml(language.releases)} ${icon('external')}</a>` : '';
      return `<section class="chapter" id="${id}"><h2>${escapeHtml(title)}</h2><p>${escapeHtml(lead)}</p>${content}${download}</section>`;
    }).join('');
  }
  if (section === 'support') {
    const methods = language.lang.startsWith('zh') ? ['wechat', 'alipay', 'paypal'] : ['paypal', 'wechat', 'alipay'];
    values.paymentCards = methods.map(method => {
      const name = method === 'paypal' ? 'PayPal' : escapeHtml(book[method]);
      const file = base + 'assets/' + method + '.png';
      const link = method === 'paypal'
        ? `<a class="button button-primary" href="https://www.paypal.com/ncp/payment/MHQNH9KXR7WNS">${escapeHtml(book.paypal)} ${icon('external')}</a>`
        : `<a class="button button-outline" download href="${file}">${icon('download')} ${escapeHtml(book.save)}</a>`;
      return `<article class="payment-card"><h2>${name}</h2><a href="${file}"><img src="${file}" alt="${name} ${escapeHtml(book.qr)}"></a>${link}${method === 'paypal' ? `<small>${escapeHtml(book.currency)}</small>` : ''}</article>`;
    }).join('');
  }
  function fill(markup) {
    return markup.replace(/\{\{(\w+)\}\}/g, (_, key) => {
      if (!Object.hasOwn(values, key)) throw new Error(`Missing template value ${key}`);
      return values[key];
    });
  }
  values.body = fill(templates[section]);
  return fill(template);
}

await mkdir(join(output, 'assets'), { recursive: true });
await Promise.all([
  writeFile(join(output, 'site.css'), css),
  writeFile(join(output, 'site.js'), javascript),
  copyFile(join(source, 'icons.svg'), join(output, 'assets/icons.svg')),
  copyFile(join(repo, 'src/App/Assets/mirract.png'), join(output, 'assets/mirract.png')),
  copyFile(join(repo, 'docs/images/user-guide/mirract-usb-live.png'), join(output, 'assets/mirract-usb-live.png')),
  ...['wechat', 'alipay', 'paypal'].map(name => copyFile(join(repo, 'src/App/Assets/Donation', name + '.png'), join(output, 'assets', name + '.png'))),
  ...languages.flatMap(language => ['home', 'docs', 'support'].map(async section => {
    const directory = join(output, language.path, section === 'home' ? '' : section);
    await mkdir(directory, { recursive: true });
    await writeFile(join(directory, 'index.html'), render(language, section));
  })),
]);

console.log(`Mirract website (${languages.length} languages): ${output}`);
