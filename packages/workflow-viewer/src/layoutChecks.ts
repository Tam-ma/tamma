import type { RoutedBox, RoutedLayout, RoutedPoint } from './routedLayout';

/** What is wrong with a map, found from its positions alone. */
export interface LayoutReport {
  /** Lines that run through a box they do not belong to, or back through their own. */
  throughBox: string[];
  /** Two lines on top of each other for more than `MAX_OVERLAP` px. */
  onTop: string[];
  /** Labels over a box, over another label or over the arrow tip of another line. */
  labelHits: string[];
  /** Labels that do not stand beside the start of their own line. */
  labelFar: string[];
  /** Labels that cover a bit of another line. Allowed: a label at the start of its line matters more. */
  labelLines: string[];
  /** Boxes over each other. */
  boxHits: string[];
  /** Boxes, lines and labels that lie outside the map, so that parts could not be reached. */
  outside: string[];
  /** Points where two lines cross. */
  crossings: number;
  /** Lines in other directions than down, up, left, right. */
  slanted: number;
}

const MAX_OVERLAP = 4;
/** The same as in routedLayout.ts, which a script that runs this file directly cannot load from here. */
const LABEL_GAP = 14;
/** Closer than this, two lines look like one: a line is up to 2 px wide. */
const MIN_GAP = 3;
const EPS = 0.6;

interface Segment {
  edge: number;
  a: RoutedPoint;
  b: RoutedPoint;
}

const hits = (p: RoutedBox, q: RoutedBox): boolean =>
  p.x + EPS < q.x + q.width && q.x + EPS < p.x + p.width && p.y + EPS < q.y + q.height && q.y + EPS < p.y + p.height;

const span = (s: Segment): RoutedBox => ({
  x: Math.min(s.a.x, s.b.x),
  y: Math.min(s.a.y, s.b.y),
  width: Math.abs(s.a.x - s.b.x),
  height: Math.abs(s.a.y - s.b.y),
});

/** True when the segment has a point inside the box (not only on its edge). */
function enters(s: Segment, box: RoutedBox): boolean {
  let [t0, t1] = [0, 1];
  const d = { x: s.b.x - s.a.x, y: s.b.y - s.a.y };
  for (const [p, dp, low, high] of [
    [s.a.x, d.x, box.x + EPS, box.x + box.width - EPS],
    [s.a.y, d.y, box.y + EPS, box.y + box.height - EPS],
  ] as const) {
    if (Math.abs(dp) < 1e-9) {
      if (p <= low || p >= high) return false;
      continue;
    }
    const [u, v] = [(low - p) / dp, (high - p) / dp];
    t0 = Math.max(t0, Math.min(u, v));
    t1 = Math.min(t1, Math.max(u, v));
  }
  return t1 - t0 > 1e-6;
}

export function checkLayout(layout: Pick<RoutedLayout, 'nodes' | 'edges'> & Partial<RoutedLayout>): LayoutReport {
  const { nodes, edges } = layout;
  const report: LayoutReport = { throughBox: [], onTop: [], labelHits: [], labelFar: [], labelLines: [], boxHits: [], outside: [], crossings: 0, slanted: 0 };
  const segments: Segment[] = edges.flatMap((e, edge) => e.points.slice(1).map((b, i) => ({ edge, a: e.points[i]!, b })));
  const name = (i: number): string => `${edges[i]!.from} -> ${edges[i]!.to}`;

  const through = new Set<string>();
  for (const s of segments) {
    if (Math.abs(s.a.x - s.b.x) > EPS && Math.abs(s.a.y - s.b.y) > EPS) report.slanted++;
    for (const n of nodes) if (enters(s, n)) through.add(`${name(s.edge)} | ${n.id}`);
  }
  report.throughBox = [...through];

  const shared = new Map<string, number>();
  for (let i = 0; i < segments.length; i++) {
    for (let j = i + 1; j < segments.length; j++) {
      const [s, t] = [segments[i]!, segments[j]!];
      if (s.edge === t.edge) continue;
      const [p, q] = [span(s), span(t)];
      const [sv, tv] = [p.width < EPS, q.width < EPS];
      const [sh, th] = [p.height < EPS, q.height < EPS];
      const key = `${name(s.edge)} | ${name(t.edge)}`;
      if (sv && tv && Math.abs(p.x - q.x) < MIN_GAP) {
        shared.set(key, (shared.get(key) ?? 0) + Math.max(0, Math.min(p.y + p.height, q.y + q.height) - Math.max(p.y, q.y)));
      } else if (sh && th && Math.abs(p.y - q.y) < MIN_GAP) {
        shared.set(key, (shared.get(key) ?? 0) + Math.max(0, Math.min(p.x + p.width, q.x + q.width) - Math.max(p.x, q.x)));
      } else if ((sv && th) || (sh && tv)) {
        const [v, h] = sv ? [p, q] : [q, p];
        if (v.x > h.x + EPS && v.x < h.x + h.width - EPS && h.y > v.y + EPS && h.y < v.y + v.height - EPS) report.crossings++;
      }
    }
  }
  report.onTop = [...shared].filter(([, px]) => px > MAX_OVERLAP).map(([key, px]) => `${key} | ${Math.round(px)} px`);

  const labels = edges.flatMap((e, edge) => (e.labelBox !== undefined ? [{ edge, box: e.labelBox }] : []));
  labels.forEach((l, i) => {
    const start = edges[l.edge]!.points[0]!;
    if (Math.max(l.box.x - start.x, start.x - l.box.x - l.box.width) > LABEL_GAP) report.labelFar.push(name(l.edge));
    for (const n of nodes) if (hits(l.box, n)) report.labelHits.push(`${name(l.edge)} | box ${n.id}`);
    edges.forEach((e, i) => {
      const end = e.points[e.points.length - 1]!;
      if (i !== l.edge && hits(l.box, { x: end.x - 4, y: end.y - 8, width: 8, height: 8 })) report.labelHits.push(`${name(l.edge)} | arrow ${name(i)}`);
    });
    for (const m of labels.slice(i + 1)) if (hits(l.box, m.box)) report.labelHits.push(`${name(l.edge)} | label ${name(m.edge)}`);
    const crossed = new Set(segments.filter((s) => s.edge !== l.edge && enters(s, l.box)).map((s) => s.edge));
    for (const c of crossed) report.labelLines.push(`${name(l.edge)} | line ${name(c)}`);
  });
  nodes.forEach((n, i) => {
    for (const m of nodes.slice(i + 1)) if (hits(n, m)) report.boxHits.push(`${n.id} | ${m.id}`);
  });
  const { width = Infinity, height = Infinity } = layout;
  const out = (b: RoutedBox): boolean => layout.width !== undefined && (b.x < -EPS || b.y < -EPS || b.x + b.width > width + EPS || b.y + b.height > height + EPS);
  report.outside = [
    ...nodes.filter(out).map((n) => `box ${n.id}`),
    ...edges.flatMap((e, i) => (e.points.some((p) => out({ ...p, width: 0, height: 0 })) ? [`line ${name(i)}`] : [])),
    ...labels.filter((l) => out(l.box)).map((l) => `label ${name(l.edge)}`),
  ];
  return report;
}
