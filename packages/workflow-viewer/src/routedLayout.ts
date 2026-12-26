import type { GroupedRoute, WorkflowEdge, WorkflowMetadata } from './types';

/**
 * Positions for the workflow map, with every line routed around the boxes.
 *
 * ELK ("layered", orthogonal routing) gives each line its own point on the box,
 * its own bends and its own place for the label. The viewer draws exactly these
 * points and never computes a path of its own.
 *
 * This file has no React, no DOM and no value imports, so it also runs in plain
 * Node: positions can be computed when a site is built (`scripts/add-layouts.js`)
 * and the ELK library then never reaches the browser.
 */

export interface RoutedPoint {
  x: number;
  y: number;
}

export interface RoutedBox extends RoutedPoint {
  width: number;
  height: number;
}

/** A route shown as a line of text in the box instead of a line across the map. */
export interface RouteMarker {
  /** `${from}\u0000${to}` */
  from: string;
  to: string;
  text: string;
  /** The text broken into the lines that fit the box. */
  lines: string[];
  /** What leads to it, without the name of the step. */
  label?: string;
  /** Places in `workflow.edges` of the routes it stands for. */
  edges: number[];
}

export interface RoutedNode extends RoutedBox {
  id: string;
  /** Name broken into the lines that fit the box. */
  lines: string[];
  markers: RouteMarker[];
  /** Columns the markers are shown in. */
  columns: number;
}

export interface RoutedEdge {
  id: string;
  from: string;
  to: string;
  label?: string;
  /** Label as drawn: long labels are cut; several routes that don't fit side by side stand on a row each. */
  labelText?: string;
  labelBox?: RoutedBox;
  routes?: GroupedRoute[];
  /** Places in `workflow.edges` of the routes it stands for. */
  edges: number[];
  /** True when the line goes back to an earlier step. */
  back: boolean;
  /** True for the normal way through the flow. */
  main: boolean;
  points: RoutedPoint[];
}

export interface RoutedLayout {
  /** Fingerprint of the steps and routes this layout belongs to. */
  key: string;
  width: number;
  height: number;
  nodes: RoutedNode[];
  edges: RoutedEdge[];
}

/** The part of the ELK API that is used here. */
export interface LayoutEngine {
  layout(graph: ElkGraph): Promise<ElkGraph>;
}

interface ElkLabel {
  text: string;
  width: number;
  height: number;
  x?: number;
  y?: number;
  layoutOptions?: Record<string, string>;
}
interface ElkEdge {
  id: string;
  sources: string[];
  targets: string[];
  labels?: ElkLabel[];
  layoutOptions?: Record<string, string>;
  sections?: { startPoint: RoutedPoint; endPoint: RoutedPoint; bendPoints?: RoutedPoint[] }[];
}
export interface ElkGraph {
  id: string;
  width?: number;
  height?: number;
  layoutOptions?: Record<string, string>;
  children?: { id: string; width: number; height: number; x?: number; y?: number; layoutOptions?: Record<string, string> }[];
  edges?: ElkEdge[];
}

export interface RoutedLayoutOptions {
  /** Include the routes that only matter on failure or stop. */
  failureRoutes?: boolean;
  /** Smaller boxes and gaps, for a map that is read on a phone without zooming. */
  compact?: boolean;
}

/** The layouts a flow can carry: each with or without failure routes, each wide or compact. */
export type LayoutName = 'normal' | 'all' | 'compact' | 'compactAll';

export function layoutName(options: RoutedLayoutOptions): LayoutName {
  if (options.compact === true) return options.failureRoutes === true ? 'compactAll' : 'compact';
  return options.failureRoutes === true ? 'all' : 'normal';
}

const LABEL_FONT = 11;
const LABEL_HEIGHT = 18;
/** A label stands beside the start of its line, at most this far sideways. */
const LABEL_GAP = 14;
/** Must match `.twv-marker` in styles.css. */
const MARKER = { font: 11, line: 15, pad: 3, gap: 10, top: 6 };
/** The line with the number of steps, and the small markers of a part. Must match styles.css. */
const NOTE_LINE = 20;
const PILL = { font: 12, line: 16, padX: 12, padY: 6 };
/** Must match `.twv-node` in styles.css. */
const NORMAL = { font: 13, line: 17, icon: 24, padX: 12, padY: 13, min: 168, max: 236, margin: 24, labelMax: 30 };
const COMPACT = { font: 12, line: 15, icon: 0, padX: 8, padY: 10, min: 96, max: 118, margin: 10, labelMax: 26 };
/** Used for a map that would be wider than a page; only the boxes and gaps get smaller. */
const NARROW = { ...NORMAL, min: 112, max: 132, margin: 12 };
/** Widest map that a page shows without scrolling sideways. */
const PAGE_WIDTH = 1100;
const LARGE = 90;

