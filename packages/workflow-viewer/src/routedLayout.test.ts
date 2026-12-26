import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import ELK from 'elkjs/lib/elk.bundled.js';
import { describe, expect, it } from 'vitest';
import { checkLayout } from './layoutChecks';
import { hasFailureRoutes, layoutKey, layoutWorkflow, readingOrder, roundedPath, textWidth, wrapText, type LayoutEngine } from './routedLayout';
import type { WorkflowDataset, WorkflowEdge, WorkflowMetadata, WorkflowNode } from './types';

const engine = new ELK() as unknown as LayoutEngine;

function step(id: string, more: Partial<WorkflowNode> = {}): WorkflowNode {
  return { id, name: id.replaceAll('_', ' '), className: 'X', kind: 'activity', description: '', inputs: [], outputs: [], outcomes: [], interactions: [], ...more };
}
function flow(id: string, nodes: WorkflowNode[], edges: [string, string, string?, WorkflowEdge['kind']?][], more: Partial<WorkflowMetadata> = {}): WorkflowMetadata {
  return {
    id,
    name: id,
    description: '',
    nodes,
    edges: edges.map(([from, to, label, kind]) => ({ from, to, ...(label !== undefined ? { label } : {}), ...(kind !== undefined ? { kind } : {}) })),
    ...more,
  };
}

/** A made-up flow with loops, a side case, a recovery step and stops. */
const loops = flow(
  'loops',
  [
    step('start', { isStart: true, stage: 'a' }),
    step('read_the_leaves', { stage: 'a' }),
    step('sort_by_colour', { stage: 'b', kind: 'decision' }),
    step('press_and_dry', { stage: 'b' }),
    step('replace_a_torn_leaf', { stage: 'b', group: 'torn' }),
    step('label_the_page', { stage: 'c' }),
    step('end', { stage: 'c', kind: 'terminal' }),
    step('recover', { recovery: true, name: 'Recover failed step' }),
  ],
  [
    ['start', 'read_the_leaves', 'ok'],
    ['read_the_leaves', 'sort_by_colour', 'read'],
    ['sort_by_colour', 'press_and_dry', 'sorted'],
    ['sort_by_colour', 'replace_a_torn_leaf', 'torn'],
    ['replace_a_torn_leaf', 'read_the_leaves', 'replaced'],
    ['press_and_dry', 'label_the_page', 'dry'],
    ['press_and_dry', 'sort_by_colour', 'colour changed'],
    ['label_the_page', 'end', 'done'],
    ['label_the_page', 'read_the_leaves', 'wrong leaf'],
    ['read_the_leaves', 'recover', 'failed'],
    ['press_and_dry', 'recover', 'failed'],
    ['recover', 'read_the_leaves', 'retry: read'],
    ['recover', 'press_and_dry', 'retry: press'],
    ['recover', 'end', 'stopped by the person', 'stop'],
    ['sort_by_colour', 'end', 'stopped by the person', 'stop'],
  ],
  { stages: [{ id: 'a', name: 'Read' }, { id: 'b', name: 'Press', groups: [{ id: 'torn', name: 'If a leaf is torn' }] }, { id: 'c', name: 'Label' }] },
);

/** Everything the map must never do, and every route it must show. */
async function faults(wf: WorkflowMetadata, options: { failureRoutes?: boolean; compact?: boolean }): Promise<string[]> {
  const layout = await layoutWorkflow(wf, engine, options);
  const report = checkLayout(layout);
  const found = [
    ...report.throughBox.map((x) => `line through a box: ${x}`),
    ...report.onTop.map((x) => `lines on top of each other: ${x}`),
    ...report.labelHits.map((x) => `label over something: ${x}`),
    ...report.labelLines.map((x) => `line over a label: ${x}`),
    ...report.boxHits.map((x) => `box over a box: ${x}`),
  ];
  if (report.slanted > 0) found.push(`${report.slanted} slanted lines`);
  const drawn = new Set([...layout.edges.map((e) => `${e.from}>${e.to}`), ...layout.nodes.flatMap((n) => n.markers.map((m) => `${m.from}>${m.to}`))]);
  const shown = new Set(layout.nodes.map((n) => n.id));
  for (const e of wf.edges) {
    const hidden = options.failureRoutes !== true && (e.kind === 'stop' || !shown.has(e.from) || !shown.has(e.to));
    if (!hidden && wf.nodes.some((n) => n.id === e.from) && wf.nodes.some((n) => n.id === e.to) && !drawn.has(`${e.from}>${e.to}`)) found.push(`missing route: ${e.from} -> ${e.to}`);
  }
  for (const e of layout.edges) {
    const [a, b] = [layout.nodes.find((n) => n.id === e.from)!, layout.nodes.find((n) => n.id === e.to)!];
    const touches = (p: { x: number; y: number }, n: typeof a): boolean =>
      p.x >= n.x - 1 && p.x <= n.x + n.width + 1 && p.y >= n.y - 1 && p.y <= n.y + n.height + 1;
    if (!touches(e.points[0]!, a) || !touches(e.points[e.points.length - 1]!, b)) found.push(`line does not reach its steps: ${e.from} -> ${e.to}`);
  }
  for (const n of layout.nodes) for (const l of n.lines) if (textWidth(l, options.compact === true ? 12 : 13) > n.width) found.push(`name wider than its box: ${n.id}`);
  return found.map((f) => `${wf.id}: ${f}`);
}

