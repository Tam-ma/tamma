import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import ELK from 'elkjs/lib/elk.bundled.js';
import { describe, expect, it } from 'vitest';
import { checkLayout } from './layoutChecks';
import { entryStep, hasFailureRoutes, layoutKey, layoutWorkflow, readingOrder, repeats, roundedPath, shiftAt, shownRoutes, textWidth, wrapText, type LayoutEngine, type RoutedLayout } from './routedLayout';
import { oneLevel } from './oneLevel';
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

/** What a map must show, worked out from the flow alone: its steps, and each single route once, as a line or as text. */
function wanted(wf: WorkflowMetadata, failureRoutes: boolean): { steps: string[]; lines: number[]; texts: number[] } {
  const recovery = new Set(wf.nodes.filter((n) => n.recovery === true).map((n) => n.id));
  const known = new Set(wf.nodes.map((n) => n.id));
  const special = (e: WorkflowEdge): boolean => e.kind === 'stop' || recovery.has(e.from) || recovery.has(e.to);
  const places = (keep: (e: WorkflowEdge) => boolean): number[] => wf.edges.flatMap((e, i) => (known.has(e.from) && known.has(e.to) && keep(e) ? [i] : []));
  return {
    steps: wf.nodes.map((n) => n.id).filter((id) => failureRoutes || !recovery.has(id)).sort(),
    lines: places((e) => !special(e)),
    texts: failureRoutes ? places(special) : [],
  };
}

/** Room for a name in its box: the box without its padding and icon (styles.css). */
const ROOM = { normal: 48, compact: 16 };

/** Everything the map must never do, and every route it must show. */
function faultsOf(wf: WorkflowMetadata, options: { failureRoutes?: boolean; compact?: boolean }, layout: RoutedLayout): string[] {
  const report = checkLayout(layout);
  const found = [
    ...report.throughBox.map((x) => `line through a box: ${x}`),
    ...report.onTop.map((x) => `lines on top of each other: ${x}`),
    ...report.labelHits.map((x) => `label over something: ${x}`),
    ...report.labelFar.map((x) => `label far from the start of its line: ${x}`),
    ...report.boxHits.map((x) => `box over a box: ${x}`),
    ...report.outside.map((x) => `outside the map: ${x}`),
  ];
  if (report.slanted > 0) found.push(`${report.slanted} slanted lines`);
  const want = wanted(wf, options.failureRoutes === true);
  const same = (what: string, a: readonly unknown[], b: readonly unknown[]): void => {
    if (JSON.stringify(a) !== JSON.stringify(b)) found.push(`${what}: ${JSON.stringify(a)} instead of ${JSON.stringify(b)}`);
  };
  const sorted = (n: number[]): number[] => [...n].sort((a, b) => a - b);
  same('steps', layout.nodes.map((n) => n.id).sort(), want.steps);
  same('routes as lines', sorted(layout.edges.flatMap((e) => e.edges)), want.lines);
  same('routes as text', sorted(layout.nodes.flatMap((n) => n.markers.flatMap((m) => m.edges))), want.texts);
  for (const e of [...layout.edges, ...layout.nodes.flatMap((n) => n.markers)]) {
    if (e.edges.some((i) => wf.edges[i]!.from !== e.from || wf.edges[i]!.to !== e.to)) found.push(`route between the wrong steps: ${e.from} -> ${e.to}`);
  }
  for (const e of layout.edges) {
    if (e.label !== undefined && e.label !== '' && e.labelBox === undefined && !repeats(e.label, wf.nodes.find((n) => n.id === e.to)!.name)) found.push(`no label: ${e.from} -> ${e.to}`);
    const [a, b] = [layout.nodes.find((n) => n.id === e.from), layout.nodes.find((n) => n.id === e.to)];
    const [first, last] = [e.points[0], e.points[e.points.length - 1]];
    const at = (p: typeof first, n: typeof a): boolean =>
      p !== undefined && n !== undefined && p.x >= n.x - 1 && p.x <= n.x + n.width + 1 && p.y >= n.y - 1 && p.y <= n.y + n.height + 1;
    if (!at(first, a) || !at(last, b)) found.push(`line does not reach its steps: ${e.from} -> ${e.to}`);
  }
  const [font, room] = options.compact === true ? [12, ROOM.compact] : [13, ROOM.normal];
  const small = new Set(wf.nodes.filter((n) => n.kind === 'entry' || n.kind === 'exit').map((n) => n.id));
  for (const n of layout.nodes) for (const l of n.lines) if (small.has(n.id) ? textWidth(l, 12) > n.width - 24 : textWidth(l, font) > n.width - room) found.push(`name wider than its box: ${n.id}`);
  return found.map((f) => `${wf.id}: ${f}`);
}

