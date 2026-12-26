import { describe, expect, it } from 'vitest';
import { buildGraph } from './layout';
import { buildMapLayout } from './mapLayout';
import type { WorkflowMetadata } from './types';

function makeNode(
  id: string,
  kind: WorkflowMetadata['nodes'][number]['kind'] = 'activity',
): WorkflowMetadata['nodes'][number] {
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
    expect(map.rails[0]?.routes).toBeUndefined();
    expect(map.rails[1]?.id).toBe('B__C__done__1');
    expect(map.rails[1]?.label).toBe('done');
    expect(map.rails[1]?.routes).toBeUndefined();
  });

  it('draws one line per (from, to) pair while preserving every route record in data', () => {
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

    expect(wf.edges).toHaveLength(7);

    const flow = buildGraph(wf);
    expect(flow.edges).toHaveLength(3);
    const abFlow = flow.edges.find((e) => e.source === 'A' && e.target === 'B')!;
    expect(abFlow.label).toBe('pass, skipped');
    expect(abFlow.data).toEqual({
      routes: [
        { index: 0, label: 'pass' },
        { index: 1, label: 'skipped' },
      ],
      count: 2,
    });

    const aeFlow = flow.edges.find((e) => e.source === 'A' && e.target === 'E')!;
    expect(aeFlow.label).toBe('4 routes');
    expect(aeFlow.data).toEqual({
      routes: [
        { index: 2, label: 'failed' },
        { index: 3, label: 'blocked' },
        { index: 4, label: 'denied' },
        { index: 5, label: 'timed_out' },
      ],
      count: 4,
    });

    const beFlow = flow.edges.find((e) => e.source === 'B' && e.target === 'E')!;
    expect(beFlow.label).toBe('done');
    expect(beFlow.data).toBeUndefined();

    const map = buildMapLayout(wf);
    expect(map.rails).toHaveLength(3);
    const abMap = map.rails.find((r) => r.from === 'A' && r.to === 'B')!;
    expect(abMap.label).toBe('pass, skipped');
    expect(abMap.routes).toEqual([
      { index: 0, label: 'pass' },
      { index: 1, label: 'skipped' },
    ]);

    const aeMap = map.rails.find((r) => r.from === 'A' && r.to === 'E')!;
    expect(aeMap.label).toBe('4 routes');
    expect(aeMap.routes).toEqual([
      { index: 2, label: 'failed' },
      { index: 3, label: 'blocked' },
      { index: 4, label: 'denied' },
      { index: 5, label: 'timed_out' },
    ]);

    const beMap = map.rails.find((r) => r.from === 'B' && r.to === 'E')!;
    expect(beMap.label).toBe('done');
    expect(beMap.routes).toBeUndefined();
  });

  it('Fix 3: keeps each parallel route as its own record even when labels repeat, and counts routes not distinct labels', () => {
    const wf: WorkflowMetadata = {
      id: 'same-label-parallel',
      name: 'Same Label Parallel',
      description: '',
      nodes: [makeNode('A'), makeNode('B'), makeNode('E', 'terminal')],
      edges: [
        // Two routes with identical label "Retry"
        { from: 'A', to: 'B', label: 'Retry' },
        { from: 'A', to: 'B', label: 'Retry' },
        // Four routes with only 2 distinct labels -> must count 4 routes, not 2 labels!
        { from: 'A', to: 'E', label: 'Retry' },
        { from: 'A', to: 'E', label: 'Retry' },
        { from: 'A', to: 'E', label: 'Fail' },
        { from: 'A', to: 'E', label: 'Fail' },
        // Two unlabeled routes
        { from: 'B', to: 'E' },
        { from: 'B', to: 'E' },
      ],
    };

    const flow = buildGraph(wf);
    expect(flow.edges).toHaveLength(3);

    const abFlow = flow.edges.find((e) => e.source === 'A' && e.target === 'B')!;
    expect(abFlow.label).toBe('Retry');
    expect(abFlow.data).toEqual({
      routes: [
        { index: 0, label: 'Retry' },
        { index: 1, label: 'Retry' },
      ],
      count: 2,
    });

    const aeFlow = flow.edges.find((e) => e.source === 'A' && e.target === 'E')!;
    expect(aeFlow.label).toBe('4 routes');
    expect(aeFlow.data).toEqual({
      routes: [
        { index: 2, label: 'Retry' },
        { index: 3, label: 'Retry' },
        { index: 4, label: 'Fail' },
        { index: 5, label: 'Fail' },
      ],
      count: 4,
    });

    const beFlow = flow.edges.find((e) => e.source === 'B' && e.target === 'E')!;
    expect(beFlow.data).toEqual({
      routes: [{ index: 6 }, { index: 7 }],
      count: 2,
    });

    const map = buildMapLayout(wf);
    expect(map.rails).toHaveLength(3);

    const abMap = map.rails.find((r) => r.from === 'A' && r.to === 'B')!;
    expect(abMap.label).toBe('Retry');
    expect(abMap.routes).toEqual([
      { index: 0, label: 'Retry' },
      { index: 1, label: 'Retry' },
    ]);

    const aeMap = map.rails.find((r) => r.from === 'A' && r.to === 'E')!;
    expect(aeMap.label).toBe('4 routes');
    expect(aeMap.routes).toEqual([
      { index: 2, label: 'Retry' },
      { index: 3, label: 'Retry' },
      { index: 4, label: 'Fail' },
      { index: 5, label: 'Fail' },
    ]);

    const beMap = map.rails.find((r) => r.from === 'B' && r.to === 'E')!;
    expect(beMap.routes).toEqual([{ index: 6 }, { index: 7 }]);
  });
});