async function faultsOfAll(workflows: WorkflowMetadata[]): Promise<string[]> {
  const found: string[] = [];
  for (const wf of workflows) {
    if (wf.nodes.length === 0) continue;
    for (const failureRoutes of hasFailureRoutes(wf) ? [false, true] : [false]) {
      for (const compact of [false, true]) found.push(...(await faults(wf, { failureRoutes, compact })));
    }
  }
  return found;
}

describe('checkLayout finds what makes a map unreadable', () => {
  const box = (id: string, x: number, y: number) => ({ id, x, y, width: 100, height: 40, lines: [id], markers: [], columns: 1 });
  const line = (from: string, to: string, points: [number, number][], labelBox?: [number, number]) => ({
    id: `${from}${to}`, from, to, back: false, main: false,
    points: points.map(([x, y]) => ({ x, y })),
    ...(labelBox ? { labelBox: { x: labelBox[0], y: labelBox[1], width: 40, height: 18 } } : {}),
  });
  const nodes = [box('A', 0, 0), box('B', 0, 100), box('C', 0, 200)];

  it('a line through a box', () => {
    expect(checkLayout({ nodes, edges: [line('A', 'C', [[50, 40], [50, 200]])] }).throughBox).toEqual(['A -> C | B']);
    expect(checkLayout({ nodes, edges: [line('A', 'B', [[50, 40], [50, 100]])] }).throughBox).toEqual([]);
  });
  it('a line that leaves through its own box', () => {
    expect(checkLayout({ nodes, edges: [line('B', 'A', [[50, 140], [50, 40]])] }).throughBox).toEqual(['B -> A | B']);
  });
  it('two lines on top of each other, and crossings', () => {
    const report = checkLayout({ nodes: [], edges: [line('A', 'B', [[0, 0], [0, 50]]), line('A', 'C', [[0, 20], [0, 90]]), line('B', 'C', [[-10, 10], [10, 10]])] });
    expect(report.onTop).toEqual(['A -> B | A -> C | 30 px']);
    expect(report.crossings).toBe(1);
  });
  it('labels over a box, a label or a line', () => {
    const report = checkLayout({ nodes, edges: [line('A', 'B', [[50, 40], [50, 100]], [80, 30]), line('A', 'C', [[110, 20], [110, 220]], [100, 35])] });
    expect(report.labelHits).toEqual(['A -> B | box A', 'A -> B | label A -> C']);
    expect(report.labelLines).toEqual(['A -> B | line A -> C']);
  });
});