/** A way in or out of a part; the same rule as in oneLevel.ts, which this file cannot import. */
const isEnd = (node: { kind: string }): boolean => node.kind === 'entry' || node.kind === 'exit';

/** Rough text width for the system font; on the wide side, so that text never touches the box. */
export function textWidth(text: string, fontSize: number): number {
  let units = 0;
  for (const ch of text) {
    if ('iljI.,:;|!\'` '.includes(ch)) units += 0.32;
    else if ('ftr()[]{}-/"'.includes(ch)) units += 0.42;
    else if ('mwMW@%&'.includes(ch)) units += 0.92;
    else if ('+<>=~'.includes(ch)) units += 0.68;
    else if (ch >= 'A' && ch <= 'Z') units += 0.75;
    else if (ch.codePointAt(0)! >= 0x2190 && (ch.codePointAt(0)! < 0x2e80 || ch.codePointAt(0)! >= 0x1f000)) units += 1.4; // arrows and emoji
    else if (ch.codePointAt(0)! > 0x2e80 || '—…–'.includes(ch)) units += 1.05;
    else units += 0.59;
  }
  return units * fontSize;
}

/** Pieces of a word that is wider than a line: after `.`, `_`, `-` and `/`, before a capital, else anywhere. */
function breakWord(word: string, width: number, fontSize: number): string[] {
  const pieces = word.match(/[^._/-]+[._/-]*|[._/-]+/g) ?? [word];
  return pieces
    .flatMap((p) => (textWidth(p, fontSize) <= width ? [p] : p.split(/(?<=[a-z0-9])(?=[A-Z])/)))
    .flatMap((p) => {
      const parts: string[] = [];
      for (const ch of p) {
        const last = parts[parts.length - 1];
        if (last !== undefined && textWidth(last + ch, fontSize) <= width) parts[parts.length - 1] = last + ch;
        else parts.push(ch);
      }
      return parts;
    });
}

/** Break a name into lines no wider than `width`. The viewer draws these lines, so its boxes always fit. */
export function wrapText(text: string, width: number, fontSize: number): string[] {
  const lines: string[] = [];
  for (const word of text.split(/\s+/).filter((w) => w !== '')) {
    const pieces = textWidth(word, fontSize) <= width ? [word] : breakWord(word, width, fontSize);
    pieces.forEach((piece, i) => {
      const glue = i === 0 ? ' ' : '';
      const last = lines[lines.length - 1];
      if (last !== undefined && textWidth(last + glue + piece, fontSize) <= width) lines[lines.length - 1] = last + glue + piece;
      else lines.push(piece);
    });
  }
  return lines.length > 0 ? lines : [text];
}

/** True for a label that only repeats the name of the box its line leads to ("tester" -> "Tester review"). */
export function repeats(label: string, name: string): boolean {
  const words = (t: string): string[] => t.toLowerCase().split(/[^\p{L}\p{N}]+/u).filter((w) => w !== '');
  const known = words(name);
  return words(label).length > 0 && words(label).every((w) => known.some((k) => k.startsWith(w)));
}

function cut(text: string, max: number): string {
  const chars = [...text];
  return chars.length <= max ? text : `${chars.slice(0, max - 1).join('').trimEnd()}…`;
}

const cutRows = (text: string, max: number): string => text.split('\n').map((row) => cut(row, max)).join('\n');

/** The words on a line. The names of several routes get a row each before any of them is cut. */
function drawnLabel(group: RouteGroup, max: number): string {
  const names = [...new Set((group.routes ?? []).map((r) => r.label ?? ''))].filter((l) => l !== '');
  const several = names.length > 1 && group.label === names.join(', ') && [...group.label].length > max;
  return cutRows(several ? names.join(',\n') : group.label!, max);
}

/** A small, stable fingerprint, so that stored positions are only used for the flow they were made for. */
export function layoutKey(workflow: WorkflowMetadata): string {
  const text = JSON.stringify([
    workflow.nodes.map((n) => [n.id, n.name, n.stage ?? '', n.group ?? '', n.recovery === true, n.isStart === true, n.stepCount ?? -1, isEnd(n)]),
    workflow.edges.map((e) => [e.from, e.to, e.label ?? '', e.kind ?? '']),
    workflow.stages?.map((s) => s.id) ?? [],
    workflow.stageLinks?.map((l) => [l.from, l.to, l.label]) ?? [],
  ]);
  let h = 0x811c9dc5;
  for (let i = 0; i < text.length; i++) h = Math.imul(h ^ text.charCodeAt(i), 0x01000193);
  return `6-${(h >>> 0).toString(36)}-${workflow.nodes.length}-${workflow.edges.length}`;
}

