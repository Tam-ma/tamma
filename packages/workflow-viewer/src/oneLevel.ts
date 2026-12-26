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
function parentsOf(workflows: readonly WorkflowMetadata[], id: string): WorkflowMetadata[] {
  return workflows.filter((w) => w.id !== id && w.nodes.some((n) => targetOf(workflows, n)?.id === id));
}

const pill = (id: string, kind: 'entry' | 'exit', name: string, stage: string | undefined, more: Partial<WorkflowNode> = {}): WorkflowNode => ({
  id, name, className: '', kind, description: '', inputs: [], outputs: [], outcomes: [], interactions: [], ...(stage !== undefined ? { stage } : {}), ...more,
});

/**
 * What the map of one flow shows: its own steps and nothing of the flows they open. A step that
 * opens a flow says how many steps wait there. In a part of a larger flow, small markers name the
 * parts it is entered from and the parts it leads to; their words come from the larger flow.
 */
export function oneLevel(workflows: readonly WorkflowMetadata[], workflow: WorkflowMetadata): WorkflowMetadata {
  const counted = workflow.nodes.map((n) => {
    const target = targetOf(workflows, n);
    return target !== undefined && target.nodes.length > 0 ? { ...n, stepCount: stepCount(target) } : n;
  });
  if (!workflow.nodes.some(isEnd)) return { ...workflow, nodes: counted };

  const parent = parentsOf(workflows, workflow.id)[0];
  const box = parent?.nodes.find((n) => targetOf(workflows, n)?.id === workflow.id);
  const first = workflow.stages?.[0]?.id;
  const last = workflow.stages?.[workflow.stages.length - 1]?.id;
  const kinds = new Map(workflow.nodes.map((n) => [n.id, n]));
  const begins = (entry: WorkflowNode): string[] => workflow.edges.filter((e) => e.from === entry.id).map((e) => e.to);
  const pills = { in: new Map<string, WorkflowNode>(), out: new Map<string, WorkflowNode>() };
  const edges: WorkflowEdge[] = [];
  const starts = new Set<string>();
  const other = (id: string): { name: string; goTo?: string } => {
    const node = parent!.nodes.find((n) => n.id === id)!;
    const goTo = targetOf(workflows, node)?.id;
    return { name: node.name, ...(goTo !== undefined ? { goTo } : {}) };
  };

  for (const entry of workflow.nodes.filter((n) => n.kind === 'entry')) {
    // A stop leads to the end from everywhere; the larger flow shows those routes.
    const ways = box !== undefined ? parent!.edges.filter((e) => e.to === box.id && e.enterAt === entry.enterAt && e.kind !== 'stop') : [];
    for (const way of ways) {
      const id = `in:${way.from}`;
      const { name, goTo } = other(way.from);
      if (!pills.in.has(id)) pills.in.set(id, pill(id, 'entry', `from: ${name}`, first, goTo !== undefined ? { goTo } : {}));
      for (const to of begins(entry)) edges.push({ from: id, to, ...(way.label !== undefined ? { label: way.label } : {}) });
    }
    if (ways.length > 0) continue;
    if (entry.isStart === true) begins(entry).forEach((id) => starts.add(id));
    else if (box === undefined) {
      pills.in.set(entry.id, pill(entry.id, 'entry', entry.name, first));
      for (const to of begins(entry)) edges.push({ from: entry.id, to });
    }
  }

  for (const edge of workflow.edges) {
    if (kinds.get(edge.from)?.kind === 'entry') continue;
    const exit = kinds.get(edge.to);
    if (exit?.kind !== 'exit') {
      edges.push(edge);
      continue;
    }
    const way = box !== undefined ? parent!.edges.find((e) => e.from === box.id && e.label === exit.name) : undefined;
    const id = way !== undefined ? `out:${way.to}` : exit.id;
    const { name, goTo } = way !== undefined ? other(way.to) : { name: exit.name, goTo: undefined };
    const known = pills.out.get(id);
    // A marker that only a stop leads to is as hidden as the stop itself.
    const onlyStops = edge.kind === 'stop' && (known === undefined || known.recovery === true);
    pills.out.set(id, pill(id, 'exit', way !== undefined ? `to: ${name}` : name, last, { ...(goTo !== undefined ? { goTo } : {}), ...(onlyStops ? { recovery: true } : {}) }));
    edges.push({ ...edge, to: id });
  }

  const steps = counted.filter((n) => !isEnd(n)).map((n) => (starts.has(n.id) ? { ...n, isStart: true } : n));
  const hidden = [...pills.out.values()].filter((n) => n.recovery === true);
  return {
    ...workflow,
    nodes: [...pills.in.values(), ...steps.filter((n) => n.recovery !== true), ...[...pills.out.values()].filter((n) => n.recovery !== true), ...hidden, ...steps.filter((n) => n.recovery === true)],
    edges,
  };
}

const trails = new WeakMap<readonly WorkflowMetadata[], string[]>();

/**
 * The flows from the top down to this one. It follows the reader: opening a flow adds it, going
 * back cuts it. A reader who comes by a link gets the only way that leads here, if there is one.
 */
export function trailTo(workflows: readonly WorkflowMetadata[], id: string): string[] {
  const last = trails.get(workflows) ?? [];
  const at = last.indexOf(id);
  let trail: string[];
  if (at >= 0) trail = last.slice(0, at + 1);
  else {
    const tail = findWorkflow(workflows, last[last.length - 1]);
    if (tail?.nodes.some((n) => targetOf(workflows, n)?.id === id)) trail = [...last, id];
    else {
      trail = [id];
      for (let up = parentsOf(workflows, id); up.length === 1 && !trail.includes(up[0]!.id); up = parentsOf(workflows, up[0]!.id)) trail.unshift(up[0]!.id);
    }
  }
  trails.set(workflows, trail);
  return trail;
}
