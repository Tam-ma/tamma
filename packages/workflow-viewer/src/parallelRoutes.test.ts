import { describe, expect, it } from 'vitest';
import { groupRoutes } from './routedLayout';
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

const lines = (wf: WorkflowMetadata) => groupRoutes(wf.edges, new Set(wf.nodes.map((n) => n.id)));

describe('one line per pair of steps', () => {
  it('keeps single routes as they are', () => {
    const wf: WorkflowMetadata = {
      id: 'linear',
      name: 'Linear',
      description: '',
      nodes: [makeNode('A'), makeNode('B'), makeNode('C', 'terminal')],
      edges: [
        { from: 'A', to: 'B', label: 'pass' },
        { from: 'B', to: 'C', label: 'done' },
        { from: 'B', to: 'Missing', label: 'nowhere' },
      ],
    };
    expect(lines(wf)).toMatchObject([
      { id: 'A__B__pass__0', from: 'A', to: 'B', label: 'pass' },
      { id: 'B__C__done__1', from: 'B', to: 'C', label: 'done' },
    ]);
  });

  it('names up to three routes, however long, and counts more', () => {
    const wf = (labels: string[]): WorkflowMetadata => ({ id: 'named', name: 'Named', description: '', nodes: [makeNode('A'), makeNode('B', 'terminal')], edges: labels.map((label) => ({ from: 'A', to: 'B', label })) });
    expect(lines(wf(['not answered', 'earlier answer unusable']))[0]?.label).toBe('not answered, earlier answer unusable');
    expect(lines(wf(['one', 'two', 'three', 'four']))[0]?.label).toBe('4 routes');
  });

  it('keeps every route of a pair as its own record, also with equal labels, and counts routes, not labels', () => {
    const wf: WorkflowMetadata = {
      id: 'parallel',
      name: 'Parallel',
      description: '',
      nodes: [makeNode('A'), makeNode('B'), makeNode('E', 'terminal')],
      edges: [
        { from: 'A', to: 'B', label: 'Retry' },
        { from: 'A', to: 'B', label: 'Retry' },
        { from: 'A', to: 'E', label: 'Retry' },
        { from: 'A', to: 'E', label: 'Retry' },
        { from: 'A', to: 'E', label: 'Fail' },
        { from: 'A', to: 'E', label: 'Fail' },
        { from: 'B', to: 'E' },
        { from: 'B', to: 'E' },
      ],
    };
    const [ab, ae, be] = lines(wf);
    expect(lines(wf)).toHaveLength(3);
    expect(ab).toMatchObject({ label: 'Retry', routes: [{ index: 0, label: 'Retry' }, { index: 1, label: 'Retry' }] });
    expect(ae?.label).toBe('4 routes');
    expect(ae?.routes?.map((r) => r.label)).toEqual(['Retry', 'Retry', 'Fail', 'Fail']);
    expect(be).toMatchObject({ label: '2 routes', routes: [{ index: 6 }, { index: 7 }] });
  });
});
