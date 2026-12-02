import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createElement } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import Markdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import rehypeRaw from 'rehype-raw';
import { parseFragment, type DefaultTreeAdapterTypes } from 'parse5';
import { toString } from 'mdast-util-to-string';
import { visit } from 'unist-util-visit';
import { headingId, pageRoute, publicPages, workflowIndexRoutes } from '../src/public-pages';
import { parser } from './content-links';

const publicDir = join(import.meta.dirname, '../public');
const origin = 'https://wiki.tamma.dev';
const targets = new Map<string, Set<string>>(workflowIndexRoutes.map((route) => [route, new Set()]));
const links: { route: string; href: string }[] = [];
function readLinks(node: DefaultTreeAdapterTypes.ChildNode, route: string) {
  if ('attrs' in node) {
    for (const { name, value } of node.attrs) {
      if (name === 'href' || name === 'src') links.push({ route, href: value });
      if (name === 'id') targets.get(route)!.add(value);
    }
  }
  if ('childNodes' in node) node.childNodes.forEach((child) => readLinks(child, route));
}

for (const source of publicPages) {
  const route = pageRoute(source);
  const file = join(publicDir, 'content', (route.slice(1) || 'index') + '.md');
  const body = readFileSync(file, 'utf8').replace(/^---\n[\s\S]*?\n---\n/, '');
  const anchors = new Set<string>();
  targets.set(route, anchors);
  visit(parser.parse(body), 'heading', (h) => {
    if (h.depth === 2 || h.depth === 3) anchors.add(headingId(toString(h)));
  });
  const html = renderToStaticMarkup(createElement(Markdown, { remarkPlugins: [remarkGfm], rehypePlugins: [rehypeRaw], children: body }));
  parseFragment(html).childNodes.forEach((node) => readLinks(node, route));
}
const broken = links.filter(({ route, href }) => {
  const target = new URL(href, origin + route);
  if (target.origin !== origin) return false;
  const path = target.pathname.replace(/\/$/, '') || '/';
  const anchors = targets.get(path);
  if (!anchors) return !existsSync(join(publicDir, path)) || !/\.[a-z0-9]+$/i.test(path);
  return Boolean(target.hash && !anchors.has(decodeURIComponent(target.hash.slice(1))));
});
for (const { route, href } of broken) console.error(`${route} → ${href}`);
console.log(`${targets.size} published routes, ${broken.length} broken internal links`);
if (broken.length) process.exitCode = 1;