/** How many routes are left out until the reader asks for them. */
export function failureRouteCount(workflow: WorkflowMetadata): number {
  const recovery = new Set(workflow.nodes.filter((n) => n.recovery === true).map((n) => n.id));
  return workflow.edges.filter((e) => e.kind === 'stop' || recovery.has(e.from) || recovery.has(e.to)).length;
}

/** Whether a flow has routes that are left out until the reader asks for them. */
export function hasFailureRoutes(workflow: WorkflowMetadata): boolean {
  return failureRouteCount(workflow) > 0;
}

export interface RouteGroup {
  id: string;
  from: string;
  to: string;
  label?: string;
  routes?: GroupedRoute[];
  /** Places in the list of edges of the routes in this group. */
  edges: number[];
}

/** One line per (from, to) pair; every single route stays in `routes`. Up to three are named; more are counted. */
export function groupRoutes(edges: WorkflowEdge[], ids: ReadonlySet<string>, wanted: (e: WorkflowEdge) => boolean = () => true, words: ReadonlyMap<string, string> = new Map()): RouteGroup[] {
  const groups = new Map<string, { from: string; to: string; items: { label?: string; index: number }[] }>();
  edges.forEach((e, index) => {
    if (!ids.has(e.from) || !ids.has(e.to) || !wanted(e)) return;
    const key = `${e.from}\u0000${e.to}`;
    const group = groups.get(key) ?? { from: e.from, to: e.to, items: [] };
    group.items.push(e.label !== undefined ? { label: e.label, index } : { index });
    groups.set(key, group);
  });
  return [...groups.values()].map(({ from, to, items }) => {
    const first = items[0]!;
    const places = items.map((i) => i.index);
    if (items.length === 1) {
      return { id: `${from}__${to}__${first.label ?? ''}__${first.index}`, from, to, edges: places, ...(first.label !== undefined ? { label: first.label } : {}) };
    }
    const distinct = [...new Set(items.map((i) => i.label).filter((l): l is string => l !== undefined && l !== ''))];
    const joined = distinct.join(', ');
    return {
      id: `${from}__${to}__multi__${first.index}`,
      from,
      to,
      edges: places,
      label: words.get(`${from}\u0000${to}`) ?? (items.length <= 3 && distinct.length > 0 ? joined : `${items.length} routes`),
      routes: items.map((i) => (i.label !== undefined ? { index: i.index, label: i.label } : { index: i.index })),
    };
  });
}

/** Words of the file for all routes between two steps, where each of them is a stage of its own. */
function wordsForLines(workflow: WorkflowMetadata): Map<string, string> {
  const steps = (stage: string): string[] => workflow.nodes.filter((n) => n.stage === stage).map((n) => n.id);
  return new Map((workflow.stageLinks ?? []).flatMap(({ from, to, label }) => {
    const [a, b] = [steps(from), steps(to)];
    return a.length === 1 && b.length === 1 ? [[`${a[0]!}\u0000${b[0]!}`, label] as const] : [];
  }));
}

/** A route on the map: a line, or (`marker`) text in the box of the step it leaves. */
export type ShownRoute = RouteGroup & { marker: boolean };

/**
 * The routes on the map. Routes to and from the shared recovery step, and stops, are text in
 * the box and only there on request: dozens of lines to one step would hide everything else.
 * A pair of steps can have both, and then each keeps to its own routes.
 */
export function shownRoutes(workflow: WorkflowMetadata, failureRoutes: boolean): ShownRoute[] {
  const recovery = new Set(workflow.nodes.filter((n) => n.recovery === true).map((n) => n.id));
  const ids = new Set(workflow.nodes.map((n) => n.id));
  const marker = (e: WorkflowEdge): boolean => e.kind === 'stop' || recovery.has(e.from) || recovery.has(e.to);
  return [
    ...groupRoutes(workflow.edges, ids, (e) => !marker(e), wordsForLines(workflow)).map((g) => ({ ...g, marker: false })),
    ...(failureRoutes ? groupRoutes(workflow.edges, ids, marker).map((g) => ({ ...g, marker: true })) : []),
  ];
}

/**
 * Where a reader begins: the start step, else the step from which most of the flow can be reached.
 * A start step without a line on the map (its route is missing in the source) is not a place to begin.
 */
export function entryStep(workflow: WorkflowMetadata, layout: Pick<RoutedLayout, 'nodes' | 'edges'>): RoutedNode | undefined {
  const next = new Map<string, string[]>(layout.nodes.map((n) => [n.id, []]));
  const entered = new Set<string>();
  for (const e of layout.edges) {
    next.get(e.from)!.push(e.to);
    if (!e.back) entered.add(e.to);
  }
  let best: { size: number; id?: string } = { size: -1 };
  for (const { id, isStart } of workflow.nodes) {
    if (!next.has(id) || entered.has(id)) continue;
    const seen = new Set([id]);
    for (const at of seen) for (const to of next.get(at)!) seen.add(to);
    if (isStart === true && seen.size > 1) return layout.nodes.find((n) => n.id === id);
    if (seen.size > best.size) best = { size: seen.size, id };
  }
  return layout.nodes.find((n) => n.id === best.id);
}

