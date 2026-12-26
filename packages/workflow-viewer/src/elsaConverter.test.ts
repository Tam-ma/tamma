import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { afterEach, describe, expect, it } from 'vitest';
import {
  BUILTIN_ELSA_ACTIVITY_TYPES,
  CODED_FLOW_DESCRIPTION,
  ElsaConversionError,
  convertElsaDataset,
  convertElsaWorkflow,
  matchesSemVerRange,
} from './elsaConverter';
import { buildGraph } from './layout';
import { buildMapLayout } from './mapLayout';

const __dirname = dirname(fileURLToPath(import.meta.url));
const CLI_PATH = resolve(__dirname, '..', 'scripts', 'convert-elsa.js');

/** Tiny synthetic Elsa Flowchart definition. */
function makeFlowchart(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    definitionId: 'make-tea',
    name: 'Make Tea',
    description: 'A tiny synthetic flowchart example.',
    version: 1,
    customProperties: {
      'tamma:flowVersion': '1.0.0',
    },
    variables: [],
    root: {
      id: 'MainFlowchart',
      type: 'Elsa.Flowchart',
      version: 1,
      activities: [
        {
          id: 'BoilWater',
          name: 'Boil Water',
          type: 'Elsa.WriteLine',
          metadata: { displayText: 'Boil water', description: 'Heat the kettle.' },
          text: {
            typeName: 'String',
            expression: { type: 'Literal', value: 'boiling' },
          },
        },
        {
          id: 'HasTeaBag',
          name: 'Has Tea Bag',
          type: 'Elsa.FlowDecision',
        },
        {
          id: 'SteepSubFlow',
          name: 'Steep Sub Flow',
          type: 'Elsa.DispatchWorkflow',
          workflowDefinitionId: {
            typeName: 'String',
            expression: { type: 'Literal', value: 'steep-leaves' },
          },
        },
        {
          id: 'Done',
          name: 'Done',
          type: 'Elsa.Finish',
        },
      ],
      connections: [
        { source: { activity: 'BoilWater' }, target: { activity: 'HasTeaBag' } },
        { source: { activity: 'HasTeaBag', port: 'True' }, target: { activity: 'SteepSubFlow' } },
        { source: { activity: 'HasTeaBag', port: 'False' }, target: { activity: 'Done' } },
        { source: { activity: 'SteepSubFlow' }, target: { activity: 'Done' } },
      ],
    },
    ...overrides,
  };
}

/** Tiny synthetic engine-exported CatalogFlowGraph JSON. */
function makeEngineGraph(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    schema_version: 1,
    workflow_id: 'bake-loaf',
    name: 'Bake Loaf',
    description: 'A tiny synthetic exported graph.',
    version: '1.0.0',
    uses_routes: true,
    note: 'Static routes from the flow policy; runtime pauses from a step itself are outside this list.',
    start_stages: ['mix'],
    stages: [
      {
        stage_id: 'mix',
        title: 'Mix Dough',
        role: 'developer',
        kind: 'work',
        max_retries: 1,
        when: [{ input: 'mode', in: ['full'] }],
        for_each: { from_stage: 'prep', max: 4, mode: 'sequential', on_error: 'stop' },
      },
      {
        stage_id: 'check',
        title: 'Check Dough',
        role: 'reviewer',
        kind: 'review_vote',
        max_retries: 0,
      },
      {
        stage_id: 'approve',
        title: 'Approve Oven',
        role: 'developer',
        kind: 'gate',
        timeout: 'none',
        max_retries: 0,
      },
      {
        stage_id: 'oven',
        title: 'Run Oven',
        role: 'developer',
        kind: 'work',
        sub_flow: { workflow_id: 'oven-cycle', version: '^1.0.0' },
        max_retries: 0,
      },
    ],
    ends: [
      { id: 'end:complete', kind: 'complete', outcome: 'completed' },
      { id: 'end:escalate:stage_failed', kind: 'escalate', reason: 'stage_failed' },
      { id: 'end:halt:cancelled', kind: 'halt', reason: 'cancelled' },
    ],
    routes: [
      { from: 'mix', to: 'check', result: 'pass', actor: 'engine', is_default: false },
      {
        from: 'mix',
        to: 'mix',
        result: 'failed',
        actor: 'engine',
        loop: { name: 'retry', max: 1, exhausted: false },
        is_default: true,
      },
      {
        from: 'mix',
        to: 'end:escalate:stage_failed',
        result: 'failed',
        actor: 'engine',
        loop: { name: 'retry', max: 1, exhausted: true },
        is_default: false,
      },
      { from: 'check', to: 'approve', result: 'pass', actor: 'engine', is_default: false },
      {
        from: 'check',
        to: 'mix',
        result: 'revise',
        actor: 'engine',
        loop: { name: 'rework', max: 2, exhausted: false },
        is_default: false,
      },
      {
        from: 'approve',
        to: 'oven',
        result: 'go',
        choice: 'go',
        actor: 'person',
        is_default: false,
      },
      {
        from: 'approve',
        to: 'mix',
        result: 'redo',
        choice: 'redo',
        actor: 'person',
        loop: { name: 'rework', max: 2, exhausted: false },
        reset: ['rework'],
        is_default: false,
      },
      {
        from: 'approve',
        to: 'end:halt:cancelled',
        result: 'stop',
        choice: 'stop',
        actor: 'person',
        is_default: false,
      },
      { from: 'oven', to: 'end:complete', result: 'completed', actor: 'engine', is_default: false },
    ],
    ...overrides,
  };
}

