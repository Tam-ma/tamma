/*
 * No value imports, like routedLayout.ts: scripts/add-layouts.js runs this file in plain Node.
 */
import type { WorkflowEdge, WorkflowMetadata, WorkflowNode } from './types';

/** A way in or out of a flow that is a part of another one. Not a step, so it is never counted. */
export const isEnd = (node: Pick<WorkflowNode, 'kind'>): boolean => node.kind === 'entry' || node.kind === 'exit';

/** Steps a reader finds on the map of a flow; the shared recovery step belongs to the hidden failure routes. */
export const stepCount = (workflow: WorkflowMetadata): number => workflow.nodes.filter((n) => !isEnd(n) && n.recovery !== true).length;

export function findWorkflow(workflows: readonly WorkflowMetadata[], id: string | undefined): WorkflowMetadata | undefined {
  return id === undefined ? undefined : (workflows.find((w) => w.id === id) ?? workflows.find((w) => w.inventoryId === id));
}

/** The flow that a step opens, when it is in the dataset. */
export function targetOf(workflows: readonly WorkflowMetadata[], node: WorkflowNode): WorkflowMetadata | undefined {
  return node.subWorkflowResolves === true ? findWorkflow(workflows, node.subWorkflowTargetId ?? node.subWorkflowId) : undefined;
}

/** Flows with a step that opens this one. */
export function parentsOf(workflows: readonly WorkflowMetadata[], id: string): WorkflowMetadata[] {
  return workflows.filter((w) => w.id !== id && w.nodes.some((n) => targetOf(workflows, n)?.id === id));
}

const pill = (id: string, kind: 'entry' | 'exit', name: string, stage: string | undefined, more: Partial<WorkflowNode> = {}): WorkflowNode => ({
  id, name, className: '', kind, description: '', inputs: [], outputs: [], outcomes: [], interactions: [], ...(stage !== undefined ? { stage } : {}), ...more,
});

/**
 * What the map of one flow shows: its own steps and nothing of the flows they open. A step that
 * opens a flow says how many steps wait there. In a part of a larger flow, small markers name the
 * parts it is entered from and the parts it leads to; their words come from the larger flow.
 *
 * `parentId` is the flow the reader came from. Without it, only a part with a single larger flow
 * gets these names; otherwise the names in the file stay, because no larger flow is the right one.
 */
