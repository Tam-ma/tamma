import type {
  WorkflowDataset,
  WorkflowEdge,
  WorkflowMetadata,
  WorkflowNode,
  WorkflowNodeKind,
  WorkflowPort,
} from './types';

/**
 * Deterministic converter into the `@tamma/workflow-viewer` dataset contract
 * (`WorkflowDataset` / `WorkflowMetadata`).
 *
 * Accepts two inputs:
 *  1. Elsa 3 Flowchart workflow definitions (`root.type === "Elsa.Flowchart"`, without
 *     `tamma:catalogSpec`): one activity -> one node, one connection -> one edge with its
 *     outcome label. Dispatched sub-workflows stay one node with `subWorkflowId`.
 *     Coded BrainCell loop flows receive `CODED_FLOW_DESCRIPTION`.
 *  2. Engine-exported `CatalogFlowGraph` JSON produced by `CatalogFlowPolicy.ExportGraph`
 *     (via `Tamma.FlowRunner graph`), plus `{ schema_version: 1, graphs: [...] }` bundles:
 *     TypeScript never re-implements engine routing rules; it only maps the engine's
 *     exported stages, ends, and routes into viewer data.
 *
 * Pure TypeScript with zero runtime dependencies and strictly erasable syntax so
 * both bundlers and Node's native TypeScript runner execute the exact same source.
 */

export const CODED_FLOW_DESCRIPTION =
  'Engine control loop: the business steps are decided in engine code.';

export type ElsaConversionErrorCode =
  | 'INVALID_JSON'
  | 'INVALID_WORKFLOW'
  | 'UNSUPPORTED_ROOT'
  | 'UNSUPPORTED_CATALOG_SPEC'
  | 'UNKNOWN_NODE_TYPE'
  | 'DANGLING_CONNECTION'
  | 'DUPLICATE_ID'
  | 'DUPLICATE_WORKFLOW_ID';

export class ElsaConversionError extends Error {
  readonly code: ElsaConversionErrorCode;
  readonly workflowId?: string;
  readonly nodeId?: string;

  constructor(
    code: ElsaConversionErrorCode,
    message: string,
    context?: { workflowId?: string; nodeId?: string },
  ) {
    super(message);
    this.name = 'ElsaConversionError';
    this.code = code;
    if (context?.workflowId !== undefined) {
      this.workflowId = context.workflowId;
    }
    if (context?.nodeId !== undefined) {
      this.nodeId = context.nodeId;
    }
  }
}

export interface ElsaActivityTypeInfo {
  readonly kind: WorkflowNodeKind;
  readonly description?: string;
  readonly outcomes?: readonly string[];
  readonly interactions?: readonly string[];
  readonly isSubWorkflowDispatch?: boolean;
}

export interface ConvertElsaWorkflowOptions {
  /** Optional repo-relative source path attached to `WorkflowMetadata.sourceFile`. */
  readonly sourceFile?: string;
  /** Optional extra known Elsa activity types merged on top of `BUILTIN_ELSA_ACTIVITY_TYPES`. */
  readonly activityTypes?: Readonly<Record<string, ElsaActivityTypeInfo>>;
}

export interface ElsaWorkflowInput {
  readonly definition: unknown;
  readonly sourceFile?: string;
}

export interface ConvertElsaDatasetOptions {
  /** Optional timestamp; omitted by default so output is byte-for-byte deterministic. */
  readonly generatedAt?: string;
  /** Optional dataset source label. */
  readonly source?: string;
  /** Optional extra known Elsa activity types merged on top of `BUILTIN_ELSA_ACTIVITY_TYPES`. */
  readonly activityTypes?: Readonly<Record<string, ElsaActivityTypeInfo>>;
}

const ALL_KINDS: readonly WorkflowNodeKind[] = [
  'activity',
  'decision',
  'dispatch-subworkflow',
  'api-call',
  'wait/bookmark',
  'gate',
  'terminal',
];

const GENERATOR_ID = '@tamma/workflow-viewer/elsa-converter';

const CATALOG_ACTIVITY_TYPES = new Set<string>([
  'Tamma.BrainCell.InitCatalogFlow',
  'Tamma.BrainCell.PrepareCatalogStep',
  'Tamma.BrainCell.AdvanceCatalogFlow',
  'Tamma.BrainCell.FinishCatalogFlow',
]);

const KNOWN_STAGE_KINDS = new Set<string>(['work', 'review_vote', 'gate', 'bookkeeping']);

/**
 * Authoritative registry of known Elsa 3 built-in primitives and Tamma BrainCell
 * activities (synced with `apps/tamma-elsa/flows/brain/catalog/activity-catalog.json`).
 * Any activity type absent from this map (and `options.activityTypes`) is an error.
 */
