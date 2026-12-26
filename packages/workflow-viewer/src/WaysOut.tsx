import type { WorkflowMetadata } from './types';

export interface WayOut {
  /** What happened; undefined for the only way on. */
  label?: string | undefined;
  /** Name of the step, part or flow it leads to. */
  to: string;
}

/** Every way out of a step, also those that the map leaves out until they are asked for. */
export function waysOut(workflow: WorkflowMetadata, stepId: string): WayOut[] {
  const names = new Map(workflow.nodes.map((n) => [n.id, n.name.replace(/^to: /, '')]));
  const seen = new Set<string>();
  return workflow.edges.flatMap((e) => {
    const way = { label: e.label, to: names.get(e.to) ?? e.to };
    const key = JSON.stringify(way);
    if (e.from !== stepId || seen.has(key)) return [];
    seen.add(key);
    return [way];
  });
}

/** Outcomes with where they lead; an outcome without a route stays visible as such. */
export function WaysOut({ ways, outcomes }: { ways: readonly WayOut[]; outcomes: readonly string[] }) {
  const rest = outcomes.filter((o) => !ways.some((w) => w.label === o));
  return (
    <ul className="twv-interactions">
      {ways.map((w) => (
        <li key={`${w.label}\u0000${w.to}`}>{w.label !== undefined && w.label !== '' ? `${w.label} → ${w.to}` : w.to}</li>
      ))}
      {rest.map((o) => (
        <li key={o}>{o}</li>
      ))}
    </ul>
  );
}
