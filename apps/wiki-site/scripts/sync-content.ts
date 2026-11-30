import { execFileSync } from 'node:child_process';
import { mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import type { WorkflowDataset } from '@tamma/workflow-viewer';
import { pageRoute, publicPages } from '../src/public-pages';
import { transformLinks } from './content-links';

const site = join(import.meta.dirname, '..');
const root = join(site, '../..');
const wiki = join(root, 'wiki');
const output = join(site, 'public/content');
rmSync(output, { recursive: true, force: true });
mkdirSync(output, { recursive: true });

// The names of unpublished sources are used only to turn their links into text.
const wikiSources = new Set(readdirSync(wiki, { recursive: true, encoding: 'utf8' })
  .filter((file) => file.endsWith('.md'))
  .map((file) => file.replaceAll('\\', '/').slice(0, -3).toLowerCase()));

const manifest = [{ path: '/workflows', title: 'Workflows', section: 'Pages' }];
for (const name of publicPages) {
  const source = readFileSync(join(wiki, name + '.md'), 'utf8');
  const raw = source.replace(/^---\r?\n[\s\S]*?\n---\r?\n/, '');
  const heading = /^# (.+)$/m.exec(raw);
  const title = heading?.[1].trim() ?? /^title: "(.+)"$/m.exec(source)?.[1];
  if (!title) throw new Error(`Missing page title in ${name}`);
  const route = pageRoute(name);
  const file = join(output, (route === '/' ? 'index' : route.slice(1)) + '.md');
  mkdirSync(dirname(file), { recursive: true });
  const body = transformLinks((heading ? raw.replace(heading[0], '') : raw).trimStart(), name, wikiSources);
  writeFileSync(file, `---\ntitle: ${JSON.stringify(title)}\n---\n\n${body}`);
  const section = route.startsWith('/epics/') ? 'Epics' : route.startsWith('/workflows/') ? 'Workflows' : 'Pages';
  if (route !== '/') manifest.push({ path: route, title, section });
}
writeFileSync(join(output, 'manifest.json'), JSON.stringify(manifest, null, 2));

const metadata = join(site, 'public/workflows.json');
execFileSync(process.execPath, [join(root, 'packages/workflow-viewer/scripts/generate-metadata.js'), metadata], { cwd: root });
const dataset: WorkflowDataset = JSON.parse(readFileSync(metadata, 'utf8'));
const allowed = new Set<string>(publicPages.filter((name) => name.startsWith('Workflow-')));
// Newer C# workflows can have a reviewed page before joining the inventory.
for (const page of allowed) {
  if (dataset.workflows.some((workflow) => workflow.wikiPage === page)) continue;
  const id = page.slice('Workflow-'.length).toLowerCase();
  const workflow = dataset.workflows.find((entry) => entry.id === id);
  if (workflow) workflow.wikiPage = page;
}
dataset.workflows = dataset.workflows.filter((w) => w.wikiPage && allowed.has(w.wikiPage));
const ids = new Set(dataset.workflows.map((w) => w.id));
for (const workflow of dataset.workflows) {
  for (const node of workflow.nodes) {
    if (node.subWorkflowId) node.subWorkflowResolves = ids.has(node.subWorkflowId);
  }
}
dataset.workflowCount = dataset.workflows.length;
dataset.inventoryCount = dataset.workflows.filter((w) => w.inInventory).length;
writeFileSync(metadata, JSON.stringify(dataset));