describe('layoutWorkflow', () => {
  it('draws loops without faults, with failure routes hidden and shown', async () => {
    expect(await faultsOfAll([loops])).toEqual([]);
  });

  it('shows routes to and from the recovery step, and stops, as text and only on request', async () => {
    const normal = await layoutWorkflow(loops, engine);
    expect(normal.nodes.map((n) => n.id)).not.toContain('recover');
    expect(normal.nodes.flatMap((n) => n.markers)).toEqual([]);
    const all = await layoutWorkflow(loops, engine, { failureRoutes: true });
    expect(all.edges.some((e) => e.from === 'recover' || e.to === 'recover')).toBe(false);
    expect(all.nodes.find((n) => n.id === 'press_and_dry')!.markers.map((m) => m.text)).toEqual(['failed → Recover failed step']);
    expect(all.nodes.find((n) => n.id === 'sort_by_colour')!.markers.map((m) => m.text)).toEqual(['stopped by the person → end']);
    expect(all.nodes.find((n) => n.id === 'recover')!.markers).toHaveLength(3);
  });

  it('marks ways back, and only those', async () => {
    const { edges } = await layoutWorkflow(loops, engine);
    expect(edges.filter((e) => e.back).map((e) => `${e.from}>${e.to}`)).toEqual(['replace_a_torn_leaf>read_the_leaves', 'press_and_dry>sort_by_colour', 'label_the_page>read_the_leaves']);
  });

  it('gives the same map every time', async () => {
    expect(await layoutWorkflow(loops, engine)).toEqual(await layoutWorkflow(structuredClone(loops), engine));
  });

  it('draws a step that goes to itself, a lone step and an empty flow', async () => {
    const self = flow('self', [step('a'), step('b')], [['a', 'a', 'again'], ['a', 'b']]);
    expect((await layoutWorkflow(self, engine)).edges).toHaveLength(2);
    expect((await layoutWorkflow(flow('one', [step('a')], []), engine)).nodes).toHaveLength(1);
    expect(await layoutWorkflow(flow('none', [], []), engine)).toMatchObject({ width: 0, nodes: [], edges: [] });
  });

  it('has a key that changes with steps, routes and stages', () => {
    const other = structuredClone(loops);
    other.edges[0]!.label = 'fine';
    expect(layoutKey(other)).not.toBe(layoutKey(loops));
    expect(layoutKey(structuredClone(loops))).toBe(layoutKey(loops));
  });
});

describe('order and text', () => {
  it('uses the file order with stages, and follows the routes without', () => {
    expect(readingOrder(loops)).toEqual(loops.nodes.map((n) => n.id));
    const mixed = flow('mixed', [step('end'), step('middle'), step('start', { isStart: true }), step('lost')], [['start', 'middle'], ['middle', 'end'], ['middle', 'start', 'again']]);
    expect(readingOrder(mixed)).toEqual(['start', 'middle', 'end', 'lost']);
  });
  it('breaks long names into lines that fit', () => {
    for (const name of ['Check if orchestrator can resolve', 'ValidateRepositoryConfigurationActivity', 'تحقق من التقدم السابق', '']) {
      for (const l of wrapText(name, 100, 13)) expect(textWidth(l, 13)).toBeLessThanOrEqual(100);
    }
    expect(wrapText('Plan (project_manager/release)', 90, 13)).toEqual(['Plan', '(project_', 'manager/', 'release)']);
    expect(wrapText('Check earlier progress', 90, 13).join(' ')).toBe('Check earlier progress');
  });
  it('rounds corners without leaving the line', () => {
    expect(roundedPath([{ x: 0, y: 0 }, { x: 0, y: 20 }, { x: 30, y: 20 }])).toBe('M0 0L0 13Q0 20 7 20L30 20');
  });
});

describe('every flow of the wiki', () => {
  it('has a map without faults', { timeout: 120_000 }, async () => {
    const dir = mkdtempSync(join(tmpdir(), 'wiki-flows-'));
    try {
      const file = join(dir, 'workflows.json');
      execFileSync(process.execPath, [join(import.meta.dirname, '../scripts/generate-metadata.js'), file], { cwd: join(import.meta.dirname, '../../..'), stdio: 'pipe' });
      const { workflows } = JSON.parse(readFileSync(file, 'utf8')) as WorkflowDataset;
      expect(workflows.filter((w) => w.nodes.length > 0).length).toBeGreaterThan(50);
      expect(await faultsOfAll(workflows)).toEqual([]);
    } finally {
      rmSync(dir, { recursive: true });
    }
  });

  // Flow files kept outside this repository: WORKFLOW_DATASETS=a.json,b.json
  const files = (process.env['WORKFLOW_DATASETS'] ?? '').split(',').filter((f) => f !== '');
  it.runIf(files.length > 0)('and every flow in WORKFLOW_DATASETS', { timeout: 300_000 }, async () => {
    for (const file of files) expect(await faultsOfAll((JSON.parse(readFileSync(file, 'utf8')) as WorkflowDataset).workflows)).toEqual([]);
  });
});