describe('convertElsaWorkflow — Elsa Flowchart input', () => {
  it('converts activities and connections with exact complete edge set', () => {
    const wf = convertElsaWorkflow(makeFlowchart());

    expect(wf.id).toBe('make-tea');
    expect(wf.flowId).toBe('make-tea');
    expect(wf.version).toBe('1.0.0');
    expect(wf.name).toBe('Make Tea');
    expect(wf.description).toBe('A tiny synthetic flowchart example.');
    expect(wf.parsed).toBe(true);

    expect(wf.nodes.map((n) => [n.id, n.kind])).toEqual([
      ['BoilWater', 'activity'],
      ['HasTeaBag', 'decision'],
      ['SteepSubFlow', 'dispatch-subworkflow'],
      ['Done', 'terminal'],
    ]);
    expect(wf.nodes[0]?.isStart).toBe(true);
    expect(wf.nodes[2]?.subWorkflowId).toBe('steep-leaves');

    expect(wf.edges).toEqual([
      { from: 'BoilWater', to: 'HasTeaBag' },
      { from: 'HasTeaBag', to: 'SteepSubFlow', label: 'True' },
      { from: 'HasTeaBag', to: 'Done', label: 'False' },
      { from: 'SteepSubFlow', to: 'Done' },
    ]);
  });

  it('adds the coded-flow description to BrainCell generic-loop flowcharts without catalogSpec', () => {
    const coded = makeFlowchart({
      definitionId: 'coded-loop',
      name: 'Coded Loop',
      description: 'Runs steps via C# policy.',
      root: {
        id: 'Root',
        type: 'Elsa.Flowchart',
        activities: [
          { id: 'Init', type: 'Tamma.BrainCell.RepoGitInitActivity' },
          { id: 'Prepare', type: 'Tamma.BrainCell.RepoGitPrepareStepActivity' },
          { id: 'Step', type: 'Tamma.BrainCell.WaitForDesktopStepActivity' },
          { id: 'Gate', type: 'Tamma.BrainCell.WaitForHumanResponseActivity' },
          { id: 'Advance', type: 'Tamma.BrainCell.RepoGitAdvanceActivity' },
          { id: 'Report', type: 'Tamma.BrainCell.RepoGitReportActivity' },
          { id: 'End', type: 'Elsa.Finish' },
        ],
        connections: [
          { source: { activity: 'Init' }, target: { activity: 'Prepare' } },
          { source: { activity: 'Prepare', port: 'ExecuteStep' }, target: { activity: 'Step' } },
          { source: { activity: 'Prepare', port: 'Approve' }, target: { activity: 'Gate' } },
          { source: { activity: 'Prepare', port: 'Terminal' }, target: { activity: 'Report' } },
          { source: { activity: 'Step', port: 'Succeeded' }, target: { activity: 'Advance' } },
          { source: { activity: 'Gate', port: 'Responded' }, target: { activity: 'Advance' } },
          { source: { activity: 'Advance' }, target: { activity: 'Prepare' } },
          { source: { activity: 'Report' }, target: { activity: 'End' } },
        ],
      },
    });

    const wf = convertElsaWorkflow(coded);
    expect(wf.description).toContain(CODED_FLOW_DESCRIPTION);
    expect(wf.nodes.map((n) => [n.id, n.kind])).toEqual([
      ['Init', 'activity'],
      ['Prepare', 'decision'],
      ['Step', 'wait/bookmark'],
      ['Gate', 'gate'],
      ['Advance', 'activity'],
      ['Report', 'activity'],
      ['End', 'terminal'],
    ]);
    expect(wf.edges).toEqual([
      { from: 'Init', to: 'Prepare' },
      { from: 'Prepare', to: 'Step', label: 'ExecuteStep' },
      { from: 'Prepare', to: 'Gate', label: 'Approve' },
      { from: 'Prepare', to: 'Report', label: 'Terminal' },
      { from: 'Step', to: 'Advance', label: 'Succeeded' },
      { from: 'Gate', to: 'Advance', label: 'Responded' },
      { from: 'Advance', to: 'Prepare' },
      { from: 'Report', to: 'End' },
    ]);
  });

  it('rejects raw tamma:catalogSpec definitions and tells caller to export graph from the engine', () => {
    const rawCatalog = makeFlowchart({
      customProperties: {
        'tamma:flowVersion': '1.0.0',
        'tamma:catalogSpec': { stages: [{ stage_id: 'a', title: 'A', role: 'developer', kind: 'work' }] },
      },
    });

    expect(() => convertElsaWorkflow(rawCatalog)).toThrowError(
      expect.objectContaining({
        name: 'ElsaConversionError',
        code: 'UNSUPPORTED_CATALOG_SPEC',
      }),
    );
  });

  it('throws on unknown activity type, dangling connections, unsupported root, and duplicate ids', () => {
    expect(() =>
      convertElsaWorkflow(
        makeFlowchart({
          root: {
            id: 'F',
            type: 'Elsa.Flowchart',
            activities: [{ id: 'A', type: 'Unknown.Type' }],
            connections: [],
          },
        }),
      ),
    ).toThrowError(expect.objectContaining({ code: 'UNKNOWN_NODE_TYPE' }));

    expect(() =>
      convertElsaWorkflow(
        makeFlowchart({
          root: {
            id: 'F',
            type: 'Elsa.Flowchart',
            activities: [{ id: 'A', type: 'Elsa.WriteLine' }],
            connections: [{ source: { activity: 'A' }, target: { activity: 'Ghost' } }],
          },
        }),
      ),
    ).toThrowError(expect.objectContaining({ code: 'DANGLING_CONNECTION' }));

    expect(() =>
      convertElsaWorkflow({
        definitionId: 'seq',
        name: 'Seq',
        root: { id: 'S', type: 'Elsa.Sequence', activities: [] },
      }),
    ).toThrowError(expect.objectContaining({ code: 'UNSUPPORTED_ROOT' }));

    expect(() =>
      convertElsaWorkflow(
        makeFlowchart({
          root: {
            id: 'F',
            type: 'Elsa.Flowchart',
            activities: [
              { id: 'Dup', type: 'Elsa.WriteLine' },
              { id: 'Dup', type: 'Elsa.Finish' },
            ],
            connections: [],
          },
        }),
      ),
    ).toThrowError(expect.objectContaining({ code: 'DUPLICATE_ID' }));

    expect(BUILTIN_ELSA_ACTIVITY_TYPES['Elsa.Finish']?.kind).toBe('terminal');
  });
});

