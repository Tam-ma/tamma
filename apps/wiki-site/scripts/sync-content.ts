import { execFileSync } from 'node:child_process';
import { copyFileSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import type { WorkflowDataset } from '@tamma/workflow-viewer';
import { pageRoute, publicPages, wikiOf, wikis } from '../src/public-pages';
import { transformLinks } from './content-links';

const site = join(import.meta.dirname, '..');
const root = join(site, '../..');
const wikiDir = join(root, 'wiki');
const output = join(site, 'public/content');
rmSync(output, { recursive: true, force: true });
mkdirSync(output, { recursive: true });

// The names of unpublished sources are used only to turn their links into text.
const wikiSources = new Set(readdirSync(wikiDir, { recursive: true, encoding: 'utf8' })
  .filter((file) => file.endsWith('.md'))
  .map((file) => file.replaceAll('\\', '/').slice(0, -3).toLowerCase()));

// `wiki` is null for shared pages, else the wiki the page belongs to.
const manifest: { path: string; title: string; section: string; wiki: string | null }[] =
  wikis.map((wiki) => ({ path: `/${wiki}/workflows`, title: 'Workflows', section: 'Pages', wiki }));
for (const name of publicPages) {
  const source = readFileSync(join(wikiDir, name + '.md'), 'utf8');
  const raw = source.replace(/^---\r?\n[\s\S]*?\n---\r?\n/, '');
  const heading = /^# (.+)$/m.exec(raw);
  const title = heading?.[1].trim() ?? /^title: "(.+)"$/m.exec(source)?.[1];
  if (!title) throw new Error(`Missing page title in ${name}`);
  const route = pageRoute(name);
  const file = join(output, (route === '/' ? 'index' : route.slice(1)) + '.md');
  mkdirSync(dirname(file), { recursive: true });
  const body = transformLinks((heading ? raw.replace(heading[0], '') : raw).trimStart(), name, wikiSources);
  writeFileSync(file, `---\ntitle: ${JSON.stringify(title)}\n---\n\n${body}`);
  const section = /^\/\w+\/epics\//.test(route) ? 'Epics' : /^\/\w+\/workflows\//.test(route) ? 'Workflows' : 'Pages';
  const wiki = wikiOf(route);
  // Home pages are reached from the header and the wiki switch, not the page list.
  if (route !== '/' && route !== `/${wiki}`) manifest.push({ path: route, title, section, wiki });
}
writeFileSync(join(output, 'manifest.json'), JSON.stringify(manifest, null, 2));

const metadata = join(site, 'public/workflows.json');
execFileSync(process.execPath, [join(root, 'packages/workflow-viewer/scripts/generate-metadata.js'), metadata], { cwd: root });
const dataset: WorkflowDataset = JSON.parse(readFileSync(metadata, 'utf8'));
const allowed = new Set<string>(publicPages.filter((name) => /(?:^|\/)Workflow-/.test(name)));
// Newer C# workflows can have a reviewed page before joining the inventory.
for (const page of allowed) {
  if (dataset.workflows.some((workflow) => workflow.wikiPage === page)) continue;
  const id = page.replace(/^.*Workflow-/, '').toLowerCase();
  const workflow = dataset.workflows.find((entry) => entry.id === id);
  if (workflow) workflow.wikiPage = page;
}
dataset.workflows = dataset.workflows.filter((w) => w.wikiPage && allowed.has(w.wikiPage));
// Brain flows have no graph here: their definitions live in the flow store, not in this repo.
const brainFlowPages = new Set([...allowed].filter((page) =>
  page.startsWith('desktop/') || page === 'saas/Workflow-Git-Commit-Push'));
// Every other published workflow page must show a diagram.
const withoutDiagram = [...allowed].filter((page) =>
  !brainFlowPages.has(page) && !dataset.workflows.some((w) => w.wikiPage === page
    && (w.nodes.length === 1 || w.edges.length > 0)));
if (withoutDiagram.length) throw new Error(`Workflow pages without a parsed C# graph: ${withoutDiagram.join(', ')}`);
const ids = new Set(dataset.workflows.map((w) => w.id));
for (const workflow of dataset.workflows) {
  for (const node of workflow.nodes) {
    if (node.subWorkflowId) node.subWorkflowResolves = ids.has(node.subWorkflowId);
  }
}
dataset.workflowCount = dataset.workflows.length;
dataset.inventoryCount = dataset.workflows.filter((w) => w.inInventory).length;
// Map positions are computed here, so readers never download the layout library.
writeFileSync(metadata, JSON.stringify(dataset));
execFileSync(process.execPath, [join(root, 'packages/workflow-viewer/scripts/add-layouts.js'), metadata], { cwd: root });
copyFileSync(join(root, 'packages/workflow-viewer/THIRD_PARTY_NOTICES.md'), join(site, 'public/third-party-notices.txt'));
