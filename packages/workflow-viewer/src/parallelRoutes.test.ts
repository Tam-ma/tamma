import { describe, expect, it } from 'vitest';
import { buildGraph } from './layout';
import { buildMapLayout } from './mapLayout';
import type { WorkflowMetadata } from './types';

function makeNode(id: string, kind: WorkflowMetadata['nodes'][number]['kind'] = 'activity'): WorkflowMetadata['nodes'][number] {
  return {
    id,
    name: id,
    className: 'TestNode',
    kind,
    description: '',
    inputs: [],
    outputs: [],
    outcomes: [],
    interactions: [],
  };
}

describe('parallel route grouping in layout and mapLayout', () => {
  it('leaves graphs without parallel routes completely unchanged', () => {
    const wf: WorkflowMetadata = {
      id: 'linear',
      name: 'Linear',
      description: '',
      nodes: [makeNode('A'), makeNode('B'), makeNode('C', 'terminal')],
      edges: [
        { from: 'A', to: 'B', label: 'pass' },
        { from: 'B', to: 'C', label: 'done' },
      ],
    };

    const flow = buildGraph(wf);
    expect(flow.edges).toHaveLength(2);
    expect(flow.edges[0]?.id).toBe('A__B__pass__0');
    expect(flow.edges[0]?.label).toBe('pass');
    expect(flow.edges[0]?.data).toBeUndefined();
    expect(flow.edges[1]?.id).toBe('B__C__done__1');
    expect(flow.edges[1]?.label).toBe('done');

    const map = buildMapLayout(wf);
    expect(map.rails).toHaveLength(2);
    expect(map.rails[0]?.id).toBe('A__B__pass__0');
    expect(map.rails[0]?.label).toBe('pass');
    expect(map.rails[0]?.labels).toBeUndefined();
    expect(map.rails[1]?.id).toBe('B__C__done__1');
    expect(map.rails[1]?.label).toBe('done');
    expect(map.rails[1]?.labels).toBeUndefined();
  });

  it('draws one line per (from, to) pair with readable combined labels while keeping every route in workflow.edges', () => {
    const wf: WorkflowMetadata = {
      id: 'parallel',
      name: 'Parallel',
      description: '',
      nodes: [makeNode('A'), makeNode('B'), makeNode('E', 'terminal')],
      edges: [
        { from: 'A', to: 'B', label: 'pass' },
        { from: 'A', to: 'B', label: 'skipped' },
        { from: 'A', to: 'E', label: 'failed' },
        { from: 'A', to: 'E', label: 'blocked' },
        { from: 'A', to: 'E', label: 'denied' },
        { from: 'A', to: 'E', label: 'timed_out' },
        { from: 'B', to: 'E', label: 'done' },
      ],
    };

    // Data retains all 7 edges untouched.
    expect(wf.edges).toHaveLength(7);

    // React Flow graph collapses into 3 lines: (A->B), (A->E), (B->E).
    const flow = buildGraph(wf);
    expect(flow.edges).toHaveLength(3);
    const abFlow = flow.edges.find((e) => e.source === 'A' && e.target === 'B')!;
    expect(abFlow.label).toBe('pass, skipped');
    expect(abFlow.data).toEqual({ labels: ['pass', 'skipped'], count: 2 });

    const aeFlow = flow.edges.find((e) => e.source === 'A' && e.target === 'E')!;
    expect(aeFlow.label).toBe('4 routes');
    expect(aeFlow.data).toEqual({ labels: ['failed', 'blocked', 'denied', 'timed_out'], count: 4 });

    const beFlow = flow.edges.find((e) => e.source === 'B' && e.target === 'E')!;
    expect(beFlow.label).toBe('done');
    expect(beFlow.data).toBeUndefined();

    // Subway map layout also collapses into 3 rails with full labels attached for LinkDetailPopup.
    const map = buildMapLayout(wf);
    expect(map.rails).toHaveLength(3);
    const abMap = map.rails.find((r) => r.from === 'A' && r.to === 'B')!;
    expect(abMap.label).toBe('pass, skipped');
    expect(abMap.labels).toEqual(['pass', 'skipped']);

    const aeMap = map.rails.find((r) => r.from === 'A' && r.to === 'E')!;
    expect(aeMap.label).toBe('4 routes');
    expect(aeMap.labels).toEqual(['failed', 'blocked', 'denied', 'timed_out']);

    const beMap = map.rails.find((r) => r.from === 'B' && r.to === 'E')!;
    expect(beMap.label).toBe('done');
    expect(beMap.labels).toBeUndefined();
  });
});