describe('convertElsaWorkflow — engine CatalogFlowGraph JSON input', () => {
  it('converts stages, ends, complete edge set, and preserves when, for_each, loop caps, and resets', () => {
    const wf = convertElsaWorkflow(makeEngineGraph());

    expect(wf.id).toBe('bake-loaf');
    expect(wf.flowId).toBe('bake-loaf');
    expect(wf.version).toBe('1.0.0');
    expect(wf.note).toContain('Static routes');
    expect(wf.parsed).toBe(true);

    expect(wf.nodes.map((n) => [n.id, n.kind])).toEqual([
      ['mix', 'activity'],
      ['check', 'decision'],
      ['approve', 'gate'],
      ['oven', 'dispatch-subworkflow'],
      ['end:complete', 'terminal'],
      ['end:escalate:stage_failed', 'terminal'],
      ['end:halt:cancelled', 'terminal'],
    ]);

    const mix = wf.nodes[0]!;
    expect(mix.isStart).toBe(true);
    expect(mix.interactions).toContain('When: input.mode in [full]');
    expect(mix.interactions).toContain("For each from 'prep' (max 4, sequential, on_error: stop)");

    const oven = wf.nodes[3]!;
    expect(oven.subWorkflowId).toBe('oven-cycle');
    expect(oven.subWorkflowVersion).toBe('^1.0.0');

    const failEnd = wf.nodes.find((n) => n.id === 'end:escalate:stage_failed')!;
    expect(failEnd.description).toContain('escalate');
    expect(failEnd.description).toContain('stage_failed');

    // Assert COMPLETE edge set (no invented edges, no missing edges).
    expect(wf.edges).toEqual([
      { from: 'mix', to: 'check', label: 'pass' },
      { from: 'mix', to: 'mix', label: 'failed [retry, max 1] (default)' },
      { from: 'mix', to: 'end:escalate:stage_failed', label: 'failed [retry max 1 used up]' },
      { from: 'check', to: 'approve', label: 'pass' },
      { from: 'check', to: 'mix', label: 'revise [loop rework, max 2]' },
      { from: 'approve', to: 'oven', label: 'go' },
      { from: 'approve', to: 'mix', label: 'redo [loop rework, max 2, resets: rework]' },
      { from: 'approve', to: 'end:halt:cancelled', label: 'stop' },
      { from: 'oven', to: 'end:complete', label: 'completed' },
    ]);
  });

  it('maps local_flow and forge.pr.checks.wait cleanly and fails loudly on unknown stage kind or dangling route', () => {
    const graph = makeEngineGraph({
      start_stages: ['prep'],
      stages: [
        {
          stage_id: 'prep',
          title: 'Prep',
          role: 'developer',
          kind: 'bookkeeping',
          local_flow: 'run.worktrees.prepare',
          max_retries: 0,
        },
        {
          stage_id: 'wait',
          title: 'Wait CI',
          role: 'developer',
          kind: 'bookkeeping',
          call: { type: 'tracker_action', key: 'forge.pr.checks.wait' },
          max_retries: 0,
        },
      ],
      ends: [{ id: 'end:complete', kind: 'complete', outcome: 'completed' }],
      routes: [
        { from: 'prep', to: 'wait', result: 'pass', actor: 'engine', is_default: false },
        { from: 'wait', to: 'end:complete', result: 'passed', actor: 'engine', is_default: false },
      ],
    });

    const wf = convertElsaWorkflow(graph);
    expect(wf.nodes[0]?.kind).toBe('dispatch-subworkflow');
    expect(wf.nodes[0]?.subWorkflowId).toBe('run.worktrees.prepare');
    expect(wf.nodes[1]?.kind).toBe('wait/bookmark');

    expect(() =>
      convertElsaWorkflow(
        makeEngineGraph({
          stages: [{ stage_id: 'x', title: 'X', role: 'developer', kind: 'unknown_kind', max_retries: 0 }],
          start_stages: ['x'],
          ends: [],
          routes: [],
        }),
      ),
    ).toThrowError(expect.objectContaining({ code: 'UNKNOWN_NODE_TYPE' }));

    expect(() =>
      convertElsaWorkflow(
        makeEngineGraph({
          routes: [{ from: 'mix', to: 'ghost', result: 'pass', actor: 'engine', is_default: false }],
        }),
      ),
    ).toThrowError(expect.objectContaining({ code: 'DANGLING_CONNECTION' }));
  });
});

