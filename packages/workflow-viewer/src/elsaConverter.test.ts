import { spawnSync } from 'node:child_process';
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

const CANARY_PROSE = 'SECRET_CANARY_PROSE private prompt text! do not print';
const CANARY_ID = 'CANARY_SECRET_TOKEN_98765';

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

function makeSimpleFlow(
  definitionId: string,
  flowVersion?: string,
  extra: Record<string, unknown> = {},
): Record<string, unknown> {
  const customProperties: Record<string, unknown> = {};
  if (flowVersion !== undefined) {
    customProperties['tamma:flowVersion'] = flowVersion;
  }
  return {
    definitionId,
    name: `${definitionId} ${flowVersion ?? ''}`.trim(),
    description: 'Synthetic sub-flow.',
    version: 1,
    customProperties,
    root: {
      id: 'Root',
      type: 'Elsa.Flowchart',
      activities: [
        { id: 'StartStep', type: 'Elsa.WriteLine' },
        { id: 'EndStep', type: 'Elsa.Finish' },
      ],
      connections: [{ source: { activity: 'StartStep' }, target: { activity: 'EndStep' } }],
    },
    ...extra,
  };
}

function makeCallerFlow(
  definitionId: string,
  subWorkflowId: string,
  subWorkflowVersion?: string,
  activityType = 'Elsa.DispatchWorkflow',
): Record<string, unknown> {
  const actCustom: Record<string, unknown> = {};
  if (subWorkflowVersion !== undefined) {
    actCustom['tamma:subWorkflowVersion'] = subWorkflowVersion;
  }
  return {
    definitionId,
    name: definitionId,
    description: 'Synthetic caller.',
    version: 1,
    customProperties: { 'tamma:flowVersion': '1.0.0' },
    root: {
      id: 'Root',
      type: 'Elsa.Flowchart',
      activities: [
        {
          id: 'CallChild',
          name: 'Call Child',
          type: activityType,
          customProperties: actCustom,
          workflowDefinitionId: {
            typeName: 'String',
            expression: { type: 'Literal', value: subWorkflowId },
          },
        },
        { id: 'End', type: 'Elsa.Finish' },
      ],
      connections: [{ source: { activity: 'CallChild' }, target: { activity: 'End' } }],
    },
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
    expect(wf.note).toBeUndefined();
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

  it('derives outcomes strictly from connections in the file, never from the built-in activity registry', () => {
    // WaitForDesktopStepActivity has 7 built-in outcomes in registry, and FlowDecision has True/False.
    // Here WaitStep has only 1 outgoing port, and LonelyDecision has 0 outgoing connections.
    const wf = convertElsaWorkflow({
      definitionId: 'coded-outcomes-check',
      name: 'Coded Outcomes Check',
      description: 'Engine-loop flow.',
      root: {
        id: 'Root',
        type: 'Elsa.Flowchart',
        activities: [
          { id: 'Init', type: 'Tamma.BrainCell.RepoGitInitActivity' },
          { id: 'Prepare', type: 'Tamma.BrainCell.RepoGitPrepareStepActivity' },
          { id: 'WaitStep', type: 'Tamma.BrainCell.WaitForDesktopStepActivity' },
          { id: 'LonelyDecision', type: 'Elsa.FlowDecision' },
          { id: 'End', type: 'Elsa.Finish' },
        ],
        connections: [
          { source: { activity: 'Init' }, target: { activity: 'Prepare' } },
          { source: { activity: 'Prepare', port: 'ExecuteStep' }, target: { activity: 'WaitStep' } },
          { source: { activity: 'Prepare', port: 'Terminal' }, target: { activity: 'End' } },
          { source: { activity: 'WaitStep', port: 'Succeeded' }, target: { activity: 'LonelyDecision' } },
        ],
      },
    });

    expect(wf.note).toBe(CODED_FLOW_DESCRIPTION);
    // Only the ports actually wired in connections — NOT Approve, Failed, Blocked, True, False, etc.
    expect(wf.nodes.find((n) => n.id === 'Prepare')?.outcomes).toEqual(['ExecuteStep', 'Terminal']);
    expect(wf.nodes.find((n) => n.id === 'WaitStep')?.outcomes).toEqual(['Succeeded']);
    expect(wf.nodes.find((n) => n.id === 'LonelyDecision')?.outcomes).toEqual([]);
  });

  it('converts BrainCell loop definitions WITH tamma:catalogSpec from their own JSON only, with engine-code notice', () => {
    const catalogLoop = {
      definitionId: 'stage-loop-example',
      name: 'Stage Loop Example',
      description: 'Runs declarative stages via engine loop.',
      customProperties: {
        'tamma:flowVersion': '1.0.0',
        'tamma:catalogSpec': {
          stages: [
            { stage_id: 'secret_stage_a', title: 'Secret A', role: 'dev', kind: 'work' },
            { stage_id: 'secret_stage_b', title: 'Secret B', role: 'dev', kind: 'work' },
          ],
        },
      },
      root: {
        id: 'Root',
        type: 'Elsa.Flowchart',
        activities: [
          { id: 'Init', type: 'Tamma.BrainCell.InitCatalogFlow' },
          { id: 'Prepare', type: 'Tamma.BrainCell.PrepareCatalogStep' },
          { id: 'Step', type: 'Tamma.BrainCell.WaitForDesktopStepActivity' },
          { id: 'Gate', type: 'Tamma.BrainCell.WaitForHumanResponseActivity' },
          { id: 'Advance', type: 'Tamma.BrainCell.AdvanceCatalogFlow' },
          { id: 'Finish', type: 'Tamma.BrainCell.FinishCatalogFlow' },
          { id: 'Done', type: 'Elsa.Finish' },
        ],
        connections: [
          { source: { activity: 'Init' }, target: { activity: 'Prepare' } },
          { source: { activity: 'Prepare', port: 'ExecuteStep' }, target: { activity: 'Step' } },
          { source: { activity: 'Prepare', port: 'AwaitHuman' }, target: { activity: 'Gate' } },
          { source: { activity: 'Prepare', port: 'Terminal' }, target: { activity: 'Finish' } },
          { source: { activity: 'Step', port: 'Succeeded' }, target: { activity: 'Advance' } },
          { source: { activity: 'Gate', port: 'Responded' }, target: { activity: 'Advance' } },
          { source: { activity: 'Advance' }, target: { activity: 'Prepare' } },
          { source: { activity: 'Finish' }, target: { activity: 'Done' } },
        ],
      },
    };

    const wf = convertElsaWorkflow(catalogLoop);
    expect(wf.note).toBe(CODED_FLOW_DESCRIPTION);
    // Must only reflect the 7 Flowchart activities — zero stages/routes derived from catalogSpec.
    expect(wf.nodes.map((n) => n.id)).toEqual([
      'Init',
      'Prepare',
      'Step',
      'Gate',
      'Advance',
      'Finish',
      'Done',
    ]);
    expect(JSON.stringify(wf)).not.toContain('secret_stage_a');
    expect(JSON.stringify(wf)).not.toContain('secret_stage_b');
    expect(wf.edges).toEqual([
      { from: 'Init', to: 'Prepare' },
      { from: 'Prepare', to: 'Step', label: 'ExecuteStep' },
      { from: 'Prepare', to: 'Gate', label: 'AwaitHuman' },
      { from: 'Prepare', to: 'Finish', label: 'Terminal' },
      { from: 'Step', to: 'Advance', label: 'Succeeded' },
      { from: 'Gate', to: 'Advance', label: 'Responded' },
      { from: 'Advance', to: 'Prepare' },
      { from: 'Finish', to: 'Done' },
    ]);
    // Outcomes strictly from connections (Step only has Succeeded, Gate only has Responded).
    expect(wf.nodes.find((n) => n.id === 'Step')?.outcomes).toEqual(['Succeeded']);
    expect(wf.nodes.find((n) => n.id === 'Gate')?.outcomes).toEqual(['Responded']);
  });

  it('no longer accepts CatalogFlowGraph export JSON', () => {
    const legacyEngineGraph = {
      schema_version: 1,
      workflow_id: 'legacy-graph',
      stages: [{ stage_id: 'a', title: 'A', role: 'dev', kind: 'work' }],
      routes: [],
    };
    expect(() => convertElsaWorkflow(legacyEngineGraph)).toThrowError(
      expect.objectContaining({ name: 'ElsaConversionError', code: 'INVALID_WORKFLOW' }),
    );
    expect(BUILTIN_ELSA_ACTIVITY_TYPES['Elsa.Finish']?.kind).toBe('terminal');
  });
});