/** How far the map moved under the reader: the step nearest to a point, in both layouts. */
export function shiftAt(point: RoutedPoint, before: RoutedLayout, after: RoutedLayout): RoutedPoint {
  const now = new Map(after.nodes.map((n) => [n.id, n]));
  const far = (n: RoutedNode): number => Math.hypot(n.x + n.width / 2 - point.x, n.y + n.height / 2 - point.y);
  const near = before.nodes.filter((n) => now.has(n.id)).sort((a, b) => far(a) - far(b))[0];
  if (near === undefined) return { x: 0, y: 0 };
  const there = now.get(near.id)!;
  return { x: there.x - near.x, y: there.y - near.y };
}

/**
 * Reading order. A flow with stages is already written in reading order. For any
 * other flow: from the start along the routes, a step after everything that leads
 * to it (routes back left out), earlier in the file first.
 */
export function readingOrder(workflow: WorkflowMetadata): string[] {
  const nodes = workflow.nodes;
  if (nodes.every((n) => n.stage !== undefined || n.recovery === true)) return nodes.map((n) => n.id);
  const index = new Map(nodes.map((n, i) => [n.id, i]));
  const out = new Map<string, string[]>(nodes.map((n) => [n.id, []]));
  for (const e of workflow.edges) if (index.has(e.from) && index.has(e.to)) out.get(e.from)!.push(e.to);
  const state = new Map<string, 'open' | 'done'>();
  const finished: string[] = [];
  const incoming = new Set(workflow.edges.map((e) => e.to));
  const roots = [...nodes].sort(
    (a, b) => Number(b.isStart === true) - Number(a.isStart === true) || Number(incoming.has(a.id)) - Number(incoming.has(b.id)) || index.get(a.id)! - index.get(b.id)!,
  );
  for (const root of roots) {
    if (state.has(root.id)) continue;
    const stack: { id: string; next: string[] }[] = [];
    const open = (id: string): void => {
      state.set(id, 'open');
      // The last one visited comes first in the order, so go through the file backwards.
      stack.push({ id, next: [...out.get(id)!].sort((a, b) => index.get(a)! - index.get(b)!) });
    };
    open(root.id);
    while (stack.length > 0) {
      const top = stack[stack.length - 1]!;
      const next = top.next.pop();
      if (next === undefined) {
        state.set(top.id, 'done');
        finished.push(top.id);
        stack.pop();
      } else if (!state.has(next)) open(next);
    }
  }
  // Roots without a way in from the start come after the flow itself, not before it.
  const order = finished.reverse();
  const start = nodes.find((n) => n.isStart === true);
  if (start !== undefined) {
    const reach = new Set([start.id]);
    const todo = [start.id];
    while (todo.length > 0) for (const t of out.get(todo.pop()!)!) if (!reach.has(t)) { reach.add(t); todo.push(t); }
    return [...order.filter((id) => reach.has(id)), ...order.filter((id) => !reach.has(id))];
  }
  return order;
}

/** The normal way: step by step through the stages, or else the longest path in reading order. */
function normalWay(workflow: WorkflowMetadata, order: string[], groups: RouteGroup[]): Set<string> {
  const byId = new Map(workflow.nodes.map((n) => [n.id, n]));
  const key = (a: string, b: string): string => `${a}\u0000${b}`;
  if (workflow.nodes.some((n) => n.stage !== undefined)) {
    const plain = order.filter((id) => byId.get(id)!.group === undefined && byId.get(id)!.recovery !== true);
    return new Set(plain.slice(1).map((id, i) => key(plain[i]!, id)));
  }
  const at = new Map(order.map((id, i) => [id, i]));
  const best = new Map<string, { length: number; prev?: string }>(order.map((id) => [id, { length: 0 }]));
  const ways = groups.filter((g) => at.get(g.to)! > at.get(g.from)!).sort((a, b) => at.get(a.from)! - at.get(b.from)!);
  for (const g of ways) {
    const length = best.get(g.from)!.length + 1;
    if (length > best.get(g.to)!.length) best.set(g.to, { length, prev: g.from });
  }
  let end: string | undefined = [...order].sort((a, b) => best.get(b)!.length - best.get(a)!.length)[0];
  const way = new Set<string>();
  while (end !== undefined) {
    const prev: string | undefined = best.get(end)?.prev;
    if (prev !== undefined) way.add(key(prev, end));
    end = prev;
  }
  return way;
}

