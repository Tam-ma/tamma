import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { afterEach, describe, expect, it } from 'vitest';
import {
  BUILTIN_ELSA_ACTIVITY_TYPES,
  ElsaConversionError,
  convertElsaDataset,
  convertElsaWorkflow,
} from './elsaConverter';
import { buildGraph } from './layout';
import { buildMapLayout } from './mapLayout';

const __dirname = dirname(fileURLToPath(import.meta.url));
const CLI_PATH = resolve(__dirname, '..', 'scripts', 'convert-elsa.js');

/** Helper to build a tiny synthetic Elsa Flowchart definition. */
function makeFlowchart(overrides: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    definitionId: 'make-tea',
    name: 'Make Tea',
    description: 'A tiny synthetic flowchart example.',
    version: 1,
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

/** Helper to build a tiny synthetic catalogSpec-backed Elsa flow definition. */
function makeCatalogFlow(
  spec: Record<string, unknown>,
  overrides: Record<string, unknown> = {},
): Record<string, unknown> {
  return {
    definitionId: 'bake-loaf',
    name: 'Bake Loaf',
    description: 'A tiny synthetic catalog flow.',
    version: 1,
    requires: { engine: '>=5' },
    customProperties: {
      'tamma:flowVersion': '1.0.0',
      'tamma:pools': ['desktop'],
      'tamma:catalogSpec': spec,
    },
    variables: [],
    root: {
      id: 'CatalogFlowchart',
      type: 'Elsa.Flowchart',
      version: 1,
      activities: [
        { id: 'Init', type: 'Tamma.BrainCell.InitCatalogFlow', version: 1 },
        { id: 'Prepare', type: 'Tamma.BrainCell.PrepareCatalogStep', version: 1 },
        { id: 'Step', type: 'Tamma.BrainCell.WaitForDesktopStepActivity', version: 1 },
        { id: 'Human', type: 'Tamma.BrainCell.WaitForHumanResponseActivity', version: 1 },
        { id: 'Advance', type: 'Tamma.BrainCell.AdvanceCatalogFlow', version: 1 },
        { id: 'Finish', type: 'Tamma.BrainCell.FinishCatalogFlow', version: 1 },
        { id: 'Done', type: 'Elsa.Finish', version: 1 },
      ],
      connections: [
        { source: { activity: 'Init' }, target: { activity: 'Prepare' } },
        { source: { activity: 'Prepare', port: 'ExecuteStep' }, target: { activity: 'Step' } },
        { source: { activity: 'Prepare', port: 'AwaitHuman' }, target: { activity: 'Human' } },
        { source: { activity: 'Prepare', port: 'Terminal' }, target: { activity: 'Finish' } },
        { source: { activity: 'Step', port: 'Succeeded' }, target: { activity: 'Advance' } },
        { source: { activity: 'Human', port: 'Responded' }, target: { activity: 'Advance' } },
        { source: { activity: 'Advance' }, target: { activity: 'Prepare' } },
        { source: { activity: 'Finish' }, target: { activity: 'Done' } },
      ],
    },
    ...overrides,
  };
}

describe('convertElsaWorkflow — Flowchart root', () => {
  it('converts one activity to one node and one connection to one edge with outcome labels', () => {
    const wf = convertElsaWorkflow(makeFlowchart());

    expect(wf.id).toBe('make-tea');
    expect(wf.name).toBe('Make Tea');
    expect(wf.description).toBe('A tiny synthetic flowchart example.');
    expect(wf.parsed).toBe(true);

    // Counting rule: 4 activities = 4 nodes (activity, decision, sub-flow dispatch, terminal).
    expect(wf.nodes).toHaveLength(4);
    expect(wf.nodes.map((n) => [n.id, n.kind])).toEqual([
      ['BoilWater', 'activity'],
      ['HasTeaBag', 'decision'],
      ['SteepSubFlow', 'dispatch-subworkflow'],
      ['Done', 'terminal'],
    ]);

    const boil = wf.nodes[0]!;
    expect(boil.name).toBe('Boil water');
    expect(boil.description).toBe('Heat the kettle.');
    expect(boil.isStart).toBe(true);
    expect(boil.inputs).toEqual([{ name: 'text', type: 'String', description: '' }]);

    const decision = wf.nodes[1]!;
    expect(decision.outcomes).toEqual(['True', 'False']);

    // Sub-workflow dispatch is one node with subWorkflowId and never expanded.
    const sub = wf.nodes[2]!;
    expect(sub.subWorkflowId).toBe('steep-leaves');
    expect(sub.interactions).toContain('Dispatches another workflow');

    // One connection = one edge with outcome label.
    expect(wf.edges).toEqual([
      { from: 'BoilWater', to: 'HasTeaBag' },
      { from: 'HasTeaBag', to: 'SteepSubFlow', label: 'True' },
      { from: 'HasTeaBag', to: 'Done', label: 'False' },
      { from: 'SteepSubFlow', to: 'Done' },
    ]);
  });

  it('handles BrainCell coded flowcharts using activity-catalog types', () => {
    const coded = makeFlowchart({
      definitionId: 'sample-coded',
      name: 'Sample Coded',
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
    expect(wf.nodes).toHaveLength(7);
    expect(wf.nodes.find((n) => n.id === 'Prepare')?.kind).toBe('decision');
    expect(wf.nodes.find((n) => n.id === 'Step')?.kind).toBe('wait/bookmark');
    expect(wf.nodes.find((n) => n.id === 'Gate')?.kind).toBe('gate');
    expect(wf.nodes.find((n) => n.id === 'End')?.kind).toBe('terminal');
    expect(wf.edges).toHaveLength(8);
  });

  it('respects explicit root.start or customProperties.canStartWorkflow', () => {
    const withRootStart = makeFlowchart();
    (withRootStart.root as Record<string, unknown>).start = 'HasTeaBag';
    const wf = convertElsaWorkflow(withRootStart);
    expect(wf.nodes.find((n) => n.id === 'HasTeaBag')?.isStart).toBe(true);
    expect(wf.nodes.find((n) => n.id === 'BoilWater')?.isStart).toBeUndefined();
  });

  it('accepts a JSON string input and supports custom activity type registrations', () => {
    const custom = makeFlowchart({
      root: {
        id: 'F',
        type: 'Elsa.Flowchart',
        activities: [
          { id: 'Custom1', type: 'Acme.CustomGate' },
          { id: 'Done', type: 'Elsa.Finish' },
        ],
        connections: [{ source: { activity: 'Custom1', port: 'Approved' }, target: { activity: 'Done' } }],
      },
    });

    expect(() => convertElsaWorkflow(JSON.stringify(custom))).toThrow(ElsaConversionError);

    const wf = convertElsaWorkflow(JSON.stringify(custom), {
      activityTypes: {
        'Acme.CustomGate': { kind: 'gate', description: 'Custom approval gate.' },
      },
    });
    expect(wf.nodes[0]?.kind).toBe('gate');
    expect(wf.nodes[0]?.description).toBe('Custom approval gate.');
    expect(BUILTIN_ELSA_ACTIVITY_TYPES['Elsa.Finish']?.kind).toBe('terminal');
  });

  it('throws on unknown activity type', () => {
    const bad = makeFlowchart({
      root: {
        id: 'F',
        type: 'Elsa.Flowchart',
        activities: [{ id: 'A', type: 'Mystery.UnknownActivity' }],
        connections: [],
      },
    });

    expect(() => convertElsaWorkflow(bad)).toThrowError(
      expect.objectContaining({
        name: 'ElsaConversionError',
        code: 'UNKNOWN_NODE_TYPE',
      }),
    );
  });

  it('throws on dangling connection (source or target missing)', () => {
    const badTarget = makeFlowchart({
      root: {
        id: 'F',
        type: 'Elsa.Flowchart',
        activities: [{ id: 'A', type: 'Elsa.WriteLine' }],
        connections: [{ source: { activity: 'A' }, target: { activity: 'Ghost' } }],
      },
    });
    expect(() => convertElsaWorkflow(badTarget)).toThrowError(
      expect.objectContaining({ code: 'DANGLING_CONNECTION' }),
    );

    const badSource = makeFlowchart({
      root: {
        id: 'F',
        type: 'Elsa.Flowchart',
        activities: [{ id: 'A', type: 'Elsa.WriteLine' }],
        connections: [{ source: { activity: 'Ghost' }, target: { activity: 'A' } }],
      },
    });
    expect(() => convertElsaWorkflow(badSource)).toThrowError(
      expect.objectContaining({ code: 'DANGLING_CONNECTION' }),
    );
  });

  it('throws on non-Flowchart root or non-Elsa JSON', () => {
    expect(() =>
      convertElsaWorkflow({ id: 'shared.example', version: '1.0.0', stages: [] }),
    ).toThrowError(expect.objectContaining({ code: 'INVALID_WORKFLOW' }));

    expect(() =>
      convertElsaWorkflow({
        definitionId: 'seq-flow',
        name: 'Seq',
        root: { id: 'Seq', type: 'Elsa.Sequence', activities: [] },
      }),
    ).toThrowError(expect.objectContaining({ code: 'UNSUPPORTED_ROOT' }));
  });

  it('throws on duplicate activity ids or dangling root.start', () => {
    const dup = makeFlowchart({
      root: {
        id: 'F',
        type: 'Elsa.Flowchart',
        activities: [
          { id: 'Same', type: 'Elsa.WriteLine' },
          { id: 'Same', type: 'Elsa.Finish' },
        ],
        connections: [],
      },
    });
    expect(() => convertElsaWorkflow(dup)).toThrowError(
      expect.objectContaining({ code: 'DUPLICATE_ID' }),
    );

    const badStart = makeFlowchart();
    (badStart.root as Record<string, unknown>).start = 'MissingStart';
    expect(() => convertElsaWorkflow(badStart)).toThrowError(
      expect.objectContaining({ code: 'DANGLING_CONNECTION' }),
    );
  });
});

describe('convertElsaWorkflow — tamma:catalogSpec (unrouted mode)', () => {
  it('converts stages, review_vote, gate, sub_flow, on_revise_stage, on_fail/only_on_fail, and ends', () => {
    const flow = makeCatalogFlow({
      max_steps: 20,
      max_revise_rounds: 2,
      stages: [
        { stage_id: 'mix', title: 'Mix Dough', role: 'developer', kind: 'work' },
        {
          stage_id: 'taste',
          title: 'Taste Check',
          role: 'reviewer',
          kind: 'review_vote',
          on_revise_stage: 'mix',
        },
        {
          stage_id: 'oven_gate',
          title: 'Approve Baking',
          role: 'developer',
          kind: 'gate',
          human_approval_action: 'oven.start',
        },
        {
          stage_id: 'bake_sub',
          title: 'Run Oven',
          role: 'developer',
          kind: 'work',
          sub_flow: { workflow_id: 'run-oven', version: '^1.0.0' },
          on_fail: { goto: 'cleanup_pan' },
        },
        {
          stage_id: 'cleanup_pan',
          title: 'Cleanup Pan',
          role: 'developer',
          kind: 'bookkeeping',
          only_on_fail: true,
        },
      ],
    });

    const wf = convertElsaWorkflow(flow);
    expect(wf.id).toBe('bake-loaf');
    expect(wf.parsed).toBe(true);

    // 5 stages + 4 reachable ends (completed, escalate, not_delivered, halt).
    const stageNodes = wf.nodes.filter((n) => n.kind !== 'terminal');
    const endNodes = wf.nodes.filter((n) => n.kind === 'terminal');
    expect(stageNodes.map((n) => [n.id, n.kind])).toEqual([
      ['mix', 'activity'],
      ['taste', 'decision'],
      ['oven_gate', 'gate'],
      ['bake_sub', 'dispatch-subworkflow'],
      ['cleanup_pan', 'activity'],
    ]);
    expect(stageNodes[0]?.isStart).toBe(true);
    expect(stageNodes[3]?.subWorkflowId).toBe('run-oven');
    expect(endNodes.map((n) => n.id)).toEqual([
      'end:completed',
      'end:escalate',
      'end:not_delivered',
      'end:halt',
    ]);

    // Check key edges that CatalogFlowPolicy follows:
    expect(wf.edges).toContainEqual({ from: 'mix', to: 'taste', label: 'pass' });
    expect(wf.edges).toContainEqual({ from: 'taste', to: 'oven_gate', label: 'pass' });
    expect(wf.edges).toContainEqual({ from: 'taste', to: 'mix', label: 'revise' });
    expect(wf.edges).toContainEqual({ from: 'oven_gate', to: 'bake_sub', label: 'approve' });
    expect(wf.edges).toContainEqual({ from: 'oven_gate', to: 'end:not_delivered', label: 'decline' });
    expect(wf.edges).toContainEqual({ from: 'oven_gate', to: 'end:halt', label: 'timed_out' });
    // bake_sub skips only_on_fail stage cleanup_pan on success -> end:completed
    expect(wf.edges).toContainEqual({ from: 'bake_sub', to: 'end:completed', label: 'completed' });
    // bake_sub failure -> cleanup_pan -> end:escalate
    expect(wf.edges).toContainEqual({ from: 'bake_sub', to: 'cleanup_pan', label: 'failed' });
    expect(wf.edges).toContainEqual({ from: 'cleanup_pan', to: 'end:escalate', label: 'pass' });
  });
});

describe('convertElsaWorkflow — tamma:catalogSpec (routed mode)', () => {
  it('follows routes, loops + else, ask choices, sub_flow outcomes, when skips, and finally stages', () => {
    const flow = makeCatalogFlow({
      loops: {
        rework: { max: 2 },
        manual_retry: {},
      },
      outcomes: {
        nothing_to_do: 'complete',
        needs_baker: 'escalate',
      },
      inputs: {
        flavor: ['plain', 'seeded'],
      },
      stages: [
        {
          stage_id: 'check_pantry',
          title: 'Check Pantry',
          role: 'developer',
          kind: 'work',
          result: ['ready', 'empty'],
          routes: {
            ready: 'next',
            empty: { end: 'nothing_to_do' },
            failed: {
              ask: {
                timeout: 'none',
                choices: {
                  retry: 'retry',
                  stop: 'halt',
                },
              },
            },
          },
        },
        {
          stage_id: 'add_seeds',
          title: 'Add Seeds',
          role: 'developer',
          kind: 'work',
          when: [{ input: 'flavor', in: ['seeded'] }],
          // Implicit pass -> next!
          routes: {
            failed: { end: 'needs_baker' },
          },
        },
        {
          stage_id: 'review_dough',
          title: 'Review Dough',
          role: 'reviewer',
          kind: 'review_vote',
          routes: {
            pass: 'next',
            revise: {
              goto: 'check_pantry',
              loop: 'rework',
              else: { end: 'needs_baker' },
            },
            failed: 'escalate',
          },
        },
        {
          stage_id: 'confirm_bake',
          title: 'Confirm Bake',
          role: 'developer',
          kind: 'gate',
          timeout: 'none',
          choices: {
            go: 'Bake now',
            redo: 'Start over',
            cancel: 'Cancel',
          },
          routes: {
            go: 'next',
            redo: { goto: 'check_pantry', loop: 'manual_retry', reset: ['rework'] },
            cancel: 'halt',
          },
        },
        {
          stage_id: 'run_oven',
          title: 'Run Oven',
          role: 'developer',
          kind: 'work',
          sub_flow: { workflow_id: 'oven-cycle', version: '^1.0.0' },
          routes: {
            completed: 'complete',
            escalated: 'escalate',
            halted: 'halt',
          },
        },
        {
          stage_id: 'wipe_counter',
          title: 'Wipe Counter',
          role: 'developer',
          kind: 'bookkeeping',
          finally: true,
        },
      ],
    });

    const wf = convertElsaWorkflow(flow);

    // 6 stages (including finally) + 5 distinct reachable ends
    // (completed, nothing_to_do, needs_baker, escalate, halt).
    const stages = wf.nodes.filter((n) => n.kind !== 'terminal');
    const ends = wf.nodes.filter((n) => n.kind === 'terminal');
    expect(stages.map((n) => [n.id, n.kind])).toEqual([
      ['check_pantry', 'activity'],
      ['add_seeds', 'activity'],
      ['review_dough', 'decision'],
      ['confirm_bake', 'gate'],
      ['run_oven', 'dispatch-subworkflow'],
      ['wipe_counter', 'activity'],
    ]);
    expect(stages[0]?.isStart).toBe(true);
    expect(stages[4]?.subWorkflowId).toBe('oven-cycle');
    expect(ends.map((n) => n.id)).toEqual([
      'end:completed',
      'end:nothing_to_do',
      'end:needs_baker',
      'end:escalate',
      'end:halt',
    ]);

    // Check normal + conditional skip edges:
    expect(wf.edges).toContainEqual({ from: 'check_pantry', to: 'add_seeds', label: 'ready' });
    expect(wf.edges).toContainEqual({ from: 'add_seeds', to: 'review_dough', label: 'pass' });
    expect(wf.edges).toContainEqual({ from: 'add_seeds', to: 'review_dough', label: 'skip' });

    // Check ask choices (retry = self-loop, stop -> finally -> halt):
    expect(wf.edges).toContainEqual({ from: 'check_pantry', to: 'check_pantry', label: 'failed: retry' });
    expect(wf.edges).toContainEqual({ from: 'check_pantry', to: 'wipe_counter', label: 'failed: stop' });

    // Check loop + else (else ends via finally):
    expect(wf.edges).toContainEqual({ from: 'review_dough', to: 'check_pantry', label: 'revise' });
    expect(wf.edges).toContainEqual({ from: 'review_dough', to: 'wipe_counter', label: 'revise (else)' });

    // Check gate choices:
    expect(wf.edges).toContainEqual({ from: 'confirm_bake', to: 'run_oven', label: 'go' });
    expect(wf.edges).toContainEqual({ from: 'confirm_bake', to: 'check_pantry', label: 'redo' });
    expect(wf.edges).toContainEqual({ from: 'confirm_bake', to: 'wipe_counter', label: 'cancel' });

    // Check finally connects to all reachable ends:
    for (const endId of ['end:completed', 'end:nothing_to_do', 'end:needs_baker', 'end:escalate', 'end:halt']) {
      expect(wf.edges).toContainEqual({ from: 'wipe_counter', to: endId, label: endId.slice('end:'.length) });
    }
  });

  it('handles bounded loop without else by falling back to failed route (or escalate)', () => {
    const flow = makeCatalogFlow({
      loops: { retries: { max: 2 } },
      stages: [
        { stage_id: 'step_a', title: 'Step A', role: 'developer', kind: 'work', routes: { pass: 'next', failed: 'escalate' } },
        {
          stage_id: 'step_b',
          title: 'Step B',
          role: 'reviewer',
          kind: 'review_vote',
          routes: {
            pass: 'complete',
            revise: { goto: 'step_a', loop: 'retries' },
            failed: 'halt',
          },
        },
      ],
    });

    const wf = convertElsaWorkflow(flow);
    expect(wf.edges).toContainEqual({ from: 'step_b', to: 'step_a', label: 'revise' });
    // Bounded loop without else falls back to stage's failed route (halt).
    expect(wf.edges).toContainEqual({ from: 'step_b', to: 'end:halt', label: 'revise (loop cap)' });
  });

  it('fails loudly on unknown stage kind, unknown route word, dangling goto, undeclared loop/outcome, or missing declared route', () => {
    const badKind = makeCatalogFlow({
      stages: [{ stage_id: 's1', title: 'S1', role: 'developer', kind: 'magic_step' }],
    });
    expect(() => convertElsaWorkflow(badKind)).toThrowError(
      expect.objectContaining({ code: 'UNKNOWN_NODE_TYPE' }),
    );

    const badGoto = makeCatalogFlow({
      stages: [
        {
          stage_id: 's1',
          title: 'S1',
          role: 'developer',
          kind: 'work',
          routes: { pass: { goto: 'nowhere' } },
        },
      ],
    });
    expect(() => convertElsaWorkflow(badGoto)).toThrowError(
      expect.objectContaining({ code: 'DANGLING_CONNECTION' }),
    );

    const badRouteWord = makeCatalogFlow({
      stages: [
        {
          stage_id: 's1',
          title: 'S1',
          role: 'developer',
          kind: 'work',
          routes: { pass: 'teleport' },
        },
      ],
    });
    expect(() => convertElsaWorkflow(badRouteWord)).toThrowError(
      expect.objectContaining({ code: 'INVALID_CATALOG_SPEC' }),
    );

    const missingResultRoute = makeCatalogFlow({
      stages: [
        {
          stage_id: 's1',
          title: 'S1',
          role: 'developer',
          kind: 'work',
          result: ['ok', 'bad'],
          routes: { ok: 'complete' },
        },
      ],
    });
    expect(() => convertElsaWorkflow(missingResultRoute)).toThrowError(
      expect.objectContaining({ code: 'INVALID_CATALOG_SPEC' }),
    );

    const undeclaredOutcome = makeCatalogFlow({
      stages: [
        {
          stage_id: 's1',
          title: 'S1',
          role: 'developer',
          kind: 'work',
          routes: { pass: { end: 'mystery_end' } },
        },
      ],
    });
    expect(() => convertElsaWorkflow(undeclaredOutcome)).toThrowError(
      expect.objectContaining({ code: 'INVALID_CATALOG_SPEC' }),
    );

    const undeclaredLoop = makeCatalogFlow({
      stages: [
        {
          stage_id: 's1',
          title: 'S1',
          role: 'developer',
          kind: 'work',
          routes: { pass: 'complete', revise: { goto: 's1', loop: 'missing_loop' } },
        },
      ],
    });
    expect(() => convertElsaWorkflow(undeclaredLoop)).toThrowError(
      expect.objectContaining({ code: 'INVALID_CATALOG_SPEC' }),
    );
  });

  it('fails loudly when catalog activities have no spec or a non-literal specJson', () => {
    const missingSpec = makeCatalogFlow({ stages: [] });
    delete (missingSpec.customProperties as Record<string, unknown>)['tamma:catalogSpec'];
    expect(() => convertElsaWorkflow(missingSpec)).toThrowError(
      expect.objectContaining({ code: 'UNCLEAR_ENGINE_BEHAVIOR' }),
    );

    const dynamicSpec = makeCatalogFlow({ stages: [] });
    delete (dynamicSpec.customProperties as Record<string, unknown>)['tamma:catalogSpec'];
    const activities = (dynamicSpec.root as { activities: Array<Record<string, unknown>> }).activities;
    activities[0] = {
      ...activities[0],
      specJson: { typeName: 'String', expression: { type: 'Variable', value: { id: 'dyn' } } },
    };
    expect(() => convertElsaWorkflow(dynamicSpec)).toThrowError(
      expect.objectContaining({ code: 'UNCLEAR_ENGINE_BEHAVIOR' }),
    );
  });

  it('fails loudly on unknown spec or stage fields whose engine semantics are unclear', () => {
    const unknownStageField = makeCatalogFlow({
      stages: [
        {
          stage_id: 's1',
          title: 'S1',
          role: 'developer',
          kind: 'work',
          future_engine_directive: true,
        },
      ],
    });
    expect(() => convertElsaWorkflow(unknownStageField)).toThrowError(
      expect.objectContaining({ code: 'UNCLEAR_ENGINE_BEHAVIOR' }),
    );
  });

  it('supports literal InitCatalogFlow.specJson override and stringified tamma:catalogSpec', () => {
    const base = makeCatalogFlow({
      stages: [{ stage_id: 'old_step', title: 'Old Step', role: 'developer', kind: 'work' }],
    });
    const activities = (base.root as { activities: Array<Record<string, unknown>> }).activities;
    activities[0] = {
      ...activities[0],
      specJson: {
        typeName: 'String',
        expression: {
          type: 'Literal',
          value: JSON.stringify({
            stages: [{ stage_id: 'override_step', title: 'Override Step', role: 'developer', kind: 'work' }],
          }),
        },
      },
    };
    const wfOverride = convertElsaWorkflow(base);
    expect(wfOverride.nodes.map((n) => n.id)).toEqual(['override_step', 'end:completed', 'end:escalate']);

    const stringified = makeCatalogFlow({
      stages: [{ stage_id: 's1', title: 'S1', role: 'developer', kind: 'work' }],
    });
    const props = stringified.customProperties as Record<string, unknown>;
    props['tamma:catalogSpec'] = JSON.stringify(props['tamma:catalogSpec']);
    const wfStr = convertElsaWorkflow(stringified);
    expect(wfStr.nodes.map((n) => n.id)).toEqual(['s1', 'end:completed', 'end:escalate']);
  });

  it('handles for_each sub_flow, local_flow.run, forge.pr.checks.wait, bare ask, routed only_on_fail, and next_flow', () => {
    const flow = makeCatalogFlow({
      outcomes: {
        finished_early: 'complete',
      },
      stages: [
        {
          stage_id: 'list_items',
          title: 'List Items',
          role: 'developer',
          kind: 'bookkeeping',
          call: {
            type: 'tracker_action',
            key: 'local_flow.run',
            params: { flow: 'prep.workspace' },
          },
          routes: {
            pass: 'next',
            failed: 'ask',
          },
        },
        {
          stage_id: 'process_each',
          title: 'Process Each',
          role: 'developer',
          kind: 'work',
          for_each: { from_stage: 'list_items', mode: 'parallel', max: 4, on_error: 'continue' },
          sub_flow: { workflow_id: 'handle-item', version: '^1.0.0' },
          routes: {
            completed: 'next',
            escalated: { goto: 'undo_items' },
            halted: 'halt',
          },
        },
        {
          stage_id: 'wait_ci',
          title: 'Wait For Checks',
          role: 'developer',
          kind: 'bookkeeping',
          call: { type: 'tracker_action', key: 'forge.pr.checks.wait' },
          result: ['passed', 'checks_failed'],
          routes: {
            passed: { end: 'finished_early', next_flow: 'follow-up-flow' },
            checks_failed: { goto: 'undo_items' },
            failed: 'escalate',
          },
        },
        {
          stage_id: 'undo_items',
          title: 'Undo Items',
          role: 'developer',
          kind: 'bookkeeping',
          only_on_fail: true,
          routes: {
            pass: 'next',
            failed: 'halt',
          },
        },
      ],
    });

    const wf = convertElsaWorkflow(flow);
    expect(wf.nodes.find((n) => n.id === 'list_items')?.kind).toBe('dispatch-subworkflow');
    expect(wf.nodes.find((n) => n.id === 'list_items')?.subWorkflowId).toBe('prep.workspace');
    expect(wf.nodes.find((n) => n.id === 'process_each')?.kind).toBe('dispatch-subworkflow');
    expect(wf.nodes.find((n) => n.id === 'process_each')?.subWorkflowId).toBe('handle-item');
    expect(wf.nodes.find((n) => n.id === 'wait_ci')?.kind).toBe('wait/bookmark');

    // Bare "ask" has retry (self-loop), abort (escalate), and timed_out (halt).
    expect(wf.edges).toContainEqual({ from: 'list_items', to: 'list_items', label: 'failed: retry' });
    expect(wf.edges).toContainEqual({ from: 'list_items', to: 'end:escalate', label: 'failed: abort' });
    expect(wf.edges).toContainEqual({ from: 'list_items', to: 'end:halt', label: 'failed (timed_out)' });

    // next_flow is recorded as an interaction on the terminal node (never expanded as a subWorkflowId).
    const earlyEnd = wf.nodes.find((n) => n.id === 'end:finished_early')!;
    expect(earlyEnd.subWorkflowId).toBeUndefined();
    expect(earlyEnd.interactions).toContain('Offers next flow: follow-up-flow');

    // Routed only_on_fail stage transitions cleanly to escalate on pass and halt on failed.
    expect(wf.edges).toContainEqual({ from: 'undo_items', to: 'end:escalate', label: 'pass' });
    expect(wf.edges).toContainEqual({ from: 'undo_items', to: 'end:halt', label: 'failed' });
  });

  it('throws INVALID_JSON on malformed JSON string input', () => {
    expect(() => convertElsaWorkflow('{ not valid json')).toThrowError(
      expect.objectContaining({ code: 'INVALID_JSON' }),
    );
  });
});

describe('convertElsaDataset, determinism, and viewer layout compatibility', () => {
  it('resolves subWorkflowResolves across workflows and produces byte-identical deterministic output', () => {
    const sub = makeFlowchart({
      definitionId: 'steep-leaves',
      name: 'Steep Leaves',
      root: {
        id: 'Sub',
        type: 'Elsa.Flowchart',
        activities: [
          { id: 'Steep', type: 'Elsa.Delay' },
          { id: 'End', type: 'Elsa.Finish' },
        ],
        connections: [{ source: { activity: 'Steep' }, target: { activity: 'End' } }],
      },
    });
    const parent = makeFlowchart(); // dispatches 'steep-leaves'

    const ds1 = convertElsaDataset([parent, sub]);
    const ds2 = convertElsaDataset([sub, parent]);

    expect(JSON.stringify(ds1)).toBe(JSON.stringify(ds2));
    expect(ds1.generatedAt).toBeUndefined();
    expect(ds1.workflowCount).toBe(2);
    expect(ds1.workflows.map((w) => w.id)).toEqual(['make-tea', 'steep-leaves']);

    const dispatchNode = ds1.workflows[0]!.nodes.find((n) => n.id === 'SteepSubFlow')!;
    expect(dispatchNode.subWorkflowId).toBe('steep-leaves');
    expect(dispatchNode.subWorkflowResolves).toBe(true);

    // Verify viewer layout engines accept every converted workflow cleanly.
    for (const wf of ds1.workflows) {
      const flowGraph = buildGraph(wf);
      expect(flowGraph.nodes).toHaveLength(wf.nodes.length);
      expect(flowGraph.edges).toHaveLength(wf.edges.length);

      const mapLayout = buildMapLayout(wf);
      expect(mapLayout.stations).toHaveLength(wf.nodes.length);
      expect(mapLayout.rails).toHaveLength(wf.edges.length);
    }
  });

  it('rejects duplicate workflow definitionIds in a dataset', () => {
    expect(() => convertElsaDataset([makeFlowchart(), makeFlowchart()])).toThrowError(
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

  it('converts files to deterministic dataset JSON on stdout and via --out', () => {
    const dir = mkdtempSync(join(tmpdir(), 'elsa-cli-test-'));
    tempDirs.push(dir);
    const f1 = join(dir, 'tea.json');
    const f2 = join(dir, 'loaf.json');
    const outFile = join(dir, 'out', 'dataset.json');

    writeFileSync(f1, JSON.stringify(makeFlowchart()), 'utf8');
    writeFileSync(
      f2,
      JSON.stringify(
        makeCatalogFlow({
          stages: [{ stage_id: 'prep', title: 'Prep', role: 'developer', kind: 'work' }],
        }),
      ),
      'utf8',
    );

    const stdout = execFileSync(process.execPath, [CLI_PATH, f1, f2], { encoding: 'utf8' });
    const parsed = JSON.parse(stdout) as { workflowCount: number; workflows: Array<{ id: string }> };
    expect(parsed.workflowCount).toBe(2);
    expect(parsed.workflows.map((w) => w.id)).toEqual(['bake-loaf', 'make-tea']);

    execFileSync(process.execPath, [CLI_PATH, f2, f1, '--out', outFile], { encoding: 'utf8' });
    const fileContent = readFileSync(outFile, 'utf8');
    expect(fileContent).toBe(stdout);
  });

  it('exits non-zero with a clear error on invalid input', () => {
    const dir = mkdtempSync(join(tmpdir(), 'elsa-cli-bad-'));
    tempDirs.push(dir);
    const badFile = join(dir, 'bad.json');
    writeFileSync(
      badFile,
      JSON.stringify(
        makeFlowchart({
          root: {
            id: 'F',
            type: 'Elsa.Flowchart',
            activities: [{ id: 'A', type: 'Unknown.Type' }],
            connections: [],
          },
        }),
      ),
      'utf8',
    );

    let failed = false;
    try {
      execFileSync(process.execPath, [CLI_PATH, badFile], { encoding: 'utf8', stdio: 'pipe' });
    } catch (err: unknown) {
      failed = true;
      const e = err as { status?: number; stderr?: string };
      expect(e.status).toBe(1);
      expect(e.stderr).toContain('Unknown');
    }
    expect(failed).toBe(true);
  });

  it('supports --help, --compact, and fails cleanly on missing args or unknown flags', () => {
    const help = execFileSync(process.execPath, [CLI_PATH, '--help'], { encoding: 'utf8' });
    expect(help).toContain('Usage: convert-elsa.js');

    const dir = mkdtempSync(join(tmpdir(), 'elsa-cli-compact-'));
    tempDirs.push(dir);
    const f1 = join(dir, 'tea.json');
    writeFileSync(f1, JSON.stringify(makeFlowchart()), 'utf8');

    const compact = execFileSync(process.execPath, [CLI_PATH, '--compact', f1], { encoding: 'utf8' });
    expect(compact.trim().includes('\n')).toBe(false);
    expect(JSON.parse(compact)).toMatchObject({ workflowCount: 1 });

    expect(() =>
      execFileSync(process.execPath, [CLI_PATH], { encoding: 'utf8', stdio: 'pipe' }),
    ).toThrow();
    expect(() =>
      execFileSync(process.execPath, [CLI_PATH, '--bogus', f1], { encoding: 'utf8', stdio: 'pipe' }),
    ).toThrow();
  });
});
