import dagre from '@dagrejs/dagre';
import { Position, type Node, type Edge } from '@xyflow/react';
import type { WorkflowMetadata } from './types';
import type { WorkflowNodeData } from './nodes';

const NODE_WIDTH = 210;
const NODE_HEIGHT = 76;

export interface LaidOutGraph {
  nodes: Node<WorkflowNodeData>[];
  edges: Edge[];
}

/**
 * Convert a {@link WorkflowMetadata} graph into React Flow nodes + edges,
 * laid out top-to-bottom with dagre (matches the wiki's dagre dependency).
 *
 * Pure function — no React, no DOM — so it can be unit-tested and reused.
 */
export function buildGraph(workflow: WorkflowMetadata): LaidOutGraph {
  const g = new dagre.graphlib.Graph();
  g.setGraph({
    rankdir: 'TB',
    nodesep: 60,
    ranksep: 90,
    marginx: 24,
    marginy: 24,
  });
  g.setDefaultEdgeLabel(() => ({}));

  for (const node of workflow.nodes) {
    g.setNode(node.id, { width: NODE_WIDTH, height: NODE_HEIGHT });
  }

  // Only lay out edges whose endpoints both exist as nodes.
  const nodeIds = new Set(workflow.nodes.map((n) => n.id));
  const validEdges = workflow.edges.filter(
    (e) => nodeIds.has(e.from) && nodeIds.has(e.to),
  );

  // Group parallel routes between the same (from, to) pair into one visual line
  // so edges never render directly on top of each other. Pairs with a single
  // edge keep their exact id/label/shape so graphs without parallel routes are
  // completely unchanged.
  const grouped = new Map<string, { from: string; to: string; firstIndex: number; edges: typeof validEdges }>();
  validEdges.forEach((edge, i) => {
    const key = `${edge.from}\u0000${edge.to}`;
    const existing = grouped.get(key);
    if (existing) {
      existing.edges.push(edge);
    } else {
      grouped.set(key, { from: edge.from, to: edge.to, firstIndex: i, edges: [edge] });
    }
  });

  for (const group of grouped.values()) {
    g.setEdge(group.from, group.to);
  }

  dagre.layout(g);

  const nodes: Node<WorkflowNodeData>[] = workflow.nodes.map((node) => {
    const laid = g.node(node.id);
    // dagre returns center coordinates; React Flow uses top-left.
    const x = (laid?.x ?? 0) - NODE_WIDTH / 2;
    const y = (laid?.y ?? 0) - NODE_HEIGHT / 2;
    return {
      id: node.id,
      type: 'workflowNode',
      position: { x, y },
      data: { node },
      sourcePosition: Position.Bottom,
      targetPosition: Position.Top,
      width: NODE_WIDTH,
      height: NODE_HEIGHT,
    };
  });

  const edges: Edge[] = [...grouped.values()].map((group) => {
    if (group.edges.length === 1) {
      const edge = group.edges[0]!;
      return {
        id: `${edge.from}__${edge.to}__${edge.label ?? ''}__${group.firstIndex}`,
        source: edge.from,
        target: edge.to,
        label: edge.label,
        type: 'smoothstep',
        labelStyle: { fill: '#a1a1aa', fontSize: 10 },
        labelBgStyle: { fill: '#18181b', fillOpacity: 0.9 },
        labelBgPadding: [4, 6],
        labelBgBorderRadius: 4,
        style: { stroke: '#52525b', strokeWidth: 1.5 },
      };
    }

    const distinctLabels: string[] = [];
    for (const e of group.edges) {
      const text = e.label !== undefined && e.label !== '' ? e.label : '(unconditional)';
      if (!distinctLabels.includes(text)) {
        distinctLabels.push(text);
      }
    }
    const joined = distinctLabels.join(', ');
    const summaryLabel =
      distinctLabels.length <= 3 && joined.length <= 36
        ? joined
        : `${group.edges.length} routes`;

    return {
      id: `${group.from}__${group.to}__multi__${group.firstIndex}`,
      source: group.from,
      target: group.to,
      label: summaryLabel,
      data: { labels: distinctLabels, count: group.edges.length },
      type: 'smoothstep',
      labelStyle: { fill: '#a1a1aa', fontSize: 10 },
      labelBgStyle: { fill: '#18181b', fillOpacity: 0.9 },
      labelBgPadding: [4, 6],
      labelBgBorderRadius: 4,
      style: { stroke: '#52525b', strokeWidth: 1.5 },
    };
  });

  return { nodes, edges };
}