interface Prepared {
  graph: ElkGraph;
  nodes: Omit<RoutedNode, 'x' | 'y'>[];
  edges: Omit<RoutedEdge, 'points' | 'labelBox'>[];
}

const BASE: Record<string, string> = {
  'elk.algorithm': 'layered',
  'elk.direction': 'DOWN',
  'elk.edgeRouting': 'ORTHOGONAL',
  'elk.layered.considerModelOrder.strategy': 'NODES_AND_EDGES',
  'elk.layered.cycleBreaking.strategy': 'MODEL_ORDER',
  'elk.layered.nodePlacement.strategy': 'NETWORK_SIMPLEX',
  'elk.layered.nodePlacement.favorStraightEdges': 'true',
  'elk.layered.feedbackEdges': 'true',
  'elk.layered.edgeLabels.centerLabelPlacementStrategy': 'TAIL_LAYER',
  'elk.edgeLabels.inline': 'false',
  'elk.layered.edgeLabels.sideSelection': 'SMART_DOWN',
  'elk.spacing.nodeNode': '36',
  'elk.spacing.edgeNode': '16',
  'elk.spacing.edgeEdge': '12',
  'elk.spacing.edgeLabel': '3',
  'elk.spacing.labelLabel': '6',
  'elk.spacing.labelNode': '6',
  'elk.layered.spacing.nodeNodeBetweenLayers': '28',
  'elk.layered.spacing.edgeNodeBetweenLayers': '14',
  'elk.layered.spacing.edgeEdgeBetweenLayers': '12',
};

const TIGHT: Record<string, string> = {
  'elk.spacing.nodeNode': '16',
  'elk.spacing.edgeNode': '10',
  'elk.spacing.edgeEdge': '8',
  'elk.layered.spacing.nodeNodeBetweenLayers': '22',
  'elk.layered.spacing.edgeNodeBetweenLayers': '10',
  'elk.layered.spacing.edgeEdgeBetweenLayers': '8',
};

/** Options ELK sometimes cannot combine; left out one after the other until the layout works. */
const FALLBACKS: string[][] = [
  [],
  ['elk.layered.feedbackEdges'],
  ['elk.layered.considerModelOrder.strategy'],
  ['elk.layered.feedbackEdges', 'elk.layered.considerModelOrder.strategy'],
];