describe('convertElsaDataset — multi-version loading, version-aware subWorkflowResolves, and determinism', () => {
  it('evaluates semver ranges identically to FlowVersionRange', () => {
    expect(matchesSemVerRange('1.2.3', '1.2.3')).toBe(true);
    expect(matchesSemVerRange('1.2.4', '1.2.3')).toBe(false);
    expect(matchesSemVerRange('1.5.0', '^1.2.0')).toBe(true);
    expect(matchesSemVerRange('1.1.9', '^1.2.0')).toBe(false);
    expect(matchesSemVerRange('2.0.0', '^1.2.0')).toBe(false);
    expect(matchesSemVerRange('1.2.9', '~1.2.0')).toBe(true);
    expect(matchesSemVerRange('1.3.0', '~1.2.0')).toBe(false);
  });

  it('loads multiple versions of the same flowId and resolves subWorkflowResolves strictly by version range', () => {
    const childV1 = makeEngineGraph({
      workflow_id: 'oven-cycle',
      name: 'Oven Cycle',
      version: '1.2.0',
      start_stages: ['heat'],
      stages: [{ stage_id: 'heat', title: 'Heat', role: 'developer', kind: 'work', max_retries: 0 }],
      ends: [{ id: 'end:complete', kind: 'complete', outcome: 'completed' }],
      routes: [{ from: 'heat', to: 'end:complete', result: 'pass', actor: 'engine', is_default: true }],
    });
    const childV2 = { ...childV1, version: '2.0.0' };

    // Parent pins ^1.0.0 -> resolves when 1.2.0 is in dataset, does NOT resolve when only 2.0.0 is present!
    const parent = makeEngineGraph(); // calls oven-cycle ^1.0.0

    const dsOnlyV2 = convertElsaDataset([parent, childV2]);
    const ovenUnresolved = dsOnlyV2.workflows
      .find((w) => w.id === 'bake-loaf')!
      .nodes.find((n) => n.id === 'oven')!;
    expect(ovenUnresolved.subWorkflowResolves).toBe(false);

    // When both 1.2.0 and 2.0.0 are present: latest (2.0.0) keeps id "oven-cycle", older gets "oven-cycle@1.2.0",
    // and parent's ^1.0.0 call resolves!
    const ds1 = convertElsaDataset([parent, childV2, childV1]);
    const ds2 = convertElsaDataset([childV1, parent, childV2]);
    expect(JSON.stringify(ds1)).toBe(JSON.stringify(ds2));
    expect(ds1.generatedAt).toBeUndefined();
    expect(ds1.workflows.map((w) => [w.id, w.flowId, w.version])).toEqual([
      ['bake-loaf', 'bake-loaf', '1.0.0'],
      ['oven-cycle@1.2.0', 'oven-cycle', '1.2.0'],
      ['oven-cycle', 'oven-cycle', '2.0.0'],
    ]);

    const ovenResolved = ds1.workflows
      .find((w) => w.id === 'bake-loaf')!
      .nodes.find((n) => n.id === 'oven')!;
    expect(ovenResolved.subWorkflowResolves).toBe(true);

    // Viewer layout engines accept every converted workflow cleanly.
    for (const wf of ds1.workflows) {
      const flowGraph = buildGraph(wf);
      expect(flowGraph.nodes).toHaveLength(wf.nodes.length);
      const mapLayout = buildMapLayout(wf);
      expect(mapLayout.stations).toHaveLength(wf.nodes.length);
    }
  });

  it('expands graph bundles and rejects duplicate (flowId, version)', () => {
    const bundle = { schema_version: 1, graphs: [makeEngineGraph(), makeFlowchart()] };
    const ds = convertElsaDataset([bundle]);
    expect(ds.workflows.map((w) => w.id)).toEqual(['bake-loaf', 'make-tea']);

    expect(() => convertElsaDataset([makeEngineGraph(), makeEngineGraph()])).toThrowError(
      expect.objectContaining({ code: 'DUPLICATE_WORKFLOW_ID' }),
    );
  });
});

