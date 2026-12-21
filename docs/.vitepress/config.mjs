// The website. The same Markdown files are shown inside the web app (src/TopFeed.Host/Docs).
// Sections and page order come from ../nav.json, a page's title from its first heading.
import fs from 'node:fs';
import path from 'node:path';

const root = path.resolve(import.meta.dirname, '..');
const repository = 'https://github.com/eliasthecactus/topfeed';
const base = process.env.DOCS_BASE || '/topfeed/';
const nav = JSON.parse(fs.readFileSync(path.join(root, 'nav.json'), 'utf8'));
const titleOf = (page) => /^#\s+(.+)$/m.exec(fs.readFileSync(path.join(root, `${page}.md`), 'utf8'))[1].trim();
const link = (page) => (page === 'index' ? '/' : `/${page}`);

/** The same rule as DocsLibrary.Slug, so that a link to a section works on the website and in the app. */
const slugify = (text) => text.normalize('NFKD').toLowerCase().replace(/[^a-z0-9_\s-]/g, '').trim().replace(/[\s-]+/g, '-');

export default {
  title: 'TopFeed',
  description: 'Documentation of TopFeed, which keeps the assets in TOPdesk in line with what your device sources report',
  lang: 'en',
  base,
  cleanUrls: true,
  lastUpdated: true,
  srcExclude: ['node_modules/**'],
  head: [['link', { rel: 'icon', type: 'image/svg+xml', href: `${base}favicon.svg` }]],
  // The app's own static files: its icon and its copy of the diagram library.
  vite: { publicDir: path.resolve(root, '../src/TopFeed.Host/wwwroot') },
  markdown: {
    anchor: { slugify },
    toc: { slugify },
    // Text in braces, such as {name} in an address, is text and not an attribute.
    attrs: { disable: true },
    config(md) {
      md.renderer.rules.code_inline = (tokens, idx, _options, _env, self) => `<code v-pre${self.renderAttrs(tokens[idx])}>${md.utils.escapeHtml(tokens[idx].content)}</code>`;
      const fence = md.renderer.rules.fence;
      md.renderer.rules.fence = (tokens, idx, ...rest) => (tokens[idx].info.trim() === 'mermaid'
        ? `<Diagram code="${encodeURIComponent(tokens[idx].content)}" />`
        : fence(tokens, idx, ...rest));
    },
  },
  themeConfig: {
    logo: '/favicon.svg',
    nav: nav.filter((s) => s.pages[0] !== 'index').map((s) => ({ text: s.title, link: link(s.pages[0]), activeMatch: `^/${s.pages[0].split('/')[0]}/` })),
    sidebar: nav.map((s) => ({ text: s.title, collapsed: false, items: s.pages.map((p) => ({ text: titleOf(p), link: link(p) })) })),
    outline: [2, 3],
    search: { provider: 'local' },
    socialLinks: [{ icon: 'github', link: repository }],
    editLink: { pattern: `${repository}/edit/main/docs/:path`, text: 'Edit this page on GitHub' },
  },
  /** Pages at the addresses the website had before: they lead to the new page, and to the section when one was named. */
  buildEnd({ outDir }) {
    const moved = JSON.parse(fs.readFileSync(path.join(root, '.vitepress/redirects.json'), 'utf8'));
    const url = (target) => { const [page, hash] = target.split('#'); return `${base}${page}.html${hash ? `#${hash}` : ''}`; };
    for (const [old, targets] of Object.entries(moved)) {
      const map = Object.fromEntries(Object.entries(targets).map(([id, target]) => [id, url(target)]));
      const html = `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>This page has moved</title>
<meta name="robots" content="noindex">
<noscript><meta http-equiv="refresh" content="0; url=${map['']}"></noscript>
<script>const m = ${JSON.stringify(map)}; location.replace(m[decodeURIComponent(location.hash.slice(1))] || m['']);</script>
</head>
<body><p>This page has moved <a href="${map['']}">here</a>.</p></body>
</html>
`;
      fs.mkdirSync(path.join(outDir, old), { recursive: true });
      fs.writeFileSync(path.join(outDir, old, 'index.html'), html);
    }
  },
};