export function prepareLayout(workflow: WorkflowMetadata, options: RoutedLayoutOptions = {}, ownPlace: ReadonlySet<string> = new Set(), narrow = false): Prepared {
  const failures = options.failureRoutes === true;
  const size = options.compact === true ? COMPACT : narrow ? NARROW : NORMAL;
  const shown = workflow.nodes.filter((n) => failures || n.recovery !== true);
  const ids = new Set(shown.map((n) => n.id));
  const order = readingOrder(workflow).filter((id) => ids.has(id));
  const at = new Map(order.map((id, i) => [id, i]));
  const byId = new Map(shown.map((n) => [n.id, n]));

  const routes = shownRoutes(workflow, failures);
  const lines = routes.filter((r) => !r.marker).map(({ marker: _, ...g }) => g);
  const marked = routes.filter((r) => r.marker);
  const markers = new Map<string, Omit<RouteMarker, 'lines'>[]>();
  const put = (id: string, m: Omit<RouteMarker, 'lines'>): void => void markers.set(id, [...(markers.get(id) ?? []), m]);
  for (const g of marked) {
    const words = g.routes !== undefined ? [...new Set(g.routes.map((r) => r.label ?? ''))].filter((l) => l !== '').join(', ') : (g.label ?? '');
    // The recovery step lists where it goes back to; what leads there is in the details.
    const from = byId.get(g.from)!;
    const lead = words !== '' && (from.recovery !== true || isEnd(from)) ? `${words} ` : '';
    put(g.from, { from: g.from, to: g.to, text: `${lead}→ ${isEnd(byId.get(g.to)!) ? byId.get(g.to)!.name.replace(/^to: /, '') : byId.get(g.to)!.name}`, edges: g.edges, ...(words !== '' ? { label: words } : {}) });
  }

  const way = normalWay(workflow, order, lines);
  const longest = Math.max(...shown.filter((n) => !isEnd(n)).map((n) => textWidth(n.name, size.font)), 0);
  const room = size.icon + 2 * size.padX;
  const boxWidth = Math.round(Math.min(Math.max(longest + room, size.min), size.max));
  /** The markers of one box, wrapped to its columns, and the room they need. */
  const fitMarkers = (id: string, width: number, columns: number): { own: RouteMarker[]; room: number } => {
    const column = (width - MARKER.gap * (columns - 1)) / columns;
    const own = (markers.get(id) ?? []).map((m) => ({ ...m, lines: wrapText(m.text, column, MARKER.font) }));
    let room = own.length > 0 ? MARKER.top : 0;
    for (let i = 0; i < own.length; i += columns) room += MARKER.pad + MARKER.line * Math.max(...own.slice(i, i + columns).map((m) => m.lines.length));
    return { own, room };
  };
  const nodes = order.map((id) => {
    const node = byId.get(id)!;
    if (isEnd(node)) {
      const { own, room: below } = fitMarkers(id, boxWidth - 2 * PILL.padX, 1);
      const text = wrapText(node.name, boxWidth - 2 * PILL.padX, PILL.font);
      const width = own.length > 0 ? boxWidth : Math.min(boxWidth, Math.ceil(Math.max(...text.map((l) => textWidth(l, PILL.font)))) + 2 * PILL.padX);
      return { id, width, height: 2 * PILL.padY + text.length * PILL.line + below, lines: text, markers: own, columns: 1 };
    }
    const nameLines = wrapText(node.name, boxWidth - room, size.font);
    // The recovery step stands below the map and lists the steps it goes back to in columns.
    const columns = node.recovery === true && options.compact !== true ? 3 : 1;
    const { own, room: below } = fitMarkers(id, boxWidth * columns - 2 * size.padX, columns);
    const height = 2 * size.padY + nameLines.length * size.line + (node.stepCount !== undefined ? NOTE_LINE : 0) + below;
    return { id, width: boxWidth * columns, height, lines: nameLines, markers: own, columns };
  });

  const edges = lines.map((g) => ({
    ...g,
    ...(g.label !== undefined && g.label !== '' && !repeats(g.label, byId.get(g.to)!.name) ? { labelText: drawnLabel(g, size.labelMax) } : {}),
    back: at.get(g.to)! <= at.get(g.from)!,
    main: way.has(`${g.from}\u0000${g.to}`),
  }));

  const graph: ElkGraph = {
    id: 'root',
    // The most careful placement takes minutes on a flow of 200 steps.
    layoutOptions: {
      ...BASE,
      ...(options.compact === true || narrow ? TIGHT : {}),
      'elk.padding': `[top=${size.margin},left=${size.margin},bottom=${size.margin},right=${size.margin}]`,
      ...(nodes.length > LARGE ? { 'elk.layered.nodePlacement.strategy': 'BRANDES_KOEPF' } : {}),
    },
    children: nodes.filter((n) => byId.get(n.id)!.recovery !== true).map((n) => ({ id: n.id, width: n.width, height: n.height })),
    edges: edges.map((e) => ({
      id: e.id,
      sources: [e.from],
      targets: [e.to],
      ...(e.labelText !== undefined
        ? { labels: [{ text: e.labelText, width: labelWidth(e.labelText), height: labelHeight(e.labelText), layoutOptions: { 'elk.edgeLabels.placement': ownPlace.has(e.id) ? 'CENTER' : 'TAIL' } }] }
        : {}),
      layoutOptions: {
        'elk.layered.priority.straightness': e.main ? '50' : '1',
        'elk.layered.priority.shortness': e.main ? '50' : '1',
      },
    })),
  };
  return { graph, nodes, edges };
}

/** Drop points that lie on a straight line between their neighbours. */
function tidy(points: RoutedPoint[]): RoutedPoint[] {
  return points.filter((p, i) => {
    const a = points[i - 1];
    const b = points[i + 1];
    if (a === undefined || b === undefined) return true;
    return !((Math.abs(a.x - p.x) < 0.01 && Math.abs(p.x - b.x) < 0.01) || (Math.abs(a.y - p.y) < 0.01 && Math.abs(p.y - b.y) < 0.01));
  });
}

const labelWidth = (text: string): number => Math.ceil(Math.max(...text.split('\n').map((row) => textWidth(row, LABEL_FONT)))) + 10;
const labelHeight = (text: string): number => text.split('\n').length * LABEL_HEIGHT;
const round = (n: number): number => Math.round(n * 10) / 10;

const touches = (p: RoutedBox, q: RoutedBox, gap: number): boolean =>
  p.x < q.x + q.width + gap && q.x < p.x + p.width + gap && p.y < q.y + q.height + gap && q.y < p.y + p.height + gap;

const between = (a: RoutedPoint, b: RoutedPoint): RoutedBox => ({
  x: Math.min(a.x, b.x),
  y: Math.min(a.y, b.y),
  width: Math.abs(a.x - b.x),
  height: Math.abs(a.y - b.y),
});

/** Where the arrow tip of a line is; the box it leads to is recognised by it, so nothing may cover it. */
function arrowBox(points: readonly RoutedPoint[]): RoutedBox {
  const end = points[points.length - 1]!;
  return { x: end.x - 4, y: end.y - 8, width: 8, height: 8 };
}