describe('CLI (scripts/convert-elsa.js)', () => {
  const tempDirs: string[] = [];

  afterEach(() => {
    for (const dir of tempDirs.splice(0)) {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it('converts mixed Flowchart and engine graph bundle files deterministically', () => {
    const dir = mkdtempSync(join(tmpdir(), 'elsa-cli-test-'));
    tempDirs.push(dir);
    const f1 = join(dir, 'tea.json');
    const f2 = join(dir, 'bundle.json');
    const outFile = join(dir, 'out', 'dataset.json');

    writeFileSync(f1, JSON.stringify(makeFlowchart()), 'utf8');
    writeFileSync(f2, JSON.stringify({ schema_version: 1, graphs: [makeEngineGraph()] }), 'utf8');

    const stdout = execFileSync(process.execPath, [CLI_PATH, f1, f2], { encoding: 'utf8' });
    const parsed = JSON.parse(stdout) as { workflowCount: number; workflows: Array<{ id: string }> };
    expect(parsed.workflowCount).toBe(2);
    expect(parsed.workflows.map((w) => w.id)).toEqual(['bake-loaf', 'make-tea']);

    execFileSync(process.execPath, [CLI_PATH, f2, f1, '--out', outFile], { encoding: 'utf8' });
    expect(readFileSync(outFile, 'utf8')).toBe(stdout);
  });
});