export const BUILTIN_ELSA_ACTIVITY_TYPES: Readonly<Record<string, ElsaActivityTypeInfo>> = {
  // Standard Elsa 3 primitives
  'Elsa.Start': { kind: 'activity', description: 'Marks the starting point of a flowchart.' },
  'Elsa.Finish': { kind: 'terminal', description: 'Completes the workflow.', outcomes: [] },
  'Elsa.End': { kind: 'terminal', description: 'Ends the workflow.', outcomes: [] },
  'Elsa.Complete': { kind: 'terminal', description: 'Completes the workflow.', outcomes: [] },
  'Elsa.Fault': { kind: 'terminal', description: 'Faults the workflow.', outcomes: [] },
  'Elsa.Flowchart': { kind: 'activity', description: 'Nested flowchart container.' },
  'Elsa.Sequence': { kind: 'activity', description: 'Runs child activities in sequence.' },
  'Elsa.Parallel': { kind: 'activity', description: 'Runs child activities in parallel.' },
  'Elsa.SetVariable': { kind: 'activity', description: 'Assigns a value to a workflow variable.' },
  'Elsa.SetOutput': { kind: 'activity', description: 'Sets a workflow output value.' },
  'Elsa.WriteLine': { kind: 'activity', description: 'Writes text output.' },
  'Elsa.Break': { kind: 'activity', description: 'Breaks out of an enclosing loop.' },
  'Elsa.Correlate': { kind: 'activity', description: 'Sets the workflow correlation id.' },
  'Elsa.PublishEvent': {
    kind: 'activity',
    description: 'Publishes a workflow event.',
    interactions: ['Publishes an event'],
  },
  'Elsa.FlowDecision': {
    kind: 'decision',
    description: 'Boolean branch — routes to True / False based on a condition.',
    outcomes: ['True', 'False'],
  },
  'Elsa.If': {
    kind: 'decision',
    description: 'Conditional branch (True / False).',
    outcomes: ['True', 'False'],
  },
  'Elsa.FlowSwitch': {
    kind: 'decision',
    description: 'Multi-way branch — routes to one of several named outcomes.',
  },
  'Elsa.Switch': {
    kind: 'decision',
    description: 'Multi-way branch — routes to one of several named outcomes.',
  },
  'Elsa.ForEach': { kind: 'decision', description: 'Iterates over a collection.', outcomes: ['Done'] },
  'Elsa.While': { kind: 'decision', description: 'Repeats while a condition holds.', outcomes: ['Done'] },
  'Elsa.For': { kind: 'decision', description: 'Counted loop.', outcomes: ['Done'] },
  'Elsa.FlowJoin': { kind: 'decision', description: 'Joins incoming branches.' },
  'Elsa.Fork': { kind: 'decision', description: 'Splits execution into parallel branches.' },
  'Elsa.Join': { kind: 'decision', description: 'Joins parallel branches.' },
  'Elsa.DispatchWorkflow': {
    kind: 'dispatch-subworkflow',
    description: 'Dispatches a sub-workflow (Elsa.DispatchWorkflow).',
    interactions: ['Dispatches another workflow'],
    isSubWorkflowDispatch: true,
  },
  'Elsa.RunWorkflow': {
    kind: 'dispatch-subworkflow',
    description: 'Runs a sub-workflow inline and waits for its result.',
    interactions: ['Dispatches another workflow'],
    isSubWorkflowDispatch: true,
  },
  'Elsa.Delay': {
    kind: 'wait/bookmark',
    description: 'Pauses execution for a fixed duration.',
    interactions: ['Waits on a timer'],
  },
  'Elsa.Timer': {
    kind: 'wait/bookmark',
    description: 'Triggers on a timer schedule.',
    interactions: ['Waits on a timer'],
  },
  'Elsa.StartAt': {
    kind: 'wait/bookmark',
    description: 'Waits until a specific timestamp.',
    interactions: ['Waits on a timer'],
  },
  'Elsa.Cron': {
    kind: 'wait/bookmark',
    description: 'Triggers on a cron schedule.',
    interactions: ['Waits on a timer'],
  },
  'Elsa.Event': {
    kind: 'wait/bookmark',
    description: 'Waits for an external event bookmark.',
    interactions: ['Waits on a bookmark'],
  },
  'Elsa.SendHttpRequest': {
    kind: 'api-call',
    description: 'Sends an outbound HTTP request.',
    interactions: ['HTTP call'],
  },
  'Elsa.HttpEndpoint': {
    kind: 'api-call',
    description: 'Listens for an incoming HTTP request.',
    interactions: ['HTTP endpoint'],
  },
  'Elsa.SendEmail': {
    kind: 'api-call',
    description: 'Sends an email message.',
    interactions: ['Email delivery'],
  },

  // Tamma BrainCell activities (activity-catalog.json)
  'Tamma.BrainCell.InitCatalogFlow': {
    kind: 'activity',
    description: 'Initialize declarative catalog flow state and record run.started.',
  },
  'Tamma.BrainCell.PrepareCatalogStep': {
    kind: 'decision',
    description: 'Resolve the next catalog flow step, human gate, or terminal state.',
    outcomes: ['ExecuteStep', 'AwaitHuman', 'Terminal'],
  },
  'Tamma.BrainCell.AdvanceCatalogFlow': {
    kind: 'activity',
    description: 'Apply a step receipt or human response to catalog flow state.',
  },
  'Tamma.BrainCell.FinishCatalogFlow': {
    kind: 'activity',
    description: 'Write the terminal mailbox directive and record run.finished.',
  },
  'Tamma.BrainCell.WaitForDesktopStepActivity': {
    kind: 'wait/bookmark',
    description: 'Suspends waiting for a client step receipt.',
    outcomes: ['Succeeded', 'NeedsRevision', 'Failed', 'Blocked', 'NeedsApproval', 'Denied', 'Expired'],
    interactions: ['Waits on a bookmark (client step receipt)'],
  },
  'Tamma.BrainCell.WaitForHumanResponseActivity': {
    kind: 'gate',
    description: 'Suspends waiting for a human approval or decision.',
    outcomes: ['Responded', 'Expired'],
    interactions: ['Waits on a bookmark (human response)'],
  },
  'Tamma.BrainCell.DesktopCodingInitActivity': {
    kind: 'activity',
    description: 'Initialize the Desktop coding state from the task and record run.started.',
  },
  'Tamma.BrainCell.DesktopCodingPrepareStepActivity': {
    kind: 'decision',
    description: 'Resolve the next coding step, debug hand-off, pending wait, or terminal state.',
    outcomes: ['ExecuteStep', 'AwaitHuman', 'Terminal'],
  },
  'Tamma.BrainCell.DesktopCodingAdvanceActivity': {
    kind: 'activity',
    description: 'Apply a step receipt to the Desktop coding state.',
  },
  'Tamma.BrainCell.DesktopCodingApplyHumanResponseActivity': {
    kind: 'activity',
    description: 'Apply a human answer to the Desktop coding state.',
  },
  'Tamma.BrainCell.DesktopCodingFinishActivity': {
    kind: 'activity',
    description: 'Write the terminal mailbox directive and record run.finished.',
  },
  'Tamma.BrainCell.DesktopCycleInitActivity': {
    kind: 'activity',
    description: 'Initialize the Desktop cycle state and record run.started.',
  },
  'Tamma.BrainCell.DesktopCyclePrepareStepActivity': {
    kind: 'decision',
    description: 'Resolve the next Desktop cycle step, pending wait, or terminal state.',
    outcomes: ['ExecuteStep', 'AwaitHuman', 'Terminal'],
  },
  'Tamma.BrainCell.DesktopCycleAdvanceActivity': {
    kind: 'activity',
    description: 'Apply a step receipt outcome to Desktop cycle state.',
  },
  'Tamma.BrainCell.DesktopCycleApplyHumanResponseActivity': {
    kind: 'activity',
    description: 'Apply a human response to Desktop cycle state.',
  },
  'Tamma.BrainCell.DesktopCycleFinishActivity': {
    kind: 'activity',
    description: 'Write the terminal mailbox directive and record run.finished.',
  },
  'Tamma.BrainCell.DesktopDebugInitActivity': {
    kind: 'activity',
    description: 'Initialize the Desktop debug state and record run.started.',
  },
  'Tamma.BrainCell.DesktopDebugPrepareStepActivity': {
    kind: 'decision',
    description: 'Resolve the next Desktop debug step, pending wait, or terminal state.',
    outcomes: ['ExecuteStep', 'AwaitHuman', 'Terminal'],
  },
  'Tamma.BrainCell.DesktopDebugAdvanceActivity': {
    kind: 'activity',
    description: 'Apply a step receipt to Desktop debug state.',
  },
  'Tamma.BrainCell.DesktopDebugApplyHumanResponseActivity': {
    kind: 'activity',
    description: 'Apply a human response to Desktop debug state.',
  },
  'Tamma.BrainCell.DesktopDebugFinishActivity': {
    kind: 'activity',
    description: 'Write the terminal mailbox directive and record run.finished.',
  },
  'Tamma.BrainCell.DesktopRequirementsInitActivity': {
    kind: 'activity',
    description: 'Initialize the Desktop requirements state and record run.started.',
  },
  'Tamma.BrainCell.DesktopRequirementsPrepareStepActivity': {
    kind: 'decision',
    description: 'Resolve the next Desktop requirements step, pending wait, or terminal state.',
    outcomes: ['ExecuteStep', 'AwaitHuman', 'Terminal'],
  },
  'Tamma.BrainCell.DesktopRequirementsAdvanceActivity': {
    kind: 'activity',
    description: 'Apply a step receipt to Desktop requirements state.',
  },
  'Tamma.BrainCell.DesktopRequirementsApplyHumanResponseActivity': {
    kind: 'activity',
    description: 'Apply a human response to Desktop requirements state.',
  },
  'Tamma.BrainCell.DesktopRequirementsFinishActivity': {
    kind: 'activity',
    description: 'Write the terminal mailbox directive and record run.finished.',
  },
  'Tamma.BrainCell.DesktopTriageInitActivity': {
    kind: 'activity',
    description: 'Initialize the Desktop triage state and record run.started.',
  },
  'Tamma.BrainCell.DesktopTriagePrepareStepActivity': {
    kind: 'decision',
    description: 'Resolve the next Desktop triage step, pending wait, or terminal state.',
    outcomes: ['ExecuteStep', 'AwaitHuman', 'Terminal'],
  },
  'Tamma.BrainCell.DesktopTriageAdvanceActivity': {
    kind: 'activity',
    description: 'Apply a step receipt to Desktop triage state.',
  },
  'Tamma.BrainCell.DesktopTriageApplyHumanResponseActivity': {
    kind: 'activity',
    description: 'Apply a human response to Desktop triage state.',
  },
  'Tamma.BrainCell.DesktopTriageFinishActivity': {
    kind: 'activity',
    description: 'Write the terminal mailbox directive and record run.finished.',
  },
  'Tamma.BrainCell.RepoGitInitActivity': {
    kind: 'activity',
    description: 'Initialize repo git workflow state and record run.started.',
  },
  'Tamma.BrainCell.RepoGitPrepareStepActivity': {
    kind: 'decision',
    description: 'Resolve the next repo git step, approval gate, or terminal state.',
    outcomes: ['ExecuteStep', 'Approve', 'Terminal'],
  },
  'Tamma.BrainCell.RepoGitAdvanceActivity': {
    kind: 'activity',
    description: 'Apply a step receipt to repo git workflow state.',
  },
  'Tamma.BrainCell.RepoGitReportActivity': {
    kind: 'activity',
    description: 'Write the terminal repo git report and record run.finished.',
  },
};