/**
 * Labels stand where ELK puts them: beside the start of their own line, even when that covers
 * a bit of another line. One that hits a box, an arrow tip or another label moves to the first free place along
 * its own line, best where no line is. Returns the lines whose label still has none.
 */
function placeLabels(nodes: RoutedNode[], edges: RoutedEdge[]): string[] {
  const lines = edges.map((e) => e.points.slice(1).map((b, i) => between(e.points[i]!, b)));
  const labelled = edges.map((_, i) => i).filter((i) => edges[i]!.labelBox !== undefined);
  const tips = edges.map((e) => arrowBox(e.points));
  const free = (box: RoutedBox, own: number): boolean =>
    !nodes.some((n) => touches(box, n, 1)) &&
    !tips.some((t, i) => i !== own && touches(box, t, 1)) && !labelled.some((i) => i !== own && touches(box, edges[i]!.labelBox!, 1));
  const clear = (box: RoutedBox, own: number): boolean => free(box, own) && !lines.some((segments, i) => i !== own && segments.some((s) => touches(box, s, 1)));
  const clashes = labelled.filter((i) => !free(edges[i]!.labelBox!, i));
  const left: string[] = [];
  for (const i of clashes) {
    const edge = edges[i]!;
    const { height } = edge.labelBox!;
    const start = edge.points[0]!;
    const find = (width: number, good: (box: RoutedBox, own: number) => boolean, near: boolean): RoutedBox | undefined => {
      for (let k = 1; k < edge.points.length; k++) {
        const [a, b] = [edge.points[k - 1]!, edge.points[k]!];
        const length = Math.hypot(b.x - a.x, b.y - a.y);
        for (let t = 0; t <= length; t += 6) {
          const p = { x: a.x + ((b.x - a.x) * t) / (length || 1), y: a.y + ((b.y - a.y) * t) / (length || 1) };
          const upright = Math.abs(a.x - b.x) < 0.01;
          const places = upright
            ? [{ x: p.x + 4, y: p.y - height / 2 }, { x: p.x - width - 4, y: p.y - height / 2 }, { x: p.x - width / 2, y: p.y - height / 2 }]
            : [{ x: p.x - width / 2, y: p.y - height / 2 }, { x: p.x - width / 2, y: p.y - height - 3 }, { x: p.x - width / 2, y: p.y + 3 }];
          for (const place of places) {
            const box = { x: round(place.x), y: round(place.y), width, height };
            const beside = box.x - start.x <= LABEL_GAP && start.x - box.x - width <= LABEL_GAP;
            if (box.x >= 0 && box.y >= 0 && (beside || !near) && good(box, i)) return box;
          }
        }
      }
      return undefined;
    };
    // A shorter text at the start of the line is better than the whole one far from it.
    const texts = [edge.labelText!, ...[18, 12, 8].map((max) => cutRows(edge.labelText!, max))];
    const spot = texts
      .flatMap((text) => [clear, free].map((good) => () => ({ text, box: find(labelWidth(text), good, true) })))
      .concat(() => ({ text: texts[0]!, box: find(labelWidth(texts[0]!), free, false) }))
      .reduce<{ text: string; box: RoutedBox | undefined } | undefined>((found, look) => (found?.box !== undefined ? found : look()), undefined);
    if (spot?.box !== undefined) {
      edge.labelBox = spot.box;
      edge.labelText = spot.text;
    } else left.push(edge.id);
  }
  return left;
}

export async function layoutWorkflow(workflow: WorkflowMetadata, engine: LayoutEngine, options: RoutedLayoutOptions = {}): Promise<RoutedLayout> {
  const layout = await layoutOnce(workflow, engine, options, false);
  if (options.compact === true || layout.width <= PAGE_WIDTH) return layout;
  const narrow = await layoutOnce(workflow, engine, options, true);
  return narrow.width <= PAGE_WIDTH ? narrow : layout;
}

async function layoutOnce(workflow: WorkflowMetadata, engine: LayoutEngine, options: RoutedLayoutOptions, narrow: boolean): Promise<RoutedLayout> {
  const key = layoutKey(workflow);
  let best: { layout: RoutedLayout; left: string[] } | undefined;
  // Labels at the start of their line keep the map narrow. Where one finds no free place,
  // ELK is asked again and keeps a place of its own for that label, and at last for all.
  const ownPlace = new Set<string>();
  for (let round = 0; round < 5; round++) {
    const prepared = prepareLayout(workflow, options, ownPlace, narrow);
    if (prepared.nodes.length === 0) return { key, width: 0, height: 0, nodes: [], edges: [] };
    const layout = fromElk(key, prepared, await run(workflow.id, prepared.graph, engine));
    const left = placeLabels(layout.nodes, layout.edges);
    if (left.length === 0) return bounded(layout);
    if (best === undefined || left.length < best.left.length) best = { layout, left };
    for (const id of round < 3 ? left : layout.edges.map((e) => e.id)) ownPlace.add(id);
  }
  // No place at all: the line stays and names its route when it is pointed at or opened.
  const stuck = new Set(best!.left);
  for (const e of best!.layout.edges) if (stuck.has(e.id)) delete e.labelBox;
  return bounded(best!.layout);
}