describe('Fix 1: Sub-flow navigation resolves exact, ^, and ~ ranges to highest matching version id', () => {
  it('evaluates semver ranges identically to FlowVersionRange', () => {
    expect(matchesSemVerRange('1.2.3', '1.2.3')).toBe(true);
    expect(matchesSemVerRange('1.2.4', '1.2.3')).toBe(false);
    expect(matchesSemVerRange('1.5.0', '^1.2.0')).toBe(true);
    expect(matchesSemVerRange('1.1.9', '^1.2.0')).toBe(false);
    expect(matchesSemVerRange('2.0.0', '^1.2.0')).toBe(false);
    expect(matchesSemVerRange('1.2.9', '~1.2.0')).toBe(true);
    expect(matchesSemVerRange('1.3.0', '~1.2.0')).toBe(false);
  });

  it('targets highest matching version dataset id and keeps requested range separate', () => {
    const child100 = makeSimpleFlow('steep-leaves', '1.0.0');
    const child101 = makeSimpleFlow('steep-leaves', '1.0.1');
    const child110 = makeSimpleFlow('steep-leaves', '1.1.0');
    const child200 = makeSimpleFlow('steep-leaves', '2.0.0');

    const callExact100 = makeCallerFlow('call-exact-100', 'steep-leaves', '1.0.0');
    const callTilde100 = makeCallerFlow('call-tilde-100', 'steep-leaves', '~1.0.0');
    const callCaret100 = makeCallerFlow('call-caret-100', 'steep-leaves', '^1.0.0');
    const callCaret200 = makeCallerFlow('call-caret-200', 'steep-leaves', '^2.0.0');
    const callExact200 = makeCallerFlow('call-exact-200', 'steep-leaves', '2.0.0');
    const callNoVersion = makeCallerFlow('call-latest', 'steep-leaves');
    const callNoMatch = makeCallerFlow('call-no-match', 'steep-leaves', '^3.0.0');
    const callMissingId = makeCallerFlow('call-missing-id', 'no-such-flow', '^1.0.0');

    const ds1 = convertElsaDataset([
      child200,
      child100,
      child110,
      child101,
      callExact100,
      callTilde100,
      callCaret100,
      callCaret200,
      callExact200,
      callNoVersion,
      callNoMatch,
      callMissingId,
    ]);
    const ds2 = convertElsaDataset([
      callMissingId,
      callNoMatch,
      callNoVersion,
      callExact200,
      callCaret200,
      callCaret100,
      callTilde100,
      callExact100,
      child101,
      child110,
      child100,
      child200,
    ]);
    expect(JSON.stringify(ds1)).toBe(JSON.stringify(ds2));

    const childIds = ds1.workflows
      .filter((w) => w.flowId === 'steep-leaves')
      .map((w) => [w.id, w.version]);
    expect(childIds).toEqual([
      ['steep-leaves@1.0.0', '1.0.0'],
      ['steep-leaves@1.0.1', '1.0.1'],
      ['steep-leaves@1.1.0', '1.1.0'],
      ['steep-leaves', '2.0.0'],
    ]);

    const nodeOf = (callerId: string) =>
      ds1.workflows.find((w) => w.id === callerId)!.nodes.find((n) => n.id === 'CallChild')!;

    // Exact 1.0.0 -> steep-leaves@1.0.0
    expect(nodeOf('call-exact-100')).toMatchObject({
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: '1.0.0',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'steep-leaves@1.0.0',
    });

    // ~1.0.0 -> highest matching patch 1.0.1 -> steep-leaves@1.0.1
    expect(nodeOf('call-tilde-100')).toMatchObject({
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: '~1.0.0',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'steep-leaves@1.0.1',
    });

    // ^1.0.0 -> highest matching minor 1.1.0 -> steep-leaves@1.1.0
    expect(nodeOf('call-caret-100')).toMatchObject({
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: '^1.0.0',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'steep-leaves@1.1.0',
    });

    // ^2.0.0 and exact 2.0.0 -> latest dataset id "steep-leaves"
    expect(nodeOf('call-caret-200')).toMatchObject({
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: '^2.0.0',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'steep-leaves',
    });
    expect(nodeOf('call-exact-200')).toMatchObject({
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: '2.0.0',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'steep-leaves',
    });

    // Unversioned call (no explicit selector) defaults to Elsa's "published" selector.
    // Because none of the loaded child files declare isPublished: true, do not guess.
    expect(nodeOf('call-latest')).toMatchObject({
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: 'published',
      subWorkflowResolves: false,
    });
    expect(nodeOf('call-latest').subWorkflowTargetId).toBeUndefined();

    // ^3.0.0 -> no match: unresolved, no target id, requested range still kept
    expect(nodeOf('call-no-match')).toMatchObject({
      subWorkflowId: 'steep-leaves',
      subWorkflowVersion: '^3.0.0',
      subWorkflowResolves: false,
    });
    expect(nodeOf('call-no-match').subWorkflowTargetId).toBeUndefined();

    // Missing workflow id -> unresolved, no target id
    expect(nodeOf('call-missing-id')).toMatchObject({
      subWorkflowId: 'no-such-flow',
      subWorkflowVersion: '^1.0.0',
      subWorkflowResolves: false,
    });
    expect(nodeOf('call-missing-id').subWorkflowTargetId).toBeUndefined();

    for (const wf of ds1.workflows) {
      expect(buildGraph(wf).nodes).toHaveLength(wf.nodes.length);
      expect(buildMapLayout(wf).stations).toHaveLength(wf.nodes.length);
    }
  });
});

