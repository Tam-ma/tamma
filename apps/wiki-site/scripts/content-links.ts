import { posix } from 'node:path';
import { unified } from 'unified';
import remarkParse from 'remark-parse';
import remarkGfm from 'remark-gfm';
import { toString } from 'mdast-util-to-string';
import { visit } from 'unist-util-visit';
import { pageRoute, publicPages, workflowIndexRoutes } from '../src/public-pages';

export const parser = unified().use(remarkParse).use(remarkGfm);
const routes = new Map<string, string>(publicPages.map((name) => [name.toLowerCase(), pageRoute(name)]));
for (const route of workflowIndexRoutes) routes.set(route.slice(1), route);

// Edit only actual links, leaving examples, tables and surrounding Markdown intact.
export function transformLinks(markdown: string, source: string, wikiSources: Set<string>): string {
  const tree = parser.parse(markdown);
  const edits: { start: number; end: number; text: string }[] = [];
  const definitions = new Map<string, string>();
  visit(tree, 'definition', (node) => { definitions.set(node.identifier, node.url); });
  visit(tree, (node) => {
    if (node.type !== 'link' && node.type !== 'linkReference') return;
    const url = node.type === 'link' ? node.url : definitions.get(node.identifier);
    if (!url || /^(?:[a-z][\w+.-]*:|\/\/|#)/i.test(url)) return;
    const [, path, suffix] = /^([^?#]*)(.*)$/.exec(url)!;
    const stem = path.replace(/^\//, '').replace(/\/$/, '').replace(/\.md$/i, '').toLowerCase();
    const relative = posix.join(posix.dirname(source.toLowerCase()), stem);
    // Try the link relative to the page, then from its wiki's root, then from the site root.
    const wiki = /^(saas|desktop)\//.exec(source.toLowerCase())?.[1];
    const keys = [relative, ...(wiki ? [posix.join(wiki, stem)] : []), stem];
    const key = keys.find((candidate) => routes.has(candidate));
    const route = key && routes.get(key);
    const isPrivate = keys.some((candidate) => wikiSources.has(candidate))
      || /^(?:\.\.\/)*(?:docs\/stories|stories)(?:\/|$)/i.test(stem);
    if (!route && !isPrivate) return; // Unknown destinations must fail validation.
    const start = node.position!.start.offset!;
    const end = node.position!.end.offset!;
    const label = markdown.slice(node.children[0]?.position?.start.offset ?? start + 1,
      node.children.at(-1)?.position?.end.offset ?? end - 1);
    const title = node.type === 'link' && node.title ? ' ' + JSON.stringify(node.title) : '';
    edits.push({ start, end, text: route ? `[${label}](${route}${suffix}${title})` : toString(node) });
  });
  for (const { start, end, text } of edits.reverse()) {
    markdown = markdown.slice(0, start) + text + markdown.slice(end);
  }
  return markdown;
}