// ---------------------------------------------------------------------------
// Semver helpers (exact match to Tamma.FlowStore.FlowSemVer / FlowVersionRange)
// ---------------------------------------------------------------------------

interface SemVer {
  readonly major: number;
  readonly minor: number;
  readonly patch: number;
}

const SEMVER_RE = /^(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})$/;

function parseSemVer(text: string): SemVer | undefined {
  const m = SEMVER_RE.exec(text.trim());
  if (m === null) {
    return undefined;
  }
  return {
    major: Number.parseInt(m[1]!, 10),
    minor: Number.parseInt(m[2]!, 10),
    patch: Number.parseInt(m[3]!, 10),
  };
}

function compareSemVer(a: SemVer, b: SemVer): number {
  if (a.major !== b.major) {
    return a.major - b.major;
  }
  if (a.minor !== b.minor) {
    return a.minor - b.minor;
  }
  return a.patch - b.patch;
}

/**
 * Matches a `major.minor.patch` version against an exact version or `^`/`~` range,
 * using the exact rules of `Tamma.FlowStore.FlowVersionRange`.
 */
export function matchesSemVerRange(version: string, range: string): boolean {
  const v = parseSemVer(version);
  if (v === undefined) {
    return false;
  }
  const trimmed = range.trim();
  if (trimmed.length === 0) {
    return false;
  }
  const first = trimmed.charAt(0);
  const op = first === '^' || first === '~' ? first : '=';
  const floor = parseSemVer(op === '=' ? trimmed : trimmed.slice(1));
  if (floor === undefined) {
    return false;
  }
  if (op === '^') {
    return v.major === floor.major && compareSemVer(v, floor) >= 0;
  }
  if (op === '~') {
    return v.major === floor.major && v.minor === floor.minor && compareSemVer(v, floor) >= 0;
  }
  return compareSemVer(v, floor) === 0;
}

// ---------------------------------------------------------------------------
// Small type-safe helpers
// ---------------------------------------------------------------------------

type JsonRecord = Record<string, unknown>;