/** Move and size the map so that boxes, lines, arrow tips and labels all lie inside it. */
function bounded(layout: RoutedLayout): RoutedLayout {
  const tip = 5;
  const boxes: RoutedBox[] = [
    ...layout.nodes,
    ...layout.edges.flatMap((e) => (e.labelBox !== undefined ? [e.labelBox] : [])),
    ...layout.edges.flatMap((e) => e.points.map((p) => ({ x: p.x - tip, y: p.y - tip, width: 2 * tip, height: 2 * tip }))),
  ];
  const [left, top] = [Math.min(0, ...boxes.map((b) => b.x)), Math.min(0, ...boxes.map((b) => b.y))];
  const move = <P extends RoutedPoint>(p: P): P => ({ ...p, x: round(p.x - left), y: round(p.y - top) });
  return {
    ...layout,
    width: round(Math.max(layout.width, ...boxes.map((b) => b.x + b.width)) - left),
    height: round(Math.max(layout.height, ...boxes.map((b) => b.y + b.height)) - top),
    nodes: layout.nodes.map(move),
    edges: layout.edges.map((e) => ({ ...e, points: e.points.map(move), ...(e.labelBox !== undefined ? { labelBox: move(e.labelBox) } : {}) })),
  };
}

async function run(id: string, graph: ElkGraph, engine: LayoutEngine): Promise<ElkGraph> {
  let problem: unknown;
  for (const drop of FALLBACKS) {
    const copy = structuredClone(graph);
    for (const option of drop) delete copy.layoutOptions![option];
    try {
      return await engine.layout(copy);
    } catch (error) {
      problem = error;
    }
  }
  throw new Error(`No layout for ${id}: ${String((problem as Error)?.message ?? problem).slice(0, 200)}`);
}

function fromElk(key: string, { nodes, edges }: Prepared, laid: ElkGraph): RoutedLayout {
  const box = new Map(laid.children!.map((c) => [c.id, c]));
  const line = new Map(laid.edges!.map((e) => [e.id, e]));
  let width = laid.width ?? 0;
  let height = laid.height ?? 0;
  const margin = Math.min(...laid.children!.map((c) => c.x ?? 0), 24);
  const placed = nodes.map((n) => {
    const c = box.get(n.id);
    if (c !== undefined) return { ...n, x: round(c.x ?? 0), y: round(c.y ?? 0) };
    const own = { ...n, x: round(margin), y: round(height + 16) };
    height += n.height + 40;
    width = Math.max(width, n.width + 2 * margin);
    return own;
  });
  return {
    key,
    width: round(width),
    height: round(height),
    nodes: placed,
    edges: edges.map((e) => {
      const l = line.get(e.id)!;
      const points = (l.sections ?? []).flatMap((s) => [s.startPoint, ...(s.bendPoints ?? []), s.endPoint]).map((p) => ({ x: round(p.x), y: round(p.y) }));
      const label = l.labels?.[0];
      return {
        ...e,
        points: tidy(points),
        ...(label !== undefined ? { labelBox: { x: round(label.x ?? 0), y: round(label.y ?? 0), width: label.width, height: label.height } } : {}),
      };
    }),
  };
}

/** SVG path through the points, with rounded corners. */
export function roundedPath(points: RoutedPoint[], radius = 7): string {
  if (points.length === 0) return '';
  let d = `M${points[0]!.x} ${points[0]!.y}`;
  for (let i = 1; i < points.length - 1; i++) {
    const [a, c, b] = [points[i - 1]!, points[i]!, points[i + 1]!];
    const r = Math.min(radius, Math.hypot(a.x - c.x, a.y - c.y) / 2, Math.hypot(b.x - c.x, b.y - c.y) / 2);
    const near = (p: RoutedPoint): RoutedPoint => {
      const l = Math.hypot(p.x - c.x, p.y - c.y) || 1;
      return { x: round(c.x + ((p.x - c.x) * r) / l), y: round(c.y + ((p.y - c.y) * r) / l) };
    };
    const [p, q] = [near(a), near(b)];
    d += `L${p.x} ${p.y}Q${c.x} ${c.y} ${q.x} ${q.y}`;
  }
  const end = points[points.length - 1]!;
  return `${d}L${end.x} ${end.y}`;
}