describe('Fix 2: Error messages never print input text (canary checks in API and CLI)', () => {
  const tempDirs: string[] = [];

  afterEach(() => {
    for (const dir of tempDirs.splice(0)) {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  function expectErrorWithoutCanary(
    fn: () => unknown,
    expectedCode: string,
    canaries: readonly string[] = [CANARY_PROSE, CANARY_ID],
  ): ElsaConversionError {
    let caught: unknown;
    try {
      fn();
    } catch (err) {
      caught = err;
    }
    expect(caught).toBeInstanceOf(ElsaConversionError);
    const err = caught as ElsaConversionError;
    expect(err.code).toBe(expectedCode);
    for (const canary of canaries) {
      expect(err.message).not.toContain(canary);
      expect(err.workflowId ?? '').not.toContain(canary);
      expect(err.nodeId ?? '').not.toContain(canary);
    }
    return err;
  }

  it('never leaks input text from malformed JSON or any wrong field', () => {
    // 1. Malformed JSON (V8 JSON.parse quotes input around the syntax error)
    expectErrorWithoutCanary(
      () => convertElsaWorkflow(`{"prompt": "${CANARY_PROSE}" broken`),
      'INVALID_JSON',
    );
    expectErrorWithoutCanary(() => convertElsaWorkflow(CANARY_ID), 'INVALID_JSON');

    // 2. Non-object JSON
    expectErrorWithoutCanary(() => convertElsaWorkflow(`"${CANARY_PROSE}"`), 'INVALID_WORKFLOW');

    // 3. Invalid definitionId (prose canary) with broken root
    expectErrorWithoutCanary(
      () => convertElsaWorkflow({ definitionId: CANARY_PROSE, root: { type: 'Elsa.Sequence' } }),
      'UNSUPPORTED_ROOT',
    );

    // 4. Invalid flowVersion (prose canary) with broken root
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            customProperties: { 'tamma:flowVersion': CANARY_PROSE },
            root: { type: CANARY_ID },
          }),
        ),
      'UNSUPPORTED_ROOT',
    );

    // 5. Non-string name / description with canary
    expectErrorWithoutCanary(
      () => convertElsaWorkflow(makeFlowchart({ name: { text: CANARY_PROSE } })),
      'INVALID_WORKFLOW',
    );
    expectErrorWithoutCanary(
      () => convertElsaWorkflow(makeFlowchart({ description: [CANARY_PROSE] })),
      'INVALID_WORKFLOW',
    );

    // 6. Unsupported root.type (both id-like and prose canary)
    expectErrorWithoutCanary(
      () => convertElsaWorkflow(makeFlowchart({ root: { id: 'R', type: CANARY_ID } })),
      'UNSUPPORTED_ROOT',
    );
    expectErrorWithoutCanary(
      () => convertElsaWorkflow(makeFlowchart({ root: { id: 'R', type: CANARY_PROSE } })),
      'UNSUPPORTED_ROOT',
    );

    // 7. Non-object activity containing canary
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: { id: 'F', type: 'Elsa.Flowchart', activities: [CANARY_PROSE], connections: [] },
          }),
        ),
      'INVALID_WORKFLOW',
    );

    // 8. Unknown activity type (both id-like and prose canary)
    const unknownErr = expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: {
              id: 'F',
              type: 'Elsa.Flowchart',
              activities: [{ id: 'StepOne', type: CANARY_ID }],
              connections: [],
            },
          }),
        ),
      'UNKNOWN_NODE_TYPE',
    );
    // Valid flowId, valid version, and valid stepId are preserved.
    expect(unknownErr.message).toContain('make-tea');
    expect(unknownErr.message).toContain('1.0.0');
    expect(unknownErr.message).toContain('StepOne');

    // 9. Invalid activity id (prose canary) with unknown type
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: {
              id: 'F',
              type: 'Elsa.Flowchart',
              activities: [{ id: CANARY_PROSE, type: 'Unknown.Act' }],
              connections: [],
            },
          }),
        ),
      'UNKNOWN_NODE_TYPE',
    );

    // 10. Duplicate activity id (prose canary)
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: {
              id: 'F',
              type: 'Elsa.Flowchart',
              activities: [
                { id: CANARY_PROSE, type: 'Elsa.WriteLine' },
                { id: CANARY_PROSE, type: 'Elsa.Finish' },
              ],
              connections: [],
            },
          }),
        ),
      'DUPLICATE_ID',
    );

    // 11. Dangling connection source / target (both id-like and prose canary)
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: {
              id: 'F',
              type: 'Elsa.Flowchart',
              activities: [{ id: 'StepOne', type: 'Elsa.WriteLine' }],
              connections: [{ source: { activity: CANARY_ID }, target: { activity: 'StepOne' } }],
            },
          }),
        ),
      'DANGLING_CONNECTION',
    );
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: {
              id: 'F',
              type: 'Elsa.Flowchart',
              activities: [{ id: 'StepOne', type: 'Elsa.WriteLine' }],
              connections: [{ source: { activity: 'StepOne' }, target: { activity: CANARY_ID } }],
            },
          }),
        ),
      'DANGLING_CONNECTION',
    );

    // 12. Dangling root.start (both id-like and prose canary)
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: {
              id: 'F',
              type: 'Elsa.Flowchart',
              start: CANARY_ID,
              activities: [{ id: 'StepOne', type: 'Elsa.WriteLine' }],
              connections: [],
            },
          }),
        ),
      'DANGLING_CONNECTION',
    );
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: {
              id: 'F',
              type: 'Elsa.Flowchart',
              start: CANARY_PROSE,
              activities: [{ id: 'StepOne', type: 'Elsa.WriteLine' }],
              connections: [],
            },
          }),
        ),
      'DANGLING_CONNECTION',
    );

    // 13. Non-array connections containing canary
    expectErrorWithoutCanary(
      () =>
        convertElsaWorkflow(
          makeFlowchart({
            root: {
              id: 'F',
              type: 'Elsa.Flowchart',
              activities: [{ id: 'StepOne', type: 'Elsa.WriteLine' }],
              connections: CANARY_PROSE,
            },
          }),
        ),
      'INVALID_WORKFLOW',
    );

    // 14. Duplicate workflow in dataset with invalid flow id / version canaries
    expectErrorWithoutCanary(
      () =>
        convertElsaDataset([
          makeFlowchart({
            definitionId: CANARY_PROSE,
            customProperties: { 'tamma:flowVersion': CANARY_PROSE },
          }),
          makeFlowchart({
            definitionId: CANARY_PROSE,
            customProperties: { 'tamma:flowVersion': CANARY_PROSE },
          }),
        ]),
      'DUPLICATE_WORKFLOW_ID',
    );
  });

  it('CLI prints only file name, valid ids, and fixed error kind with exit code != 0 and no stack trace', () => {
    const dir = mkdtempSync(join(tmpdir(), 'elsa-cli-canary-'));
    tempDirs.push(dir);

    const malformed = join(dir, 'bad-json.json');
    writeFileSync(malformed, `{"secret": "${CANARY_PROSE}" broken`, 'utf8');

    const badType = join(dir, 'bad-type.json');
    writeFileSync(
      badType,
      JSON.stringify(
        makeFlowchart({
          root: {
            id: 'F',
            type: 'Elsa.Flowchart',
            activities: [{ id: 'StepOne', type: CANARY_ID }],
            connections: [],
          },
        }),
      ),
      'utf8',
    );

    const badDangling = join(dir, 'bad-dangling.json');
    writeFileSync(
      badDangling,
      JSON.stringify(
        makeFlowchart({
          root: {
            id: 'F',
            type: 'Elsa.Flowchart',
            activities: [{ id: 'StepOne', type: 'Elsa.WriteLine' }],
            connections: [{ source: { activity: 'StepOne' }, target: { activity: CANARY_ID } }],
          },
        }),
      ),
      'utf8',
    );

    for (const [file, code, filename] of [
      [malformed, 'INVALID_JSON', 'bad-json.json'],
      [badType, 'UNKNOWN_NODE_TYPE', 'bad-type.json'],
      [badDangling, 'DANGLING_CONNECTION', 'bad-dangling.json'],
    ] as const) {
      const res = spawnSync(process.execPath, [CLI_PATH, file], { encoding: 'utf8' });
      expect(res.status).not.toBe(0);
      expect(res.stdout).toBe('');
      expect(res.stderr).toContain(filename);
      expect(res.stderr).toContain(code);
      expect(res.stderr).not.toContain(CANARY_PROSE);
      expect(res.stderr).not.toContain(CANARY_ID);
      expect(res.stderr).not.toMatch(/^\s+at\s+/m);
    }
  });
});