function isRecord(value: unknown): value is JsonRecord {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function asNonEmptyString(value: unknown): string | undefined {
  return typeof value === 'string' && value.trim().length > 0 ? value : undefined;
}

function compareStrings(a: string, b: string): number {
  if (a < b) {
    return -1;
  }
  if (a > b) {
    return 1;
  }
  return 0;
}

function extractLiteralStringInput(raw: unknown): string | undefined {
  if (typeof raw === 'string' && raw.trim().length > 0) {
    return raw;
  }
  if (!isRecord(raw)) {
    return undefined;
  }
  const expr = raw.expression;
  if (
    isRecord(expr) &&
    expr.type === 'Literal' &&
    typeof expr.value === 'string' &&
    expr.value.trim().length > 0
  ) {
    return expr.value;
  }
  if (typeof raw.value === 'string' && raw.value.trim().length > 0) {
    return raw.value;
  }
  return undefined;
}

function parseJsonObject(input: unknown): JsonRecord {
  let parsed: unknown = input;
  if (typeof input === 'string') {
    try {
      parsed = JSON.parse(input);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : String(err);
      throw new ElsaConversionError('INVALID_JSON', `Failed to parse JSON: ${msg}`);
    }
  }
  if (!isRecord(parsed)) {
    throw new ElsaConversionError('INVALID_WORKFLOW', 'Input must be a JSON object.');
  }
  return parsed;
}

function isEngineGraphDocument(doc: JsonRecord): boolean {
  return (
    doc.schema_version === 1 &&
    typeof doc.workflow_id === 'string' &&
    Array.isArray(doc.stages) &&
    Array.isArray(doc.routes)
  );
}

function isGraphBundleDocument(doc: JsonRecord): boolean {
  return doc.schema_version === 1 && Array.isArray(doc.graphs);
}

// ---------------------------------------------------------------------------
// Public entry points
// ---------------------------------------------------------------------------

/**
 * Convert a single workflow input — either an Elsa Flowchart JSON or an
 * engine-exported `CatalogFlowGraph` JSON — into `@tamma/workflow-viewer`'s
 * `WorkflowMetadata`.
 */
export function convertElsaWorkflow(
  input: unknown,
  options: ConvertElsaWorkflowOptions = {},
): WorkflowMetadata {
  const doc = parseJsonObject(input);
  if (isEngineGraphDocument(doc)) {
    return convertEngineGraph(doc, options);
  }
  return convertElsaFlowchart(doc, options);
}

/**
 * Convert a collection of workflow inputs (Elsa Flowcharts, engine-exported
 * `CatalogFlowGraph` objects, or `{ schema_version: 1, graphs: [...] }` bundles)
 * into a deterministic `WorkflowDataset`.
 *
 * Multiple versions of the same `flowId` load together:
 *  - Duplicate `(flowId, version)` (or duplicate unversioned id) is an error.
 *  - The highest semver version of each `flowId` keeps `id = flowId`.
 *  - Older versions receive `id = "<flowId>@<version>"`.
 *  - Workflows are sorted deterministically by `(flowId, semver ascending)`.
 *  - `subWorkflowResolves` matches by version range when `subWorkflowVersion` is present.
 */
export function convertElsaDataset(
  inputs: ReadonlyArray<unknown>,
  options: ConvertElsaDatasetOptions = {},
): WorkflowDataset {
  const rawWorkflows: WorkflowMetadata[] = [];

  for (const item of inputs) {
    let rawDef: unknown = item;
    let sourceFile: string | undefined;
    if (isWorkflowInputWrapper(item)) {
      rawDef = item.definition;
      sourceFile = item.sourceFile;
    }

    const parsed = parseJsonObject(rawDef);
    const entries: JsonRecord[] = isGraphBundleDocument(parsed)
      ? (parsed.graphs as unknown[]).map((entry) => parseJsonObject(entry))
      : [parsed];

    for (const entry of entries) {
      const wfOptions: ConvertElsaWorkflowOptions = {};
      if (sourceFile !== undefined) {
        (wfOptions as { sourceFile?: string }).sourceFile = sourceFile;
      }
      if (options.activityTypes !== undefined) {
        (
          wfOptions as { activityTypes?: Readonly<Record<string, ElsaActivityTypeInfo>> }
        ).activityTypes = options.activityTypes;
      }
      rawWorkflows.push(convertElsaWorkflow(entry, wfOptions));
    }
  }

  // Group by base flowId, check for duplicate (flowId, version), and assign stable dataset ids.
  const byFlowId = new Map<string, WorkflowMetadata[]>();
  const seenKeys = new Set<string>();

  for (const wf of rawWorkflows) {
    const flowId = wf.flowId ?? wf.id;
    const dedupKey = `${flowId}@${wf.version ?? ''}`;
    if (seenKeys.has(dedupKey)) {
      throw new ElsaConversionError(
        'DUPLICATE_WORKFLOW_ID',
        `Duplicate workflow "${flowId}"${wf.version !== undefined ? ` version "${wf.version}"` : ''} in dataset.`,
        { workflowId: flowId },
      );
    }
    seenKeys.add(dedupKey);
    const list = byFlowId.get(flowId) ?? [];
    list.push(wf);
    byFlowId.set(flowId, list);
  }

  const workflows: WorkflowMetadata[] = [];
  const versionsByFlowId = new Map<string, string[]>();

  for (const flowId of [...byFlowId.keys()].sort(compareStrings)) {
    const group = byFlowId.get(flowId)!;
    group.sort((a, b) => compareVersionStrings(a.version, b.version));

    const versions: string[] = [];
    for (let i = 0; i < group.length; i++) {
      const wf = group[i]!;
      const isLatest = i === group.length - 1;
      wf.flowId = flowId;
      wf.id = isLatest || wf.version === undefined ? flowId : `${flowId}@${wf.version}`;
      if (wf.version !== undefined) {
        versions.push(wf.version);
      }
      workflows.push(wf);
    }
    versionsByFlowId.set(flowId, versions);
  }

  // Version-aware sub-workflow resolution.
  for (const wf of workflows) {
    for (const node of wf.nodes) {
      if (node.subWorkflowId === undefined) {
        continue;
      }
      const availableVersions = versionsByFlowId.get(node.subWorkflowId);
      if (availableVersions === undefined) {
        node.subWorkflowResolves = false;
      } else if (node.subWorkflowVersion !== undefined) {
        node.subWorkflowResolves = availableVersions.some((v) =>
          matchesSemVerRange(v, node.subWorkflowVersion!),
        );
      } else {
        node.subWorkflowResolves = true;
      }
    }
  }

  const dataset: WorkflowDataset = {
    generator: GENERATOR_ID,
    kinds: [...ALL_KINDS],
    workflowCount: workflows.length,
    workflows,
  };
  if (options.generatedAt !== undefined) {
    dataset.generatedAt = options.generatedAt;
  }
  if (options.source !== undefined) {
    dataset.source = options.source;
  }
  return dataset;
}

function compareVersionStrings(a: string | undefined, b: string | undefined): number {
  if (a === undefined && b === undefined) {
    return 0;
  }
  if (a === undefined) {
    return -1;
  }
  if (b === undefined) {
    return 1;
  }
  const pa = parseSemVer(a);
  const pb = parseSemVer(b);
  if (pa !== undefined && pb !== undefined) {
    return compareSemVer(pa, pb);
  }
  return compareStrings(a, b);
}

function isWorkflowInputWrapper(value: unknown): value is ElsaWorkflowInput {
  return (
    isRecord(value) &&
    Object.prototype.hasOwnProperty.call(value, 'definition') &&
    !Object.prototype.hasOwnProperty.call(value, 'definitionId') &&
    !Object.prototype.hasOwnProperty.call(value, 'root') &&
    !Object.prototype.hasOwnProperty.call(value, 'schema_version')
  );
}

// ---------------------------------------------------------------------------
// Input 1: Elsa Flowchart JSON converter
// ---------------------------------------------------------------------------

const STANDARD_ACTIVITY_PROPS = new Set<string>([
  'id',
  'nodeId',
  'name',
  'type',
  'version',
  'customProperties',
  'metadata',
  'runAsynchronously',
]);

function convertElsaFlowchart(
  doc: JsonRecord,
  options: ConvertElsaWorkflowOptions,
): WorkflowMetadata {
  const definitionId = asNonEmptyString(doc.definitionId);
  if (definitionId === undefined) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      'Elsa workflow definition must have a non-empty string "definitionId".',
    );
  }

  let name = definitionId;
  if (doc.name !== undefined) {
    if (typeof doc.name !== 'string') {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${definitionId}": "name" must be a string.`,
        { workflowId: definitionId },
      );
    }
    if (doc.name.trim().length > 0) {
      name = doc.name;
    }
  }

  let description = '';
  if (doc.description !== undefined) {
    if (typeof doc.description !== 'string') {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${definitionId}": "description" must be a string.`,
        { workflowId: definitionId },
      );
    }
    description = doc.description;
  }

  const root = doc.root;
  if (!isRecord(root)) {
    throw new ElsaConversionError(
      'UNSUPPORTED_ROOT',
      `Workflow "${definitionId}": missing "root" object.`,
      { workflowId: definitionId },
    );
  }
  if (root.type !== 'Elsa.Flowchart') {
    const rootType = typeof root.type === 'string' ? root.type : String(root.type);
    throw new ElsaConversionError(
      'UNSUPPORTED_ROOT',
      `Workflow "${definitionId}": unsupported root type "${rootType}"; expected "Elsa.Flowchart".`,
      { workflowId: definitionId },
    );
  }

  const customProps = isRecord(doc.customProperties) ? doc.customProperties : undefined;
  const flowVersion = asNonEmptyString(customProps?.['tamma:flowVersion']);

  if (!Array.isArray(root.activities) || root.activities.length === 0) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      `Workflow "${definitionId}": Flowchart root must have a non-empty "activities" array.`,
      { workflowId: definitionId },
    );
  }

  const rawActivities: JsonRecord[] = [];
  for (let i = 0; i < root.activities.length; i++) {
    const raw: unknown = root.activities[i];
    if (!isRecord(raw)) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${definitionId}": activity at index ${i} must be an object.`,
        { workflowId: definitionId },
      );
    }
    rawActivities.push(raw);
  }

  // Raw stage-list definitions must be exported by the C# engine so routing rules live in one place.
  const hasCatalogSpec =
    customProps?.['tamma:catalogSpec'] !== undefined && customProps['tamma:catalogSpec'] !== null;
  const hasCatalogActivity = rawActivities.some(
    (act) => typeof act.type === 'string' && CATALOG_ACTIVITY_TYPES.has(act.type),
  );
  if (hasCatalogSpec || hasCatalogActivity) {
    throw new ElsaConversionError(
      'UNSUPPORTED_CATALOG_SPEC',
      `Workflow "${definitionId}": declarative catalogSpec flows must be exported via the engine (Tamma.FlowRunner graph) rather than parsed directly in TypeScript.`,
      { workflowId: definitionId },
    );
  }

  const registry: Record<string, ElsaActivityTypeInfo> =
    options.activityTypes !== undefined
      ? { ...BUILTIN_ELSA_ACTIVITY_TYPES, ...options.activityTypes }
      : { ...BUILTIN_ELSA_ACTIVITY_TYPES };

  const rawConnections = root.connections ?? [];
  if (!Array.isArray(rawConnections)) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      `Workflow "${definitionId}": Flowchart "connections" must be an array.`,
      { workflowId: definitionId },
    );
  }

  const activityIds = new Set<string>();
  for (let i = 0; i < rawActivities.length; i++) {
    const raw = rawActivities[i]!;
    const id = asNonEmptyString(raw.id);
    if (id === undefined) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${definitionId}": activity at index ${i} is missing a non-empty string "id".`,
        { workflowId: definitionId },
      );
    }
    if (activityIds.has(id)) {
      throw new ElsaConversionError(
        'DUPLICATE_ID',
        `Workflow "${definitionId}": duplicate activity id "${id}".`,
        { workflowId: definitionId, nodeId: id },
      );
    }
    const type = asNonEmptyString(raw.type);
    if (type === undefined) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${definitionId}": activity "${id}" is missing a non-empty string "type".`,
        { workflowId: definitionId, nodeId: id },
      );
    }
    if (registry[type] === undefined) {
      throw new ElsaConversionError(
        'UNKNOWN_NODE_TYPE',
        `Workflow "${definitionId}": activity "${id}" has unknown node type "${type}".`,
        { workflowId: definitionId, nodeId: id },
      );
    }
    activityIds.add(id);
  }

  const edges: WorkflowEdge[] = [];
  const outgoingPorts = new Map<string, string[]>();
  const incomingCount = new Map<string, number>();

  for (let i = 0; i < rawConnections.length; i++) {
    const conn: unknown = rawConnections[i];
    if (!isRecord(conn) || !isRecord(conn.source) || !isRecord(conn.target)) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${definitionId}": connection at index ${i} must have "source" and "target" objects.`,
        { workflowId: definitionId },
      );
    }
    const from = asNonEmptyString(conn.source.activity);
    const to = asNonEmptyString(conn.target.activity);
    if (from === undefined || to === undefined) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${definitionId}": connection at index ${i} is missing source or target activity id.`,
        { workflowId: definitionId },
      );
    }
    if (!activityIds.has(from)) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${definitionId}": connection at index ${i} references unknown source activity "${from}".`,
        { workflowId: definitionId, nodeId: from },
      );
    }
    if (!activityIds.has(to)) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${definitionId}": connection at index ${i} references unknown target activity "${to}".`,
        { workflowId: definitionId, nodeId: to },
      );
    }

    const port = asNonEmptyString(conn.source.port);
    edges.push(port !== undefined ? { from, to, label: port } : { from, to });

    incomingCount.set(to, (incomingCount.get(to) ?? 0) + 1);
    if (port !== undefined) {
      const list = outgoingPorts.get(from) ?? [];
      if (!list.includes(port)) {
        list.push(port);
        outgoingPorts.set(from, list);
      }
    }
  }

  let startId: string | undefined;
  if (root.start !== undefined && root.start !== null) {
    const explicitStart = asNonEmptyString(root.start);
    if (explicitStart === undefined || !activityIds.has(explicitStart)) {
      const startDesc = typeof root.start === 'string' ? root.start : JSON.stringify(root.start);
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${definitionId}": Flowchart root.start references unknown activity "${startDesc}".`,
        { workflowId: definitionId },
      );
    }
    startId = explicitStart;
  } else {
    for (const act of rawActivities) {
      const actCustom = isRecord(act.customProperties) ? act.customProperties : undefined;
      if (actCustom?.canStartWorkflow === true || actCustom?.isStart === true) {
        startId = act.id as string;
        break;
      }
    }
    if (startId === undefined) {
      const firstRoot = rawActivities.find((act) => (incomingCount.get(act.id as string) ?? 0) === 0);
      startId = (firstRoot ?? rawActivities[0]!).id as string;
    }
  }

  const isCodedBrainCellLoop = rawActivities.some(
    (act) => typeof act.type === 'string' && act.type.startsWith('Tamma.BrainCell.'),
  );
  if (isCodedBrainCellLoop && !description.includes(CODED_FLOW_DESCRIPTION)) {
    description =
      description.length > 0 ? `${description} — ${CODED_FLOW_DESCRIPTION}` : CODED_FLOW_DESCRIPTION;
  }

  const nodes: WorkflowNode[] = rawActivities.map((act) => {
    const id = act.id as string;
    const type = act.type as string;
    const meta = registry[type]!;
    const actMetadata = isRecord(act.metadata) ? act.metadata : undefined;
    const actCustom = isRecord(act.customProperties) ? act.customProperties : undefined;

    const displayName =
      asNonEmptyString(actMetadata?.displayText) ?? asNonEmptyString(act.name) ?? id;
    const desc = asNonEmptyString(actMetadata?.description) ?? meta.description ?? '';

    const inputs: WorkflowPort[] = [];
    const outputs: WorkflowPort[] = [];
    for (const key of Object.keys(act).sort(compareStrings)) {
      if (STANDARD_ACTIVITY_PROPS.has(key)) {
        continue;
      }
      const prop = act[key];
      if (!isRecord(prop)) {
        continue;
      }
      const typeName = asNonEmptyString(prop.typeName) ?? 'Object';
      if (isRecord(prop.expression)) {
        inputs.push({ name: key, type: typeName, description: '' });
      } else if (isRecord(prop.memoryReference)) {
        outputs.push({ name: key, type: typeName, description: '' });
      }
    }

    const connPorts = outgoingPorts.get(id) ?? [];
    const outcomes =
      connPorts.length > 0
        ? connPorts
        : meta.outcomes !== undefined
          ? [...meta.outcomes]
          : [];
    const interactions = meta.interactions !== undefined ? [...meta.interactions] : [];

    const node: WorkflowNode = {
      id,
      name: displayName,
      className: type,
      kind: meta.kind,
      description: desc,
      inputs,
      outputs,
      outcomes,
      interactions,
    };

    if (id === startId) {
      node.isStart = true;
    }

    const subWorkflowId =
      meta.isSubWorkflowDispatch === true
        ? extractLiteralStringInput(act.workflowDefinitionId) ??
          extractLiteralStringInput(act.workflowId) ??
          asNonEmptyString(actCustom?.['tamma:subWorkflowId'])
        : asNonEmptyString(actCustom?.['tamma:subWorkflowId']);

    if (subWorkflowId !== undefined) {
      node.subWorkflowId = subWorkflowId;
      node.kind = 'dispatch-subworkflow';
      const subVer = asNonEmptyString(actCustom?.['tamma:subWorkflowVersion']);
      if (subVer !== undefined) {
        node.subWorkflowVersion = subVer;
      }
      if (!node.interactions.includes('Dispatches another workflow')) {
        node.interactions.push('Dispatches another workflow');
      }
    }

    return node;
  });

  const result: WorkflowMetadata = {
    id: definitionId,
    flowId: definitionId,
    name,
    description,
    parsed: true,
    nodes,
    edges,
  };
  if (flowVersion !== undefined) {
    result.version = flowVersion;
  }
  if (options.sourceFile !== undefined) {
    result.sourceFile = options.sourceFile;
  }
  return result;
}