export function oneLevel(workflows: readonly WorkflowMetadata[], workflow: WorkflowMetadata, parentId?: string): WorkflowMetadata {
  const counted = workflow.nodes.map((n) => {
    const target = targetOf(workflows, n);
    return target !== undefined && target.nodes.length > 0 ? { ...n, stepCount: stepCount(target) } : n;
  });
  if (!workflow.nodes.some(isEnd)) return { ...workflow, nodes: counted };

  const parents = parentsOf(workflows, workflow.id);
  const parent = parents.find((w) => w.id === parentId) ?? (parents.length === 1 ? parents[0] : undefined);
  const boxes = new Set(parent?.nodes.filter((n) => targetOf(workflows, n)?.id === workflow.id).map((n) => n.id));
  const enters = (from: WorkflowMetadata, entry: WorkflowNode): boolean =>
    from.edges.some((e) => e.enterAt === entry.enterAt && from.nodes.some((n) => n.id === e.to && targetOf(workflows, n)?.id === workflow.id));
  const first = workflow.stages?.[0]?.id;
  const last = workflow.stages?.[workflow.stages.length - 1]?.id;
  const own = new Map(workflow.nodes.map((n) => [n.id, n]));
  const pills = new Map<string, { node: WorkflowNode; onlyStops: boolean }>();
  const entering: WorkflowEdge[] = [];
  const edges: WorkflowEdge[] = [];
  const starts = new Set<string>();

  /** The marker for a step of the larger flow. One that only stops lead to or from is as hidden as they are, and so is one for a failure step. */
  const marker = (kind: 'entry' | 'exit', way: WorkflowEdge, stop: boolean): string => {
    const other = kind === 'entry' ? way.from : way.to;
    const id = `${kind === 'entry' ? 'in' : 'out'}:${other}`;
    const node = parent!.nodes.find((n) => n.id === other);
    const goTo = node !== undefined ? targetOf(workflows, node)?.id : undefined;
    const known = pills.get(id);
    pills.set(id, {
      node: known?.node ?? pill(id, kind, `${kind === 'entry' ? 'from' : 'to'}: ${node?.name ?? other}`, kind === 'entry' ? first : last, goTo !== undefined ? { goTo } : {}),
      onlyStops: node?.recovery === true || (stop && (known?.onlyStops ?? true)),
    });
    return id;
  };

  for (const entry of workflow.nodes.filter((n) => n.kind === 'entry')) {
    const begins = workflow.edges.filter((e) => e.from === entry.id);
    const ways = parent?.edges.filter((e) => boxes.has(e.to) && e.enterAt === entry.enterAt) ?? [];
    for (const way of ways) {
      // The words of the larger flow; it is a stop when either flow says so.
      for (const begin of begins) {
        const kind = begin.kind === 'stop' ? 'stop' : (way.kind ?? begin.kind);
        const label = way.label ?? begin.label;
        entering.push({ from: marker('entry', way, kind === 'stop'), to: begin.to, ...(label !== undefined ? { label } : {}), ...(kind !== undefined ? { kind } : {}) });
      }
    }
    // The larger flow itself begins here, also when later ways lead back to the same step.
    const begun = entry.isStart === true && parent?.nodes.some((n) => boxes.has(n.id) && n.isStart === true) === true;
    if (ways.length > 0 && !begun) continue;
    // A way straight through to the end has no step that could be marked as the start.
    if (entry.isStart === true && begins.every((e) => e.kind !== 'stop' && own.get(e.to)?.kind !== 'exit')) begins.forEach((e) => starts.add(e.to));
    // Only another flow enters here, not the one the reader came from. A way in that nobody uses stays in sight.
    else if (ways.length === 0 && !(entry.isStart !== true && parent !== undefined && parents.some((p) => p !== parent && enters(p, entry)))) {
      pills.set(entry.id, { node: pill(entry.id, 'entry', entry.name, first), onlyStops: begins.length > 0 && begins.every((e) => e.kind === 'stop') });
      entering.push(...begins);
    }
  }

  for (const edge of [...entering, ...workflow.edges.filter((e) => own.get(e.from)?.kind !== 'entry')]) {
    const exit = own.get(edge.to);
    if (exit?.kind !== 'exit') {
      edges.push(edge);
      continue;
    }
    const ways = parent?.edges.filter((e) => boxes.has(e.from) && e.label === exit.name) ?? [];
    // It is a stop when either flow says so.
    for (const way of ways) {
      const stop = edge.kind === 'stop' || way.kind === 'stop';
      edges.push({ ...edge, to: marker('exit', way, stop), ...(stop ? { kind: 'stop' as const } : {}) });
    }
    if (ways.length > 0) continue;
    pills.set(exit.id, { node: pill(exit.id, 'exit', exit.name, last), onlyStops: edge.kind === 'stop' && (pills.get(exit.id)?.onlyStops ?? true) });
    edges.push(edge);
  }

  const all = [...pills.values()].map(({ node, onlyStops }) => (onlyStops ? { ...node, recovery: true } : node));
  const steps = counted.filter((n) => !isEnd(n)).map((n) => (starts.has(n.id) ? { ...n, isStart: true } : n));
  const normal = (n: WorkflowNode): boolean => n.recovery !== true;
  return {
    ...workflow,
    nodes: [
      ...all.filter((n) => normal(n) && n.kind === 'entry'),
      ...steps.filter(normal),
      ...all.filter((n) => normal(n) && n.kind === 'exit'),
      ...all.filter((n) => !normal(n)),
      ...steps.filter((n) => !normal(n)),
    ],
    edges,
  };
}

/** The flows from the top down to this one, as far as there is only one way: for a reader who comes by a link. */
export function onlyTrail(workflows: readonly WorkflowMetadata[], id: string): string[] {
  const trail = [id];
  for (let up = parentsOf(workflows, id); up.length === 1 && !trail.includes(up[0]!.id); up = parentsOf(workflows, up[0]!.id)) trail.unshift(up[0]!.id);
  return trail;
}

/**
 * The trail after opening another flow: one level down, or back up. A marker of a part leads to a
 * flow `beside` this one, so there the way goes on from the larger flow, also when this part has a
 * step that opens the same flow.
 */
export function nextTrail(workflows: readonly WorkflowMetadata[], trail: readonly string[], id: string, beside = false): string[] {
  const way = beside ? trail.slice(0, -1) : trail;
  const at = way.indexOf(id);
  if (at >= 0) return way.slice(0, at + 1);
  const opens = (from: string | undefined): boolean => findWorkflow(workflows, from)?.nodes.some((n) => targetOf(workflows, n)?.id === id) === true;
  if (opens(way[way.length - 1])) return [...way, id];
  return onlyTrail(workflows, id);
}

/**
 * The first known way that still leads to this flow; `kept` is what the page saved, `walked` what
 * this map saw. `null` says that the page saves the way and has none here: then nothing is guessed.
 */
export function trailTo(workflows: readonly WorkflowMetadata[], id: string, kept: readonly string[] | null | undefined, walked: readonly string[] | undefined): string[] {
  for (const trail of kept === null ? [] : [kept, walked]) {
    const at = trail?.indexOf(id) ?? -1;
    if (at >= 0 && trail!.slice(0, at).every((flow, i) => findWorkflow(workflows, flow)?.nodes.some((n) => targetOf(workflows, n)?.id === trail![i + 1]))) return trail!.slice(0, at + 1);
  }
  return onlyTrail(workflows, id);
}