describe('CLI (scripts/convert-elsa.js) happy path', () => {
  const tempDirs: string[] = [];

  afterEach(() => {
    for (const dir of tempDirs.splice(0)) {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it('converts multiple Flowchart files deterministically regardless of argument order', () => {
    const dir = mkdtempSync(join(tmpdir(), 'elsa-cli-test-'));
    tempDirs.push(dir);
    const f1 = join(dir, 'tea.json');
    const f2 = join(dir, 'steep.json');
    const outFile = join(dir, 'out', 'dataset.json');

    writeFileSync(f1, JSON.stringify(makeFlowchart()), 'utf8');
    writeFileSync(f2, JSON.stringify(makeSimpleFlow('steep-leaves', '1.0.0')), 'utf8');

    const res1 = spawnSync(process.execPath, [CLI_PATH, f1, f2], { encoding: 'utf8' });
    expect(res1.status).toBe(0);
    const parsed = JSON.parse(res1.stdout) as { workflowCount: number; workflows: Array<{ id: string }> };
    expect(parsed.workflowCount).toBe(2);
    expect(parsed.workflows.map((w) => w.id)).toEqual(['make-tea', 'steep-leaves']);

    const res2 = spawnSync(process.execPath, [CLI_PATH, f2, f1, '--out', outFile], {
      encoding: 'utf8',
    });
    expect(res2.status).toBe(0);
    expect(readFileSync(outFile, 'utf8')).toBe(res1.stdout);
  });
});

describe('Re-review Fix 1: Connections in both nested and flat Elsa formats', () => {
  it('normalises flat connections (source/target/sourcePort/targetPort), OData $values, and single-object connections', () => {
    const flatFlow = {
      definitionId: 'flat-conns',
      name: 'Flat Connections',
      root: {
        id: 'Flowchart1',
        type: 'Elsa.Flowchart',
        start: 'StepA',
        activities: [
          { id: 'StepA', type: 'Elsa.WriteLine' },
          { id: 'Decide', type: 'Elsa.FlowDecision' },
          { id: 'StepB', type: 'Elsa.WriteLine' },
          { id: 'Done', type: 'Elsa.Finish' },
        ],
        connections: [
          { source: 'StepA', target: 'Decide', sourcePort: 'Done', targetPort: 'In' },
          { source: 'Decide', target: 'StepB', sourcePort: 'True', targetPort: 'In' },
          { source: 'Decide', target: 'Done', sourcePort: 'False', targetPort: 'In' },
          { source: 'StepB', target: 'Done', sourcePort: 'Done', targetPort: 'In' },
        ],
      },
    };

    const wf = convertElsaWorkflow(flatFlow);
    expect(wf.edges).toEqual([
      { from: 'StepA', to: 'Decide', label: 'Done' },
      { from: 'Decide', to: 'StepB', label: 'True' },
      { from: 'Decide', to: 'Done', label: 'False' },
      { from: 'StepB', to: 'Done', label: 'Done' },
    ]);
    expect(wf.nodes.find((n) => n.id === 'Decide')?.outcomes).toEqual(['True', 'False']);

    // OData $values wrapper
    const wrapped = convertElsaWorkflow({
      ...flatFlow,
      root: {
        ...flatFlow.root,
        connections: { $values: flatFlow.root.connections },
      },
    });
    expect(wrapped.edges).toEqual(wf.edges);

    // Single-object connection (legacy Elsa form)
    const singleObj = convertElsaWorkflow({
      definitionId: 'single-conn',
      root: {
        id: 'F',
        type: 'Elsa.Flowchart',
        activities: [
          { id: 'A', type: 'Elsa.WriteLine' },
          { id: 'B', type: 'Elsa.Finish' },
        ],
        connections: { source: 'A', target: 'B', sourcePort: 'Done', targetPort: 'In' },
      },
    });
    expect(singleObj.edges).toEqual([{ from: 'A', to: 'B', label: 'Done' }]);

    // Dangling flat connection throws DANGLING_CONNECTION without leaking target
    expect(() =>
      convertElsaWorkflow({
        definitionId: 'bad-flat',
        root: {
          id: 'F',
          type: 'Elsa.Flowchart',
          activities: [{ id: 'A', type: 'Elsa.WriteLine' }],
          connections: [{ source: 'A', target: CANARY_ID, sourcePort: CANARY_PROSE }],
        },
      }),
    ).toThrowError(expect.objectContaining({ code: 'DANGLING_CONNECTION' }));
  });
});

describe('Re-review Fix 2: Start step priority and nested container refusal', () => {
  it('picks Elsa.Start ahead of unconnected and canStartWorkflow activities (matching Flowchart.Counters.cs)', () => {
    const wf = convertElsaWorkflow({
      definitionId: 'start-priority',
      root: {
        id: 'F',
        type: 'Elsa.Flowchart',
        activities: [
          { id: 'OrphanNote', type: 'Elsa.WriteLine', canStartWorkflow: true },
          { id: 'Entry', type: 'Elsa.Start' },
          { id: 'Work', type: 'Elsa.WriteLine' },
          { id: 'End', type: 'Elsa.Finish' },
        ],
        connections: [
          { source: { activity: 'Entry' }, target: { activity: 'Work' } },
          { source: { activity: 'Work' }, target: { activity: 'End' } },
        ],
      },
    });

    expect(wf.nodes.find((n) => n.id === 'Entry')?.isStart).toBe(true);
    expect(wf.nodes.find((n) => n.id === 'OrphanNote')?.isStart).toBeUndefined();
  });

  it('refuses activities with nested containers (nested Flowchart, Sequence, body, then/else, branches, switch activity cases) with UNSUPPORTED_NESTED_CONTAINER', () => {
    const cases: Array<[string, Record<string, unknown>]> = [
      [
        'nested Flowchart',
        {
          id: 'InnerChart',
          type: 'Elsa.Flowchart',
          activities: [{ id: 'InnerStep', type: 'Elsa.WriteLine' }],
        },
      ],
      [
        'nested Sequence',
        {
          id: 'Seq',
          type: 'Elsa.Sequence',
          activities: [{ id: 'InnerStep', type: 'Elsa.WriteLine' }],
        },
      ],
      [
        'FlowNode body',
        {
          id: 'Node',
          type: 'Elsa.FlowNode',
          body: { id: 'InnerStep', type: 'Elsa.WriteLine' },
        },
      ],
      [
        'ParallelForEach body',
        {
          id: 'Loop',
          type: 'Elsa.ParallelForEach',
          body: { id: 'InnerStep', type: 'Elsa.WriteLine' },
        },
      ],
      [
        'If then/else',
        {
          id: 'Branch',
          type: 'Elsa.If',
          then: { id: 'T', type: 'Elsa.WriteLine' },
        },
      ],
      [
        'Fork branches',
        {
          id: 'Fork1',
          type: 'Elsa.Fork',
          branches: [{ id: 'B1', type: 'Elsa.WriteLine' }],
        },
      ],
      [
        'Switch case activity',
        {
          id: 'Sw',
          type: 'Elsa.Switch',
          cases: [{ label: 'One', activity: { id: 'C1', type: 'Elsa.WriteLine' } }],
        },
      ],
    ];

    for (const [_label, containerAct] of cases) {
      expect(() =>
        convertElsaWorkflow({
          definitionId: 'nested-flow',
          root: {
            id: 'Root',
            type: 'Elsa.Flowchart',
            activities: [containerAct, { id: 'End', type: 'Elsa.Finish' }],
            connections: [],
          },
        }),
      ).toThrowError(expect.objectContaining({ code: 'UNSUPPORTED_NESTED_CONTAINER' }));
    }

    // FlowSwitch with condition-only cases (no nested activity) still converts.
    const flowSwitch = convertElsaWorkflow({
      definitionId: 'flow-switch-ok',
      root: {
        id: 'Root',
        type: 'Elsa.Flowchart',
        activities: [
          {
            id: 'Sw',
            type: 'Elsa.FlowSwitch',
            cases: [{ label: 'Yes', condition: { type: 'Literal', value: true } }],
          },
          { id: 'End', type: 'Elsa.Finish' },
        ],
        connections: [{ source: { activity: 'Sw', port: 'Yes' }, target: { activity: 'End' } }],
      },
    });
    expect(flowSwitch.edges).toEqual([{ from: 'Sw', to: 'End', label: 'Yes' }]);
  });
});

describe('Re-review Fix 3: ExecuteWorkflow, Elsa version selectors, and mixed versioned/unversioned refusal', () => {
  it('recognises Elsa.ExecuteWorkflow and resolves published, latest, and no-selector according to Elsa VersionOptions', () => {
    const childV1Published = makeSimpleFlow('brew-child', '1.0.0', {
      isPublished: true,
      isLatest: false,
    });
    const childV2Draft = makeSimpleFlow('brew-child', '2.0.0', {
      isPublished: false,
      isLatest: true,
    });

    const execDefault = makeCallerFlow('exec-default', 'brew-child', undefined, 'Elsa.ExecuteWorkflow');
    const execPublished = makeCallerFlow('exec-published', 'brew-child', 'published', 'Elsa.ExecuteWorkflow');
    const execLatest = makeCallerFlow('exec-latest', 'brew-child', 'latest', 'Elsa.ExecuteWorkflow');

    const ds = convertElsaDataset([
      childV1Published,
      childV2Draft,
      execDefault,
      execPublished,
      execLatest,
    ]);

    const nodeOf = (id: string) =>
      ds.workflows.find((w) => w.id === id)!.nodes.find((n) => n.id === 'CallChild')!;

    expect(nodeOf('exec-default').kind).toBe('dispatch-subworkflow');
    // No selector in Elsa ExecuteWorkflow/DispatchWorkflow means VersionOptions.Published -> 1.0.0!
    expect(nodeOf('exec-default')).toMatchObject({
      subWorkflowId: 'brew-child',
      subWorkflowVersion: 'published',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'brew-child@1.0.0',
    });
    expect(nodeOf('exec-published')).toMatchObject({
      subWorkflowId: 'brew-child',
      subWorkflowVersion: 'published',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'brew-child@1.0.0',
    });
    expect(nodeOf('exec-latest')).toMatchObject({
      subWorkflowId: 'brew-child',
      subWorkflowVersion: 'latest',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'brew-child',
    });

    // When loaded files do NOT say which version is published, default & published stay unresolved (never guess).
    const unknownPubV1 = makeSimpleFlow('unmarked-child', '1.0.0');
    const unknownPubV2 = makeSimpleFlow('unmarked-child', '2.0.0');
    const callDefault = makeCallerFlow('call-unmarked-default', 'unmarked-child', undefined, 'Elsa.ExecuteWorkflow');
    const callPublished = makeCallerFlow('call-unmarked-pub', 'unmarked-child', 'published');
    const callLatest = makeCallerFlow('call-unmarked-latest', 'unmarked-child', 'latest');

    const ds2 = convertElsaDataset([unknownPubV1, unknownPubV2, callDefault, callPublished, callLatest]);
    const n2 = (id: string) =>
      ds2.workflows.find((w) => w.id === id)!.nodes.find((n) => n.id === 'CallChild')!;

    expect(n2('call-unmarked-default')).toMatchObject({
      subWorkflowId: 'unmarked-child',
      subWorkflowVersion: 'published',
      subWorkflowResolves: false,
    });
    expect(n2('call-unmarked-default').subWorkflowTargetId).toBeUndefined();

    expect(n2('call-unmarked-pub')).toMatchObject({
      subWorkflowId: 'unmarked-child',
      subWorkflowVersion: 'published',
      subWorkflowResolves: false,
    });
    expect(n2('call-unmarked-pub').subWorkflowTargetId).toBeUndefined();

    expect(n2('call-unmarked-latest')).toMatchObject({
      subWorkflowId: 'unmarked-child',
      subWorkflowVersion: 'latest',
      subWorkflowResolves: true,
      subWorkflowTargetId: 'unmarked-child',
    });
  });

  it('refuses unversioned and versioned files of the same flow id together with MIXED_VERSIONED_WORKFLOW', () => {
    const unversioned = makeSimpleFlow('dup-mix');
    const versioned = makeSimpleFlow('dup-mix', '1.0.0');

    expect(() => convertElsaDataset([unversioned, versioned])).toThrowError(
      expect.objectContaining({
        name: 'ElsaConversionError',
        code: 'MIXED_VERSIONED_WORKFLOW',
      }),
    );
  });
});

describe('Re-review Fix 4: One-line escaped error output, 120-char cap, newline-in-filename', () => {
  const tempDirs: string[] = [];

  afterEach(() => {
    for (const dir of tempDirs.splice(0)) {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it('escapes newlines and control characters in file name and caps each field at 120 chars', () => {
    const longFile = `${'a'.repeat(140)}\n\r\t\x1b.json`;
    let caught: unknown;
    try {
      convertElsaWorkflow('{ broken', { sourceFile: longFile });
    } catch (err) {
      caught = err;
    }
    expect(caught).toBeInstanceOf(ElsaConversionError);
    const err = caught as ElsaConversionError;
    expect(err.message).not.toMatch(/[\r\n\t\x00-\x1f\x7f]/);
    expect(err.sourceFile!.length).toBeLessThanOrEqual(120);

    // Real file on disk whose filename contains a literal newline
    const dir = mkdtempSync(join(tmpdir(), 'elsa-nl-file-'));
    tempDirs.push(dir);
    const nlFile = join(dir, 'line1\nline2\tbad.json');
    writeFileSync(nlFile, `{"secret": "${CANARY_PROSE}" broken`, 'utf8');

    const res = spawnSync(process.execPath, [CLI_PATH, nlFile], { encoding: 'utf8' });
    expect(res.status).not.toBe(0);
    // Must be strictly a single line (one trailing newline, no embedded newlines or control chars).
    const trimmed = res.stderr.replace(/\n$/, '');
    expect(trimmed).not.toMatch(/[\r\n\t\x00-\x1f\x7f]/);
    expect(trimmed).toContain('line1\\nline2\\tbad.json');
    expect(trimmed).toContain('INVALID_JSON');
    expect(trimmed).not.toContain(CANARY_PROSE);
  });
});