// ---------------------------------------------------------------------------
// Input 2: Engine-exported CatalogFlowGraph JSON converter
// ---------------------------------------------------------------------------

function convertEngineGraph(
  doc: JsonRecord,
  options: ConvertElsaWorkflowOptions,
): WorkflowMetadata {
  const workflowId = asNonEmptyString(doc.workflow_id);
  if (workflowId === undefined) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      'Engine graph JSON must have a non-empty string "workflow_id".',
    );
  }

  const name = asNonEmptyString(doc.name) ?? workflowId;
  const description = typeof doc.description === 'string' ? doc.description : '';
  const version = asNonEmptyString(doc.version);
  const note = asNonEmptyString(doc.note);

  const rawStages = doc.stages;
  const rawEnds = doc.ends ?? [];
  const rawRoutes = doc.routes;
  const rawStarts = doc.start_stages ?? [];

  if (!Array.isArray(rawStages) || rawStages.length === 0) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      `Graph "${workflowId}": must contain a non-empty "stages" array.`,
      { workflowId },
    );
  }
  if (!Array.isArray(rawEnds)) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      `Graph "${workflowId}": "ends" must be an array.`,
      { workflowId },
    );
  }
  if (!Array.isArray(rawRoutes)) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      `Graph "${workflowId}": "routes" must be an array.`,
      { workflowId },
    );
  }
  if (!Array.isArray(rawStarts)) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      `Graph "${workflowId}": "start_stages" must be an array.`,
      { workflowId },
    );
  }

  const nodeIds = new Set<string>();
  const stageIds = new Set<string>();
  const stageNodes: WorkflowNode[] = [];

  for (let i = 0; i < rawStages.length; i++) {
    const s: unknown = rawStages[i];
    if (!isRecord(s)) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Graph "${workflowId}": stage at index ${i} must be an object.`,
        { workflowId },
      );
    }
    const stageId = asNonEmptyString(s.stage_id);
    const title = asNonEmptyString(s.title);
    const kind = asNonEmptyString(s.kind);
    if (stageId === undefined || title === undefined) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Graph "${workflowId}": stage at index ${i} requires non-empty "stage_id" and "title".`,
        { workflowId },
      );
    }
    if (nodeIds.has(stageId)) {
      throw new ElsaConversionError(
        'DUPLICATE_ID',
        `Graph "${workflowId}": duplicate stage_id "${stageId}".`,
        { workflowId, nodeId: stageId },
      );
    }
    if (kind === undefined || !KNOWN_STAGE_KINDS.has(kind)) {
      throw new ElsaConversionError(
        'UNKNOWN_NODE_TYPE',
        `Graph "${workflowId}", stage "${stageId}": unknown stage kind "${String(s.kind)}".`,
        { workflowId, nodeId: stageId },
      );
    }
    nodeIds.add(stageId);
    stageIds.add(stageId);
    stageNodes.push(mapEngineStage(stageId, title, kind, s));
  }

  const endNodes: WorkflowNode[] = [];
  for (let i = 0; i < rawEnds.length; i++) {
    const e: unknown = rawEnds[i];
    if (!isRecord(e)) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Graph "${workflowId}": end at index ${i} must be an object.`,
        { workflowId },
      );
    }
    const endId = asNonEmptyString(e.id);
    const endKind = asNonEmptyString(e.kind);
    if (endId === undefined || endKind === undefined) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Graph "${workflowId}": end at index ${i} requires "id" and "kind".`,
        { workflowId },
      );
    }
    if (nodeIds.has(endId)) {
      throw new ElsaConversionError(
        'DUPLICATE_ID',
        `Graph "${workflowId}": duplicate node id "${endId}".`,
        { workflowId, nodeId: endId },
      );
    }
    nodeIds.add(endId);
    endNodes.push(mapEngineEnd(endId, endKind, e));
  }

  const startSet = new Set<string>();
  for (const st of rawStarts) {
    const id = asNonEmptyString(st);
    if (id === undefined || !stageIds.has(id)) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Graph "${workflowId}": start_stages references unknown stage "${String(st)}".`,
        { workflowId },
      );
    }
    startSet.add(id);
  }
  for (const node of stageNodes) {
    if (startSet.has(node.id)) {
      node.isStart = true;
    }
  }

  const edges: WorkflowEdge[] = [];
  const outgoingLabels = new Map<string, string[]>();

  for (let i = 0; i < rawRoutes.length; i++) {
    const r: unknown = rawRoutes[i];
    if (!isRecord(r)) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Graph "${workflowId}": route at index ${i} must be an object.`,
        { workflowId },
      );
    }
    const from = asNonEmptyString(r.from);
    const to = asNonEmptyString(r.to);
    const result = asNonEmptyString(r.result);
    if (from === undefined || to === undefined || result === undefined) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Graph "${workflowId}": route at index ${i} requires "from", "to", and "result".`,
        { workflowId },
      );
    }
    if (!nodeIds.has(from)) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Graph "${workflowId}": route at index ${i} references unknown source "${from}".`,
        { workflowId, nodeId: from },
      );
    }
    if (!nodeIds.has(to)) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Graph "${workflowId}": route at index ${i} references unknown target "${to}".`,
        { workflowId, nodeId: to },
      );
    }

    const label = formatRouteLabel(r, result);
    edges.push({ from, to, label });
    const list = outgoingLabels.get(from) ?? [];
    if (!list.includes(label)) {
      list.push(label);
      outgoingLabels.set(from, list);
    }
  }

  for (const node of stageNodes) {
    node.outcomes = outgoingLabels.get(node.id) ?? [];
  }

  const metadata: WorkflowMetadata = {
    id: workflowId,
    flowId: workflowId,
    name,
    description,
    parsed: true,
    nodes: [...stageNodes, ...endNodes],
    edges,
  };
  if (version !== undefined) {
    metadata.version = version;
  }
  if (note !== undefined) {
    metadata.note = note;
  }
  if (options.sourceFile !== undefined) {
    metadata.sourceFile = options.sourceFile;
  }
  return metadata;
}

function mapEngineStage(
  stageId: string,
  title: string,
  stageKind: string,
  s: JsonRecord,
): WorkflowNode {
  const role = asNonEmptyString(s.role) ?? 'unknown';
  const subFlow = isRecord(s.sub_flow) ? s.sub_flow : undefined;
  const localFlow = asNonEmptyString(s.local_flow);
  const call = isRecord(s.call) ? s.call : undefined;
  const callKey = asNonEmptyString(call?.key);

  let kind: WorkflowNodeKind;
  let className: string;
  let subWorkflowId: string | undefined;
  let subWorkflowVersion: string | undefined;

  if (subFlow !== undefined && asNonEmptyString(subFlow.workflow_id) !== undefined) {
    kind = 'dispatch-subworkflow';
    className = 'CatalogSubFlow';
    subWorkflowId = asNonEmptyString(subFlow.workflow_id)!;
    subWorkflowVersion = asNonEmptyString(subFlow.version);
  } else if (localFlow !== undefined) {
    kind = 'dispatch-subworkflow';
    className = 'CatalogLocalFlow';
    subWorkflowId = localFlow;
  } else if (stageKind === 'gate') {
    kind = 'gate';
    className = 'CatalogGate';
  } else if (stageKind === 'review_vote') {
    kind = 'decision';
    className = 'CatalogReviewVote';
  } else if (callKey === 'forge.pr.checks.wait') {
    kind = 'wait/bookmark';
    className = 'CatalogWait';
  } else if (stageKind === 'bookkeeping') {
    kind = 'activity';
    className = 'CatalogBookkeeping';
  } else {
    kind = 'activity';
    className = 'CatalogWork';
  }

  const interactions: string[] = [];
  if (subWorkflowId !== undefined) {
    interactions.push(
      subWorkflowVersion !== undefined
        ? `Dispatches sub-workflow: ${subWorkflowId} (${subWorkflowVersion})`
        : `Dispatches sub-workflow: ${subWorkflowId}`,
    );
  }
  const approvalAction = asNonEmptyString(s.human_approval_action);
  if (approvalAction !== undefined) {
    interactions.push(`Requires human approval: ${approvalAction}`);
  }
  if (call !== undefined && asNonEmptyString(call.type) !== undefined) {
    const cType = asNonEmptyString(call.type)!;
    const checks = Array.isArray(call.checks) ? call.checks.map(String).join(', ') : undefined;
    interactions.push(
      callKey !== undefined
        ? `Calls ${cType} (${callKey})`
        : checks !== undefined
          ? `Calls ${cType} (${checks})`
          : `Calls ${cType}`,
    );
  }
  if (Array.isArray(s.after)) {
    for (const entry of s.after) {
      if (!isRecord(entry) || asNonEmptyString(entry.type) === undefined) {
        continue;
      }
      const aType = asNonEmptyString(entry.type)!;
      const aKey = asNonEmptyString(entry.key);
      const aChecks = Array.isArray(entry.checks) ? entry.checks.map(String).join(', ') : undefined;
      interactions.push(
        aKey !== undefined
          ? `After call: ${aType} (${aKey})`
          : aChecks !== undefined
            ? `After call: ${aType} (${aChecks})`
            : `After call: ${aType}`,
      );
    }
  }
  if (isRecord(s.for_each)) {
    const fromStage = asNonEmptyString(s.for_each.from_stage) ?? '?';
    const max = typeof s.for_each.max === 'number' ? s.for_each.max : '?';
    const mode = asNonEmptyString(s.for_each.mode) ?? 'sequential';
    const onError = asNonEmptyString(s.for_each.on_error) ?? 'stop';
    interactions.push(`For each from '${fromStage}' (max ${max}, ${mode}, on_error: ${onError})`);
  }
  if (Array.isArray(s.when)) {
    for (const clause of s.when) {
      if (!isRecord(clause)) {
        continue;
      }
      const lhs =
        asNonEmptyString(clause.input) !== undefined
          ? `input.${asNonEmptyString(clause.input)!}`
          : asNonEmptyString(clause.stage) !== undefined
            ? `stage.${asNonEmptyString(clause.stage)!}`
            : '?';
      const vals = Array.isArray(clause.in) ? clause.in.map(String).join(', ') : '';
      interactions.push(`When: ${lhs} in [${vals}]`);
    }
  }
  if (s.only_on_fail === true) {
    interactions.push('Undo stage (runs only after failure)');
  }
  if (s.finally === true) {
    interactions.push('Cleanup stage (runs before every end)');
  }
  if (isRecord(s.hash)) {
    const lock = asNonEmptyString(s.hash.lock);
    const match = asNonEmptyString(s.hash.match);
    if (lock !== undefined) {
      interactions.push(`Locks hash '${lock}'`);
    } else if (match !== undefined) {
      interactions.push(`Matches hash '${match}'`);
    }
  }
  const binds = asNonEmptyString(s.binds);
  if (binds !== undefined) {
    interactions.push(`Binds approval to hash '${binds}'`);
  }
  if (typeof s.max_retries === 'number' && s.max_retries > 0) {
    interactions.push(`Max automatic retries: ${s.max_retries}`);
  }

  const inputs: WorkflowPort[] = [];
  if (Array.isArray(s.reads_stages)) {
    for (const ref of s.reads_stages) {
      if (typeof ref === 'string') {
        inputs.push({ name: ref, type: 'stage-output', description: 'Reads output from stage' });
      }
    }
  }

  const outputs: WorkflowPort[] = [];
  if (isRecord(s.output_report)) {
    for (const fieldName of Object.keys(s.output_report).sort(compareStrings)) {
      const fieldType = asNonEmptyString(s.output_report[fieldName]) ?? 'report';
      outputs.push({ name: fieldName, type: fieldType, description: 'Reported output field' });
    }
  }

  const descParts: string[] = [];
  if (subWorkflowId !== undefined && subFlow !== undefined) {
    descParts.push(
      subWorkflowVersion !== undefined
        ? `Runs sub-workflow '${subWorkflowId}' (${subWorkflowVersion})`
        : `Runs sub-workflow '${subWorkflowId}'`,
    );
  } else if (localFlow !== undefined) {
    descParts.push(`Runs local flow '${localFlow}'`);
  } else if (stageKind === 'gate') {
    descParts.push(`Human gate (${role})`);
  } else if (stageKind === 'review_vote') {
    const seats = Array.isArray(s.seats) ? s.seats : undefined;
    descParts.push(
      seats !== undefined
        ? `Panel review (${seats.length} seats, pass: ${asNonEmptyString(s.pass) ?? 'majority'})`
        : `Review vote (${role})`,
    );
  } else if (stageKind === 'bookkeeping') {
    descParts.push(`Bookkeeping (${role})`);
  } else {
    descParts.push(`Work stage (${role})`);
  }
  if (s.read_only === true) {
    descParts.push('[read-only]');
  }
  if (s.only_on_fail === true) {
    descParts.push('[only on fail]');
  }
  if (s.finally === true) {
    descParts.push('[finally]');
  }

  const node: WorkflowNode = {
    id: stageId,
    name: title,
    className,
    kind,
    description: descParts.join(' '),
    inputs,
    outputs,
    outcomes: [],
    interactions,
  };
  if (subWorkflowId !== undefined) {
    node.subWorkflowId = subWorkflowId;
  }
  if (subWorkflowVersion !== undefined) {
    node.subWorkflowVersion = subWorkflowVersion;
  }
  return node;
}

function mapEngineEnd(endId: string, endKind: string, e: JsonRecord): WorkflowNode {
  const reason = asNonEmptyString(e.reason);
  const outcome = asNonEmptyString(e.outcome);
  const nextFlow = asNonEmptyString(e.next_flow);

  const labelKey = outcome ?? reason ?? endKind;
  const label = formatLabelWords(labelKey);
  const details: string[] = [`kind: ${endKind}`];
  if (outcome !== undefined) {
    details.push(`outcome: ${outcome}`);
  }
  if (reason !== undefined) {
    details.push(`reason: ${reason}`);
  }

  const interactions: string[] = [];
  if (nextFlow !== undefined) {
    interactions.push(`Offers next flow: ${nextFlow}`);
  }

  return {
    id: endId,
    name: label,
    className: 'CatalogEnd',
    kind: 'terminal',
    description: `Ends (${details.join(', ')}).`,
    inputs: [],
    outputs: [],
    outcomes: [],
    interactions,
  };
}

function formatRouteLabel(route: JsonRecord, result: string): string {
  const choice = asNonEmptyString(route.choice);
  const actor = asNonEmptyString(route.actor);
  const isDefault = route.is_default === true;

  let base = result;
  if (choice !== undefined && choice !== result) {
    base = `${result}: ${choice}`;
  }

  if (actor === 'orchestrator') {
    base = `${base} (orchestrator)`;
  } else if (actor === 'timeout' && choice !== 'timed_out' && result !== 'timed_out') {
    base = `${base} (timeout)`;
  }

  const metaParts: string[] = [];
  if (isRecord(route.loop)) {
    const loopName = asNonEmptyString(route.loop.name) ?? 'loop';
    const max = typeof route.loop.max === 'number' ? route.loop.max : undefined;
    const exhausted = route.loop.exhausted === true;
    const prefix = loopName === 'retry' ? 'retry' : `loop ${loopName}`;
    if (exhausted) {
      metaParts.push(max !== undefined ? `${prefix} max ${max} used up` : `${prefix} used up`);
    } else if (max !== undefined) {
      metaParts.push(`${prefix}, max ${max}`);
    } else {
      metaParts.push(`${prefix}, no cap`);
    }
  }

  if (Array.isArray(route.reset) && route.reset.length > 0) {
    metaParts.push(`resets: ${route.reset.map(String).join(', ')}`);
  }

  if (Array.isArray(route.skipped) && route.skipped.length > 0) {
    metaParts.push(`skips: ${route.skipped.map(String).join(', ')}`);
  }

  if (metaParts.length > 0) {
    base = `${base} [${metaParts.join(', ')}]`;
  }

  if (isDefault) {
    base = `${base} (default)`;
  }

  return base;
}

function formatLabelWords(key: string): string {
  return key
    .split(/[_-]+/)
    .filter((part) => part.length > 0)
    .map((part) => part.charAt(0).toUpperCase() + part.slice(1))
    .join(' ');
}