async function faultsOfAll(workflows: WorkflowMetadata[]): Promise<string[]> {
  const found: string[] = [];
  for (const wf of workflows.map((w) => oneLevel(workflows, w))) {
    if (wf.nodes.length === 0) continue;
    for (const failureRoutes of hasFailureRoutes(wf) ? [false, true] : [false]) {
      for (const compact of [false, true]) found.push(...faultsOf(wf, { failureRoutes, compact }, await layoutWorkflow(wf, engine, { failureRoutes, compact })));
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

describe('the checks for a whole map find', () => {
  it.each<[string, (l: RoutedLayout) => void]>([
    ['routes as lines', (l) => void l.edges.pop()],
    ['routes as lines', (l) => void l.edges[0]!.edges.push(l.edges[0]!.edges[0]!)],
    ['steps', (l) => void l.nodes.pop()],
    ['routes as text', (l) => void l.nodes.find((n) => n.markers.length > 0)!.markers.pop()],
    ['outside the map', (l) => void (l.width -= 60)],
    ['no label', (l) => void delete l.edges[0]!.labelBox],
    ['line does not reach its steps', (l) => void l.edges[0]!.points.pop()],
    ['name wider than its box', (l) => void (l.nodes[0]!.lines[0] += ' and much more than that')],
  ])('%s', async (what, spoil) => {
    const layout = await layoutWorkflow(loops, engine, { failureRoutes: true });
    expect(faultsOf(loops, { failureRoutes: true }, layout)).toEqual([]);
    spoil(layout);
    expect(faultsOf(loops, { failureRoutes: true }, layout).join('\n')).toContain(what);
  });
});

describe('layoutWorkflow', () => {
  it('keeps a stop apart from a normal route between the same two steps', async () => {
    const both = flow('both', [step('a'), step('b')], [['a', 'b', 'done'], ['a', 'b', 'cancel', 'stop'], ['a', 'b', 'also done']]);
    expect(shownRoutes(both, false).map((r) => [r.marker, r.label, r.edges])).toEqual([[false, 'done, also done', [0, 2]]]);
    expect(shownRoutes(both, true).map((r) => [r.marker, r.label, r.edges])).toEqual([[false, 'done, also done', [0, 2]], [true, 'cancel', [1]]]);
    expect(await faultsOfAll([both])).toEqual([]);
  });

  it('draws steps that all lead to each other, and long labels, inside the map', async () => {
    const ids = ['a', 'b', 'c', 'd', 'e'];
    const all = ids.flatMap((a) => ids.map((b): [string, string, string] => [a, b, `from ${a} on to ${b}`]));
    expect(await faultsOfAll([flow('all', ids.map((i) => step(i)), all), flow('four', ids.slice(0, 4).map((i) => step(i)), all.filter(([a, b]) => a !== 'e' && b !== 'e' && a !== b)), flow('itself', [step('a')], [['a', 'a', 'once more from the start']])])).toEqual([]);
  });

  it('begins at the start step, or where most of the flow can be reached', async () => {
    const lost = flow('lost', [step('alone'), step('x'), step('y'), step('first'), step('second'), step('third')], [['x', 'y'], ['first', 'second'], ['second', 'third'], ['third', 'second'], ['second', 'y']]);
    const layout = await layoutWorkflow(lost, engine);
    expect(entryStep(lost, layout)?.id).toBe('first');
    lost.nodes[1]!.isStart = true;
    expect(entryStep(lost, layout)?.id).toBe('x');
    // A start step without any line is not a place to begin.
    lost.nodes[1]!.isStart = false;
    lost.nodes[0]!.isStart = true;
    expect(entryStep(lost, layout)?.id).toBe('first');
  });

  it('knows how far a step moved when failure routes appear', async () => {
    const [before, after] = [await layoutWorkflow(loops, engine), await layoutWorkflow(loops, engine, { failureRoutes: true })];
    const [a, b] = [before, after].map((l) => l.nodes.find((n) => n.id === 'end')!);
    expect(shiftAt({ x: a!.x + a!.width / 2, y: a!.y + a!.height / 2 }, before, after)).toEqual({ x: b!.x - a!.x, y: b!.y - a!.y });
  });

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

  it('breaks a long text in a box into lines and makes the box taller, so nothing is cut', async () => {
    const long = structuredClone(loops);
    const at = long.edges.find((e) => e.from === 'sort_by_colour' && e.kind === 'stop')!;
    for (const compact of [false, true]) {
      const height = async (): Promise<[number, string[]]> => {
        const n = (await layoutWorkflow(long, engine, { compact, failureRoutes: true })).nodes.find((x) => x.id === 'sort_by_colour')!;
        for (const m of n.markers) {
          expect(m.lines.join(' ')).toBe(m.text);
          for (const l of m.lines) expect(textWidth(l, 11)).toBeLessThanOrEqual(n.width - 16);
        }
        return [n.height, n.markers.flatMap((m) => m.lines)];
      };
      at.label = 'no';
      const [low, few] = await height();
      at.label = 'the input is invalid and the person stopped the work here';
      const [high, many] = await height();
      expect(many.length).toBeGreaterThan(few.length);
      expect(high - low).toBe(15 * (many.length - few.length));
    }
  });

  it('puts words beside the start of their line and leaves out those that repeat the next box', async () => {
    const fan = flow('fan', [step('start'), ...['tester', 'security', 'writer'].map((r) => step(`${r} review`)), step('end')], [
      ['start', 'tester review', 'tester'], ['start', 'security review', 'Security'], ['start', 'writer review', 'continue with the writing'], ['start', 'end', 'nothing to review at all'],
    ]);
    const { edges } = await layoutWorkflow(fan, engine);
    expect(edges.filter((e) => e.labelBox !== undefined).map((e) => e.labelText).sort()).toEqual(['continue with the writing', 'nothing to review at all']);
    expect(edges.map((e) => e.label)).toContain('tester');
    expect(await faultsOfAll([fan])).toEqual([]);
  });

  it('gives the names of several routes a row each before it cuts one', async () => {
    const two = flow('two', [step('a'), step('b'), step('c')], [['a', 'b', 'not answered'], ['a', 'b', 'earlier answer unusable'], ['b', 'c', 'yes'], ['b', 'c', 'no']]);
    for (const compact of [false, true]) {
      const { edges } = await layoutWorkflow(two, engine, { compact });
      expect(edges.map((e) => [e.labelText, e.labelBox?.height])).toEqual([['not answered,\nearlier answer unusable', 36], ['yes, no', 18]]);
    }
    expect(await faultsOfAll([two])).toEqual([]);
  });

  it('makes the boxes narrower when the map would be wider than a page', async () => {
    const roles = ['a', 'b', 'c', 'd', 'e', 'f', 'g'].map((r) => `reviewer with the role ${r}`);
    const wide = flow('panel', [step('start'), ...roles.map((r) => step(r)), step('end')], roles.flatMap((r): [string, string, string][] => [['start', r, 'go'], [r, 'end', 'done']]));
    const layout = await layoutWorkflow(wide, engine);
    expect(layout.width).toBeLessThanOrEqual(1100);
    expect(await faultsOfAll([wide])).toEqual([]);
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
    const [turned, moved] = [structuredClone(loops), structuredClone(loops)];
    delete turned.nodes[0]!.isStart;
    turned.nodes[1]!.isStart = true;
    moved.stages!.reverse();
    expect(new Set([loops, turned, moved].map(layoutKey)).size).toBe(3);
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
