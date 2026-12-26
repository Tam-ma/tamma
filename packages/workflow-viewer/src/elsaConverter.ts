import type {
  WorkflowDataset,
  WorkflowEdge,
  WorkflowMetadata,
  WorkflowNode,
  WorkflowNodeKind,
  WorkflowPort,
} from './types';

/**
 * Deterministic converter from Tamma Elsa 3 workflow definition JSON files into
 * the `@tamma/workflow-viewer` dataset contract (`WorkflowDataset` / `WorkflowMetadata`).
 *
 * Handles two input shapes:
 *  1. General Elsa Flowchart definitions (`root.type === "Elsa.Flowchart"`):
 *     one activity -> one node, one connection -> one edge with its outcome label.
 *     Dispatched sub-workflows stay a single node with `subWorkflowId` (never expanded).
 *  2. Declarative stage-list definitions carrying `tamma:catalogSpec` (or a literal
 *     `InitCatalogFlow.specJson`): one node per stage, gate, sub-flow call, and
 *     reachable terminal end, with every route the C# `CatalogFlowPolicy` engine
 *     follows emitted as an edge.
 *
 * Pure TypeScript with zero runtime dependencies and strictly erasable syntax so
 * both bundlers and Node's native TypeScript runner execute the exact same source.
 */

export type ElsaConversionErrorCode =
  | 'INVALID_JSON'
  | 'INVALID_WORKFLOW'
  | 'UNSUPPORTED_ROOT'
  | 'UNKNOWN_NODE_TYPE'
  | 'DANGLING_CONNECTION'
  | 'DUPLICATE_ID'
  | 'INVALID_CATALOG_SPEC'
  | 'UNCLEAR_ENGINE_BEHAVIOR'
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

const INIT_CATALOG_TYPE = 'Tamma.BrainCell.InitCatalogFlow';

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
  'Elsa.ForEach': {
    kind: 'decision',
    description: 'Iterates over a collection.',
    outcomes: ['Done'],
  },
  'Elsa.While': {
    kind: 'decision',
    description: 'Repeats while a condition holds.',
    outcomes: ['Done'],
  },
  'Elsa.For': {
    kind: 'decision',
    description: 'Counted loop.',
    outcomes: ['Done'],
  },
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

  // Tamma BrainCell catalog & coded flow activities (activity-catalog.json)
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

function dedupeEdges(edges: readonly WorkflowEdge[]): WorkflowEdge[] {
  const seen = new Set<string>();
  const out: WorkflowEdge[] = [];
  for (const edge of edges) {
    const key = `${edge.from}\u0000${edge.to}\u0000${edge.label ?? ''}`;
    if (!seen.has(key)) {
      seen.add(key);
      out.push(edge);
    }
  }
  return out;
}

function extractLiteralStringInput(raw: unknown): string | undefined {
  if (typeof raw === 'string' && raw.trim().length > 0) {
    return raw;
  }
  if (!isRecord(raw)) {
    return undefined;
  }
  const expr = raw.expression;
  if (isRecord(expr) && expr.type === 'Literal' && typeof expr.value === 'string' && expr.value.trim().length > 0) {
    return expr.value;
  }
  if (typeof raw.value === 'string' && raw.value.trim().length > 0) {
    return raw.value;
  }
  return undefined;
}

// ---------------------------------------------------------------------------
// Public entry points
// ---------------------------------------------------------------------------

/**
 * Convert a single Elsa workflow definition (JSON object or JSON string) into a
 * `@tamma/workflow-viewer` `WorkflowMetadata` graph.
 */
export function convertElsaWorkflow(
  input: unknown,
  options: ConvertElsaWorkflowOptions = {},
): WorkflowMetadata {
  const doc = parseDefinitionInput(input);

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

  const registry: Record<string, ElsaActivityTypeInfo> =
    options.activityTypes !== undefined
      ? { ...BUILTIN_ELSA_ACTIVITY_TYPES, ...options.activityTypes }
      : { ...BUILTIN_ELSA_ACTIVITY_TYPES };

  // Validate the outer Flowchart structure even for catalogSpec flows so broken
  // envelopes (unknown activity types, dangling connections) always fail loudly.
  const flowchart = parseFlowchart(definitionId, root, registry);

  const catalogSpec = extractCatalogSpec(definitionId, doc, flowchart.rawActivities);
  const graph =
    catalogSpec !== undefined
      ? convertCatalogSpec(definitionId, catalogSpec)
      : { nodes: flowchart.nodes, edges: flowchart.edges };

  const result: WorkflowMetadata = {
    id: definitionId,
    name,
    description,
    parsed: true,
    nodes: graph.nodes,
    edges: graph.edges,
  };
  if (options.sourceFile !== undefined) {
    result.sourceFile = options.sourceFile;
  }
  return result;
}

/**
 * Convert a collection of Elsa workflow definitions into a deterministic
 * `WorkflowDataset`, resolving `subWorkflowResolves` across all workflows.
 */
export function convertElsaDataset(
  inputs: ReadonlyArray<unknown>,
  options: ConvertElsaDatasetOptions = {},
): WorkflowDataset {
  const workflows: WorkflowMetadata[] = [];
  const seenIds = new Set<string>();

  for (const item of inputs) {
    let definition: unknown = item;
    let sourceFile: string | undefined;
    if (isWorkflowInputWrapper(item)) {
      definition = item.definition;
      sourceFile = item.sourceFile;
    }

    const wfOptions: ConvertElsaWorkflowOptions = {};
    if (sourceFile !== undefined) {
      (wfOptions as { sourceFile?: string }).sourceFile = sourceFile;
    }
    if (options.activityTypes !== undefined) {
      (wfOptions as { activityTypes?: Readonly<Record<string, ElsaActivityTypeInfo>> }).activityTypes =
        options.activityTypes;
    }

    const workflow = convertElsaWorkflow(definition, wfOptions);
    if (seenIds.has(workflow.id)) {
      throw new ElsaConversionError(
        'DUPLICATE_WORKFLOW_ID',
        `Duplicate workflow definitionId "${workflow.id}" in dataset.`,
        { workflowId: workflow.id },
      );
    }
    seenIds.add(workflow.id);
    workflows.push(workflow);
  }

  workflows.sort((a, b) => compareStrings(a.id, b.id));

  for (const workflow of workflows) {
    for (const node of workflow.nodes) {
      if (node.subWorkflowId !== undefined) {
        node.subWorkflowResolves = seenIds.has(node.subWorkflowId);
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

function isWorkflowInputWrapper(value: unknown): value is ElsaWorkflowInput {
  return (
    isRecord(value) &&
    Object.prototype.hasOwnProperty.call(value, 'definition') &&
    !Object.prototype.hasOwnProperty.call(value, 'definitionId') &&
    !Object.prototype.hasOwnProperty.call(value, 'root')
  );
}

function parseDefinitionInput(input: unknown): JsonRecord {
  let parsed: unknown = input;
  if (typeof input === 'string') {
    try {
      parsed = JSON.parse(input);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : String(err);
      throw new ElsaConversionError('INVALID_JSON', `Failed to parse workflow JSON: ${msg}`);
    }
  }
  if (!isRecord(parsed)) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      'Elsa workflow definition must be a JSON object.',
    );
  }
  return parsed;
}

// ---------------------------------------------------------------------------
// Input Type 1: Elsa Flowchart converter
// ---------------------------------------------------------------------------

interface ParsedFlowchart {
  rawActivities: JsonRecord[];
  nodes: WorkflowNode[];
  edges: WorkflowEdge[];
}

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

function parseFlowchart(
  workflowId: string,
  root: JsonRecord,
  registry: Readonly<Record<string, ElsaActivityTypeInfo>>,
): ParsedFlowchart {
  if (!Array.isArray(root.activities) || root.activities.length === 0) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      `Workflow "${workflowId}": Flowchart root must have a non-empty "activities" array.`,
      { workflowId },
    );
  }

  const rawConnections = root.connections ?? [];
  if (!Array.isArray(rawConnections)) {
    throw new ElsaConversionError(
      'INVALID_WORKFLOW',
      `Workflow "${workflowId}": Flowchart "connections" must be an array.`,
      { workflowId },
    );
  }

  const rawActivities: JsonRecord[] = [];
  const activityIds = new Set<string>();

  for (let i = 0; i < root.activities.length; i++) {
    const raw: unknown = root.activities[i];
    if (!isRecord(raw)) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${workflowId}": activity at index ${i} must be an object.`,
        { workflowId },
      );
    }
    const id = asNonEmptyString(raw.id);
    if (id === undefined) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${workflowId}": activity at index ${i} is missing a non-empty string "id".`,
        { workflowId },
      );
    }
    if (activityIds.has(id)) {
      throw new ElsaConversionError(
        'DUPLICATE_ID',
        `Workflow "${workflowId}": duplicate activity id "${id}".`,
        { workflowId, nodeId: id },
      );
    }
    const type = asNonEmptyString(raw.type);
    if (type === undefined) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${workflowId}": activity "${id}" is missing a non-empty string "type".`,
        { workflowId, nodeId: id },
      );
    }
    if (registry[type] === undefined) {
      throw new ElsaConversionError(
        'UNKNOWN_NODE_TYPE',
        `Workflow "${workflowId}": activity "${id}" has unknown node type "${type}".`,
        { workflowId, nodeId: id },
      );
    }
    activityIds.add(id);
    rawActivities.push(raw);
  }

  // Validate connections & collect outgoing ports / incoming counts.
  const edges: WorkflowEdge[] = [];
  const outgoingPorts = new Map<string, string[]>();
  const incomingCount = new Map<string, number>();

  for (let i = 0; i < rawConnections.length; i++) {
    const conn: unknown = rawConnections[i];
    if (!isRecord(conn) || !isRecord(conn.source) || !isRecord(conn.target)) {
      throw new ElsaConversionError(
        'INVALID_WORKFLOW',
        `Workflow "${workflowId}": connection at index ${i} must have "source" and "target" objects.`,
        { workflowId },
      );
    }
    const from = asNonEmptyString(conn.source.activity);
    const to = asNonEmptyString(conn.target.activity);
    if (from === undefined || to === undefined) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${workflowId}": connection at index ${i} is missing source or target activity id.`,
        { workflowId },
      );
    }
    if (!activityIds.has(from)) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${workflowId}": connection at index ${i} references unknown source activity "${from}".`,
        { workflowId, nodeId: from },
      );
    }
    if (!activityIds.has(to)) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${workflowId}": connection at index ${i} references unknown target activity "${to}".`,
        { workflowId, nodeId: to },
      );
    }

    const port = asNonEmptyString(conn.source.port);
    const edge: WorkflowEdge = port !== undefined ? { from, to, label: port } : { from, to };
    edges.push(edge);

    incomingCount.set(to, (incomingCount.get(to) ?? 0) + 1);
    if (port !== undefined) {
      const list = outgoingPorts.get(from) ?? [];
      if (!list.includes(port)) {
        list.push(port);
        outgoingPorts.set(from, list);
      }
    }
  }

  // Resolve start activity id.
  let startId: string | undefined;
  if (root.start !== undefined && root.start !== null) {
    const explicitStart = asNonEmptyString(root.start);
    if (explicitStart === undefined || !activityIds.has(explicitStart)) {
      const startDesc = typeof root.start === 'string' ? root.start : JSON.stringify(root.start);
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${workflowId}": Flowchart root.start references unknown activity "${startDesc}".`,
        { workflowId },
      );
    }
    startId = explicitStart;
  } else {
    for (const act of rawActivities) {
      const custom = isRecord(act.customProperties) ? act.customProperties : undefined;
      if (custom?.canStartWorkflow === true || custom?.isStart === true) {
        startId = act.id as string;
        break;
      }
    }
    if (startId === undefined) {
      const firstRoot = rawActivities.find((act) => (incomingCount.get(act.id as string) ?? 0) === 0);
      startId = ((firstRoot ?? rawActivities[0]) as JsonRecord).id as string;
    }
  }

  const nodes: WorkflowNode[] = rawActivities.map((act) => {
    const id = act.id as string;
    const type = act.type as string;
    const meta = registry[type] as ElsaActivityTypeInfo;
    const actMetadata = isRecord(act.metadata) ? act.metadata : undefined;
    const customProps = isRecord(act.customProperties) ? act.customProperties : undefined;

    const displayName =
      asNonEmptyString(actMetadata?.displayText) ??
      asNonEmptyString(act.name) ??
      id;
    const desc =
      asNonEmptyString(actMetadata?.description) ??
      meta.description ??
      '';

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

    const subWorkflowId = extractFlowchartSubWorkflowId(act, customProps, meta);
    if (subWorkflowId !== undefined) {
      node.subWorkflowId = subWorkflowId;
      node.kind = 'dispatch-subworkflow';
      if (!node.interactions.includes('Dispatches another workflow')) {
        node.interactions.push('Dispatches another workflow');
      }
    }

    return node;
  });

  return { rawActivities, nodes, edges };
}

function extractFlowchartSubWorkflowId(
  act: JsonRecord,
  customProps: JsonRecord | undefined,
  meta: ElsaActivityTypeInfo,
): string | undefined {
  if (meta.isSubWorkflowDispatch === true) {
    return (
      extractLiteralStringInput(act.workflowDefinitionId) ??
      extractLiteralStringInput(act.workflowId) ??
      asNonEmptyString(customProps?.['tamma:subWorkflowId'])
    );
  }
  return asNonEmptyString(customProps?.['tamma:subWorkflowId']);
}

// ---------------------------------------------------------------------------
// Input Type 2: tamma:catalogSpec extractor & converter
// ---------------------------------------------------------------------------

function extractCatalogSpec(
  workflowId: string,
  doc: JsonRecord,
  rawActivities: readonly JsonRecord[],
): JsonRecord | undefined {
  const hasCatalogActivity = rawActivities.some((act) =>
    CATALOG_ACTIVITY_TYPES.has(act.type as string),
  );
  const initActivities = rawActivities.filter((act) => act.type === INIT_CATALOG_TYPE);

  // Check for InitCatalogFlow.specJson override (mirrors CatalogFlowPolicy.EffectiveSpecOf).
  let initLiteralSpec: string | undefined;
  for (const init of initActivities) {
    for (const key of Object.keys(init)) {
      if (key.toLowerCase() !== 'specjson') {
        continue;
      }
      const rawInput = init[key];
      if (rawInput === null || rawInput === undefined) {
        continue;
      }
      if (
        !isRecord(rawInput) ||
        !isRecord(rawInput.expression) ||
        rawInput.expression.type !== 'Literal' ||
        typeof rawInput.expression.value !== 'string' ||
        rawInput.expression.value.trim().length === 0
      ) {
        throw new ElsaConversionError(
          'UNCLEAR_ENGINE_BEHAVIOR',
          `Workflow "${workflowId}": InitCatalogFlow.specJson must be a non-empty literal JSON string to convert statically.`,
          { workflowId, nodeId: init.id as string },
        );
      }
      initLiteralSpec = rawInput.expression.value;
    }
  }

  const customProps = isRecord(doc.customProperties) ? doc.customProperties : undefined;
  const rawPropSpec = customProps?.['tamma:catalogSpec'];

  const rawSpec: unknown = initLiteralSpec ?? rawPropSpec;
  if (rawSpec === undefined || rawSpec === null) {
    if (hasCatalogActivity) {
      throw new ElsaConversionError(
        'UNCLEAR_ENGINE_BEHAVIOR',
        `Workflow "${workflowId}": uses catalog flow activities but has no tamma:catalogSpec or literal InitCatalogFlow.specJson.`,
        { workflowId },
      );
    }
    return undefined;
  }

  let parsed: unknown = rawSpec;
  if (typeof rawSpec === 'string') {
    try {
      parsed = JSON.parse(rawSpec);
    } catch (err: unknown) {
      const msg = err instanceof Error ? err.message : String(err);
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}": tamma:catalogSpec JSON is invalid: ${msg}`,
        { workflowId },
      );
    }
  }

  if (!isRecord(parsed)) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}": tamma:catalogSpec must be a JSON object.`,
      { workflowId },
    );
  }
  return parsed;
}

// Known fields from CatalogFlowSpec & CatalogStageSpec (CatalogFlowPolicy*.cs).
const KNOWN_SPEC_FIELDS = new Set<string>([
  'workflow_id',
  'max_steps',
  'max_revise_rounds',
  'loops',
  'outcomes',
  'inputs',
  'hashes',
  'stages',
]);

const KNOWN_STAGE_FIELDS = new Set<string>([
  'stage_id',
  'title',
  'role',
  'skill',
  'kind',
  'allowed_tools',
  'read_only',
  'recommended_tier',
  'proof_kind',
  'human_approval_action',
  'human_approval_question',
  'questions_from',
  'on_revise_stage',
  'reads_stages',
  'on_fail',
  'only_on_fail',
  'result',
  'routes',
  'choices',
  'finally',
  'sub_flow',
  'for_each',
  'when',
  'output',
  'hash',
  'binds',
  'timeout',
  'seats',
  'pass',
  'max_retries',
  'brief',
  'prompt',
  'output_schema',
  'acceptance_checks',
  'action_key',
  'call',
  'after',
  'timeout_seconds',
]);

const KNOWN_STAGE_KINDS = new Set<string>(['work', 'review_vote', 'gate', 'bookkeeping']);

const REPLACED_ROUTED_STAGE_FIELDS = new Set<string>([
  'on_revise_stage',
  'on_pass',
  'on_revise',
  'on_exhausted',
  'on_denied',
  'on_depth_limit',
]);

const RESERVED_ROUTE_KEYS = new Set<string>([
  'pass',
  'revise',
  'failed',
  'blocked',
  'denied',
  'needs_approval',
  'timed_out',
  'depth_limit',
  'hash_changed',
]);

const CHILD_ENDINGS = ['completed', 'escalated', 'halted'] as const;

const MAX_ELSES = 3;

interface ParsedRoute {
  readonly kind: 'next' | 'goto' | 'end' | 'escalate' | 'halt' | 'ask' | 'retry';
  readonly target?: string;
  readonly nextFlow?: string;
  readonly loop?: string;
  readonly elseRoute?: ParsedRoute;
  readonly reset?: readonly string[];
  readonly askChoices?: Readonly<Record<string, ParsedRoute>>;
  readonly askNoTimeout?: boolean;
  readonly askOrchestrator?: boolean;
}

interface ParsedSubFlow {
  readonly workflowId: string;
  readonly version: string;
  readonly readsStages?: readonly string[];
}

interface ParsedCall {
  readonly type: string;
  readonly key?: string;
  readonly checks?: readonly string[];
  readonly params?: Readonly<JsonRecord>;
}

interface ParsedForEach {
  readonly fromStage: string;
  readonly mode: string;
}

interface ParsedStage {
  readonly index: number;
  readonly stageId: string;
  readonly title: string;
  readonly role: string;
  readonly kind: 'work' | 'review_vote' | 'gate' | 'bookkeeping';
  readonly onlyOnFail: boolean;
  readonly isFinally: boolean;
  readonly humanApprovalAction?: string;
  readonly hasTemplateQuestion: boolean;
  readonly hasTemplateBrief: boolean;
  readonly hasQuestionsFrom: boolean;
  readonly onReviseStage?: string;
  readonly onFailGoto?: string;
  readonly readsStages?: readonly string[];
  readonly result?: readonly string[];
  readonly choices?: Readonly<Record<string, string>>;
  readonly routes?: Readonly<Record<string, ParsedRoute>>;
  readonly subFlow?: ParsedSubFlow;
  readonly forEach?: ParsedForEach;
  readonly when?: readonly JsonRecord[];
  readonly output?: JsonRecord;
  readonly hash?: { readonly lock?: string; readonly match?: string };
  readonly binds?: string;
  readonly timeout?: string;
  readonly seats?: readonly string[];
  readonly pass?: string;
  readonly proofKind?: string;
  readonly actionKey?: string;
  readonly call?: ParsedCall;
  readonly after?: readonly ParsedCall[];
  readonly readOnly: boolean;
  readonly raw: JsonRecord;
}

interface ParsedCatalogSpec {
  readonly usesRoutes: boolean;
  readonly loops: Readonly<Record<string, { readonly max?: number | null }>>;
  readonly outcomes: Readonly<Record<string, 'complete' | 'escalate'>>;
  readonly inputs: Readonly<Record<string, unknown>>;
  readonly stages: readonly ParsedStage[];
  readonly indexById: ReadonlyMap<string, number>;
}

function convertCatalogSpec(
  workflowId: string,
  rawSpec: JsonRecord,
): { nodes: WorkflowNode[]; edges: WorkflowEdge[] } {
  const spec = parseAndValidateCatalogSpec(workflowId, rawSpec);

  // Track reachable terminal ends in deterministic discovery order.
  const endNodes = new Map<string, WorkflowNode>();
  const rawEdges: WorkflowEdge[] = [];

  const firstFinallyIdx = nextFinally(spec.stages, -1);
  const firstFinallyStage = firstFinallyIdx >= 0 ? spec.stages[firstFinallyIdx] : undefined;

  const ensureEndNode = (endKey: string, nextFlow?: string): string => {
    const endId = `end:${endKey}`;
    if (spec.indexById.has(endId)) {
      throw new ElsaConversionError(
        'DUPLICATE_ID',
        `Workflow "${workflowId}": stage_id "${endId}" collides with terminal node id.`,
        { workflowId, nodeId: endId },
      );
    }
    let existing = endNodes.get(endId);
    if (existing === undefined) {
      existing = buildEndNode(endId, endKey, spec);
      endNodes.set(endId, existing);
    }
    if (nextFlow !== undefined) {
      const hint = `Offers next flow: ${nextFlow}`;
      if (!existing.interactions.includes(hint)) {
        existing.interactions.push(hint);
      }
    }
    return endId;
  };

  const emitEndEdge = (from: string, endKey: string, label: string, nextFlow?: string): void => {
    const endId = ensureEndNode(endKey, nextFlow);
    if (firstFinallyStage !== undefined) {
      // Engine runs finally stages before closing to the pending end.
      rawEdges.push({ from, to: firstFinallyStage.stageId, label });
    } else {
      rawEdges.push({ from, to: endId, label });
    }
  };

  if (spec.usesRoutes) {
    buildRoutedEdges(workflowId, spec, rawEdges, emitEndEdge);
  } else {
    buildUnroutedEdges(spec, rawEdges, emitEndEdge);
  }

  // Sort reachable terminal end nodes into a canonical deterministic order:
  // completed -> other complete outcomes -> escalate outcomes -> escalate -> not_delivered -> halt.
  const orderedEndNodes = [...endNodes.values()].sort((a, b) =>
    compareEndIds(a.id, b.id, spec),
  );

  // Wire finally stages: each finally stage chains to the next, and the last closes
  // to every reachable terminal end.
  if (firstFinallyStage !== undefined) {
    let idx = firstFinallyIdx;
    while (idx >= 0) {
      const finStage = spec.stages[idx]!;
      const nextFin = nextFinally(spec.stages, idx);
      if (nextFin >= 0) {
        rawEdges.push({
          from: finStage.stageId,
          to: spec.stages[nextFin]!.stageId,
          label: 'next',
        });
      } else {
        for (const endNode of orderedEndNodes) {
          rawEdges.push({
            from: finStage.stageId,
            to: endNode.id,
            label: endNode.id.slice('end:'.length),
          });
        }
      }
      idx = nextFin;
    }
  }

  const edges = dedupeEdges(rawEdges);

  // Collect outgoing labels per node for `node.outcomes`.
  const outgoingLabels = new Map<string, string[]>();
  for (const edge of edges) {
    if (edge.label !== undefined && edge.label.length > 0) {
      const list = outgoingLabels.get(edge.from) ?? [];
      if (!list.includes(edge.label)) {
        list.push(edge.label);
        outgoingLabels.set(edge.from, list);
      }
    }
  }

  const startIndex = spec.usesRoutes ? nextNormal(spec.stages, -1) : 0;

  const stageNodes: WorkflowNode[] = spec.stages.map((stage) =>
    buildStageNode(workflowId, stage, stage.index === startIndex, outgoingLabels.get(stage.stageId) ?? []),
  );

  const nodes: WorkflowNode[] = [...stageNodes, ...orderedEndNodes];
  return { nodes, edges };
}

function endOrderRank(endKey: string, spec: ParsedCatalogSpec): number {
  if (endKey === 'completed') {
    return 0;
  }
  const declared = spec.outcomes[endKey];
  if (declared === 'complete') {
    return 1;
  }
  if (declared === 'escalate') {
    return 2;
  }
  if (endKey === 'escalate') {
    return 3;
  }
  if (endKey === 'not_delivered') {
    return 4;
  }
  if (endKey === 'halt') {
    return 5;
  }
  return 6;
}

function compareEndIds(aId: string, bId: string, spec: ParsedCatalogSpec): number {
  const aKey = aId.slice('end:'.length);
  const bKey = bId.slice('end:'.length);
  const rankDiff = endOrderRank(aKey, spec) - endOrderRank(bKey, spec);
  return rankDiff !== 0 ? rankDiff : compareStrings(aKey, bKey);
}

function parseAndValidateCatalogSpec(workflowId: string, rawSpec: JsonRecord): ParsedCatalogSpec {
  for (const key of Object.keys(rawSpec)) {
    if (!KNOWN_SPEC_FIELDS.has(key)) {
      throw new ElsaConversionError(
        'UNCLEAR_ENGINE_BEHAVIOR',
        `Workflow "${workflowId}": unknown catalogSpec field "${key}".`,
        { workflowId },
      );
    }
  }

  if (!Array.isArray(rawSpec.stages) || rawSpec.stages.length === 0) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}": catalogSpec must define at least one stage.`,
      { workflowId },
    );
  }

  // Parse loops
  const loops: Record<string, { readonly max?: number | null }> = {};
  if (rawSpec.loops !== undefined && rawSpec.loops !== null) {
    if (!isRecord(rawSpec.loops)) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}": catalogSpec.loops must be an object.`,
        { workflowId },
      );
    }
    for (const [loopName, loopVal] of Object.entries(rawSpec.loops)) {
      if (!isRecord(loopVal)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}": loop "${loopName}" must be an object.`,
          { workflowId },
        );
      }
      for (const lk of Object.keys(loopVal)) {
        if (lk !== 'max') {
          throw new ElsaConversionError(
            'UNCLEAR_ENGINE_BEHAVIOR',
            `Workflow "${workflowId}": loop "${loopName}" has unknown field "${lk}".`,
            { workflowId },
          );
        }
      }
      const maxVal = loopVal.max;
      if (maxVal !== undefined && maxVal !== null) {
        if (typeof maxVal !== 'number' || !Number.isInteger(maxVal) || maxVal < 1) {
          throw new ElsaConversionError(
            'INVALID_CATALOG_SPEC',
            `Workflow "${workflowId}": loop "${loopName}".max must be a positive integer.`,
            { workflowId },
          );
        }
        loops[loopName] = { max: maxVal };
      } else {
        loops[loopName] = { max: null };
      }
    }
  }

  // Parse outcomes
  const outcomes: Record<string, 'complete' | 'escalate'> = {};
  if (rawSpec.outcomes !== undefined && rawSpec.outcomes !== null) {
    if (!isRecord(rawSpec.outcomes)) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}": catalogSpec.outcomes must be an object.`,
        { workflowId },
      );
    }
    for (const [outcomeName, outcomeKind] of Object.entries(rawSpec.outcomes)) {
      if (outcomeKind !== 'complete' && outcomeKind !== 'escalate') {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}": outcome "${outcomeName}" must be "complete" or "escalate".`,
          { workflowId },
        );
      }
      outcomes[outcomeName] = outcomeKind;
    }
  }

  // Parse inputs
  const inputs: Record<string, unknown> = {};
  if (rawSpec.inputs !== undefined && rawSpec.inputs !== null) {
    if (!isRecord(rawSpec.inputs)) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}": catalogSpec.inputs must be an object.`,
        { workflowId },
      );
    }
    for (const [k, v] of Object.entries(rawSpec.inputs)) {
      inputs[k] = v;
    }
  }

  // Parse stages
  const stages: ParsedStage[] = [];
  const indexById = new Map<string, number>();

  for (let i = 0; i < rawSpec.stages.length; i++) {
    const rawStage: unknown = rawSpec.stages[i];
    if (!isRecord(rawStage)) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}": stage at index ${i} must be an object.`,
        { workflowId },
      );
    }

    const stageId = asNonEmptyString(rawStage.stage_id);
    if (stageId === undefined) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}": stage at index ${i} is missing a non-empty "stage_id".`,
        { workflowId },
      );
    }
    if (indexById.has(stageId)) {
      throw new ElsaConversionError(
        'DUPLICATE_ID',
        `Workflow "${workflowId}": duplicate stage_id "${stageId}".`,
        { workflowId, nodeId: stageId },
      );
    }

    for (const key of Object.keys(rawStage)) {
      if (!KNOWN_STAGE_FIELDS.has(key)) {
        throw new ElsaConversionError(
          'UNCLEAR_ENGINE_BEHAVIOR',
          `Workflow "${workflowId}", stage "${stageId}": unknown stage field "${key}".`,
          { workflowId, nodeId: stageId },
        );
      }
    }

    const title = asNonEmptyString(rawStage.title);
    if (title === undefined) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}": "title" is required.`,
        { workflowId, nodeId: stageId },
      );
    }

    const kind = asNonEmptyString(rawStage.kind);
    if (kind === undefined || !KNOWN_STAGE_KINDS.has(kind)) {
      throw new ElsaConversionError(
        'UNKNOWN_NODE_TYPE',
        `Workflow "${workflowId}", stage "${stageId}": unknown stage kind "${String(rawStage.kind)}".`,
        { workflowId, nodeId: stageId },
      );
    }

    const role = asNonEmptyString(rawStage.role) ?? 'unknown';

    let subFlow: ParsedSubFlow | undefined;
    if (rawStage.sub_flow !== undefined && rawStage.sub_flow !== null) {
      if (!isRecord(rawStage.sub_flow)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": sub_flow must be an object.`,
          { workflowId, nodeId: stageId },
        );
      }
      const subId = asNonEmptyString(rawStage.sub_flow.workflow_id);
      const subVer = asNonEmptyString(rawStage.sub_flow.version) ?? '';
      if (subId === undefined) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": sub_flow.workflow_id is required.`,
          { workflowId, nodeId: stageId },
        );
      }
      const subReads = parseStringArray(rawStage.sub_flow.reads_stages, workflowId, stageId, 'sub_flow.reads_stages');
      subFlow = subReads !== undefined
        ? { workflowId: subId, version: subVer, readsStages: subReads }
        : { workflowId: subId, version: subVer };
    }

    let onFailGoto: string | undefined;
    if (rawStage.on_fail !== undefined && rawStage.on_fail !== null) {
      if (!isRecord(rawStage.on_fail)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": on_fail must be an object.`,
          { workflowId, nodeId: stageId },
        );
      }
      for (const fk of Object.keys(rawStage.on_fail)) {
        if (fk !== 'goto') {
          throw new ElsaConversionError(
            'UNCLEAR_ENGINE_BEHAVIOR',
            `Workflow "${workflowId}", stage "${stageId}": on_fail has unknown field "${fk}".`,
            { workflowId, nodeId: stageId },
          );
        }
      }
      onFailGoto = asNonEmptyString(rawStage.on_fail.goto);
      if (onFailGoto === undefined) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": on_fail.goto must be a non-empty string.`,
          { workflowId, nodeId: stageId },
        );
      }
    }

    let routes: Record<string, ParsedRoute> | undefined;
    if (rawStage.routes !== undefined && rawStage.routes !== null) {
      if (!isRecord(rawStage.routes)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": routes must be an object.`,
          { workflowId, nodeId: stageId },
        );
      }
      routes = {};
      for (const [rKey, rVal] of Object.entries(rawStage.routes)) {
        routes[rKey] = parseRoute(workflowId, stageId, `routes.${rKey}`, rVal, 0);
      }
    }

    let choices: Record<string, string> | undefined;
    if (rawStage.choices !== undefined && rawStage.choices !== null) {
      if (!isRecord(rawStage.choices) || Object.keys(rawStage.choices).length === 0) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": choices must be a non-empty object.`,
          { workflowId, nodeId: stageId },
        );
      }
      choices = {};
      for (const [cKey, cVal] of Object.entries(rawStage.choices)) {
        if (typeof cVal !== 'string' || cVal.trim().length === 0) {
          throw new ElsaConversionError(
            'INVALID_CATALOG_SPEC',
            `Workflow "${workflowId}", stage "${stageId}": choice "${cKey}" label must be a non-empty string.`,
            { workflowId, nodeId: stageId },
          );
        }
        choices[cKey] = cVal;
      }
    }

    const result = parseStringArray(rawStage.result, workflowId, stageId, 'result');
    const readsStages = parseStringArray(rawStage.reads_stages, workflowId, stageId, 'reads_stages');
    const seats = parseStringArray(rawStage.seats, workflowId, stageId, 'seats');

    let forEach: ParsedForEach | undefined;
    if (rawStage.for_each !== undefined && rawStage.for_each !== null) {
      if (!isRecord(rawStage.for_each)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": for_each must be an object.`,
          { workflowId, nodeId: stageId },
        );
      }
      const fromStage = asNonEmptyString(rawStage.for_each.from_stage);
      if (fromStage === undefined) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": for_each.from_stage is required.`,
          { workflowId, nodeId: stageId },
        );
      }
      const mode = asNonEmptyString(rawStage.for_each.mode) ?? 'sequential';
      forEach = { fromStage, mode };
    }

    let when: JsonRecord[] | undefined;
    if (rawStage.when !== undefined && rawStage.when !== null) {
      if (!Array.isArray(rawStage.when) || rawStage.when.length === 0) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": when must be a non-empty array.`,
          { workflowId, nodeId: stageId },
        );
      }
      when = [];
      for (const clause of rawStage.when) {
        if (!isRecord(clause)) {
          throw new ElsaConversionError(
            'INVALID_CATALOG_SPEC',
            `Workflow "${workflowId}", stage "${stageId}": when clause must be an object.`,
            { workflowId, nodeId: stageId },
          );
        }
        when.push(clause);
      }
    }

    let hash: { readonly lock?: string; readonly match?: string } | undefined;
    if (rawStage.hash !== undefined && rawStage.hash !== null) {
      if (!isRecord(rawStage.hash)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": hash must be an object.`,
          { workflowId, nodeId: stageId },
        );
      }
      const lock = asNonEmptyString(rawStage.hash.lock);
      const match = asNonEmptyString(rawStage.hash.match);
      if ((lock === undefined) === (match === undefined)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": hash must specify either lock or match.`,
          { workflowId, nodeId: stageId },
        );
      }
      hash = lock !== undefined ? { lock } : { match: match! };
    }

    const call = parseCall(rawStage.call, workflowId, stageId, 'call');
    let after: ParsedCall[] | undefined;
    if (rawStage.after !== undefined && rawStage.after !== null) {
      if (!Array.isArray(rawStage.after) || rawStage.after.length === 0) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}": after must be a non-empty array.`,
          { workflowId, nodeId: stageId },
        );
      }
      after = rawStage.after.map((entry, idx) => {
        const parsedCall = parseCall(entry, workflowId, stageId, `after[${idx}]`);
        if (parsedCall === undefined) {
          throw new ElsaConversionError(
            'INVALID_CATALOG_SPEC',
            `Workflow "${workflowId}", stage "${stageId}": after[${idx}] must be a call object.`,
            { workflowId, nodeId: stageId },
          );
        }
        return parsedCall;
      });
    }

    const stageObj: ParsedStage = {
      index: i,
      stageId,
      title,
      role,
      kind: kind as ParsedStage['kind'],
      onlyOnFail: rawStage.only_on_fail === true,
      isFinally: rawStage.finally === true,
      hasTemplateQuestion: isRecord(rawStage.human_approval_question) && typeof rawStage.human_approval_question.fill === 'string',
      hasTemplateBrief: isRecord(rawStage.brief) && typeof rawStage.brief.fill === 'string',
      hasQuestionsFrom: rawStage.questions_from !== undefined && rawStage.questions_from !== null,
      readOnly: rawStage.read_only === true,
      raw: rawStage,
      ...(asNonEmptyString(rawStage.human_approval_action) !== undefined
        ? { humanApprovalAction: asNonEmptyString(rawStage.human_approval_action)! }
        : {}),
      ...(asNonEmptyString(rawStage.on_revise_stage) !== undefined
        ? { onReviseStage: asNonEmptyString(rawStage.on_revise_stage)! }
        : {}),
      ...(onFailGoto !== undefined ? { onFailGoto } : {}),
      ...(readsStages !== undefined ? { readsStages } : {}),
      ...(result !== undefined ? { result } : {}),
      ...(choices !== undefined ? { choices } : {}),
      ...(routes !== undefined ? { routes } : {}),
      ...(subFlow !== undefined ? { subFlow } : {}),
      ...(forEach !== undefined ? { forEach } : {}),
      ...(when !== undefined ? { when } : {}),
      ...(isRecord(rawStage.output) ? { output: rawStage.output } : {}),
      ...(hash !== undefined ? { hash } : {}),
      ...(asNonEmptyString(rawStage.binds) !== undefined ? { binds: asNonEmptyString(rawStage.binds)! } : {}),
      ...(asNonEmptyString(rawStage.timeout) !== undefined ? { timeout: asNonEmptyString(rawStage.timeout)! } : {}),
      ...(seats !== undefined ? { seats } : {}),
      ...(asNonEmptyString(rawStage.pass) !== undefined ? { pass: asNonEmptyString(rawStage.pass)! } : {}),
      ...(asNonEmptyString(rawStage.proof_kind) !== undefined
        ? { proofKind: asNonEmptyString(rawStage.proof_kind)! }
        : {}),
      ...(asNonEmptyString(rawStage.action_key) !== undefined
        ? { actionKey: asNonEmptyString(rawStage.action_key)! }
        : {}),
      ...(call !== undefined ? { call } : {}),
      ...(after !== undefined ? { after } : {}),
    };

    indexById.set(stageId, i);
    stages.push(stageObj);
  }

  // Exact match to CatalogFlowSpec.UsesRoutes (CatalogFlowPolicy.cs lines 295-301).
  const usesRoutes =
    (rawSpec.loops !== undefined && rawSpec.loops !== null) ||
    (rawSpec.outcomes !== undefined && rawSpec.outcomes !== null) ||
    (rawSpec.inputs !== undefined && rawSpec.inputs !== null) ||
    (rawSpec.hashes !== undefined && rawSpec.hashes !== null) ||
    stages.some(
      (s) =>
        s.routes !== undefined ||
        s.result !== undefined ||
        s.choices !== undefined ||
        s.isFinally ||
        s.when !== undefined ||
        s.output !== undefined ||
        s.hash !== undefined ||
        s.binds !== undefined ||
        s.timeout !== undefined ||
        s.call !== undefined ||
        s.after !== undefined ||
        s.hasTemplateBrief ||
        s.hasTemplateQuestion ||
        s.hasQuestionsFrom ||
        s.seats !== undefined ||
        s.pass !== undefined,
    );

  // Cross-stage validation (dangling references, forbidden combinations).
  const hasAnyOnFail = stages.some((s) => s.onFailGoto !== undefined);
  const hasAnyRoutesFailed = stages.some((s) => s.routes?.failed !== undefined);
  if (usesRoutes && hasAnyOnFail && hasAnyRoutesFailed) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}": a spec uses either on_fail or routes.failed, not both.`,
      { workflowId },
    );
  }

  if (usesRoutes && rawSpec.max_revise_rounds !== undefined && rawSpec.max_revise_rounds !== null) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}": max_revise_rounds cannot be used with routes; declare a loop instead.`,
      { workflowId },
    );
  }

  if (usesRoutes && nextNormal(stages, -1) < 0) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}": routed catalogSpec requires at least one normal stage.`,
      { workflowId },
    );
  }

  if (!usesRoutes && (stages[0]?.onlyOnFail === true || stages.every((s) => s.onlyOnFail))) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}": unrouted catalogSpec cannot start with an only_on_fail stage.`,
      { workflowId },
    );
  }

  for (const stage of stages) {
    if (usesRoutes) {
      for (const replaced of REPLACED_ROUTED_STAGE_FIELDS) {
        if (stage.raw[replaced] !== undefined && stage.raw[replaced] !== null) {
          throw new ElsaConversionError(
            'INVALID_CATALOG_SPEC',
            `Workflow "${workflowId}", stage "${stage.stageId}": "${replaced}" cannot be used with routes.`,
            { workflowId, nodeId: stage.stageId },
          );
        }
      }
    }

    if (stage.onReviseStage !== undefined && !indexById.has(stage.onReviseStage)) {
      throw new ElsaConversionError(
        'DANGLING_CONNECTION',
        `Workflow "${workflowId}", stage "${stage.stageId}": on_revise_stage "${stage.onReviseStage}" does not match any stage_id.`,
        { workflowId, nodeId: stage.stageId },
      );
    }

    if (stage.onFailGoto !== undefined) {
      const targetIdx = indexById.get(stage.onFailGoto);
      if (targetIdx === undefined) {
        throw new ElsaConversionError(
          'DANGLING_CONNECTION',
          `Workflow "${workflowId}", stage "${stage.stageId}": on_fail.goto "${stage.onFailGoto}" does not match any stage_id.`,
          { workflowId, nodeId: stage.stageId },
        );
      }
      if (stage.onlyOnFail) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stage.stageId}": an only_on_fail stage cannot have on_fail.`,
          { workflowId, nodeId: stage.stageId },
        );
      }
      if (targetIdx <= stage.index || !stages[targetIdx]!.onlyOnFail) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stage.stageId}": on_fail.goto "${stage.onFailGoto}" must name a later only_on_fail stage.`,
          { workflowId, nodeId: stage.stageId },
        );
      }
    }

    const reads = stage.subFlow?.readsStages ?? stage.readsStages;
    if (reads !== undefined) {
      for (const ref of reads) {
        if (!indexById.has(ref)) {
          throw new ElsaConversionError(
            'DANGLING_CONNECTION',
            `Workflow "${workflowId}", stage "${stage.stageId}": reads_stages references unknown stage "${ref}".`,
            { workflowId, nodeId: stage.stageId },
          );
        }
      }
    }

    if (stage.forEach !== undefined) {
      const fromIdx = indexById.get(stage.forEach.fromStage);
      if (fromIdx === undefined || fromIdx >= stage.index) {
        throw new ElsaConversionError(
          'DANGLING_CONNECTION',
          `Workflow "${workflowId}", stage "${stage.stageId}": for_each.from_stage "${stage.forEach.fromStage}" must reference an earlier stage.`,
          { workflowId, nodeId: stage.stageId },
        );
      }
    }

    if (stage.when !== undefined) {
      for (const clause of stage.when) {
        const inputRef = asNonEmptyString(clause.input);
        const stageRef = asNonEmptyString(clause.stage);
        if ((inputRef === undefined) === (stageRef === undefined)) {
          throw new ElsaConversionError(
            'INVALID_CATALOG_SPEC',
            `Workflow "${workflowId}", stage "${stage.stageId}": when clause must specify exactly one of "input" or "stage".`,
            { workflowId, nodeId: stage.stageId },
          );
        }
        if (inputRef !== undefined && !Object.prototype.hasOwnProperty.call(inputs, inputRef)) {
          throw new ElsaConversionError(
            'INVALID_CATALOG_SPEC',
            `Workflow "${workflowId}", stage "${stage.stageId}": when references undeclared input "${inputRef}".`,
            { workflowId, nodeId: stage.stageId },
          );
        }
        if (stageRef !== undefined && !indexById.has(stageRef)) {
          throw new ElsaConversionError(
            'DANGLING_CONNECTION',
            `Workflow "${workflowId}", stage "${stage.stageId}": when references unknown stage "${stageRef}".`,
            { workflowId, nodeId: stage.stageId },
          );
        }
      }
    }

    if (usesRoutes) {
      validateStageRoutes(workflowId, stage, stages, indexById, loops, outcomes);
    }
  }

  return { usesRoutes, loops, outcomes, inputs, stages, indexById };
}

function parseStringArray(
  raw: unknown,
  workflowId: string,
  stageId: string,
  field: string,
): string[] | undefined {
  if (raw === undefined || raw === null) {
    return undefined;
  }
  if (!Array.isArray(raw)) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}", stage "${stageId}": ${field} must be an array of strings.`,
      { workflowId, nodeId: stageId },
    );
  }
  const out: string[] = [];
  for (const item of raw) {
    if (typeof item !== 'string' || item.trim().length === 0) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}": ${field} entries must be non-empty strings.`,
        { workflowId, nodeId: stageId },
      );
    }
    out.push(item);
  }
  return out;
}

function parseCall(
  raw: unknown,
  workflowId: string,
  stageId: string,
  field: string,
): ParsedCall | undefined {
  if (raw === undefined || raw === null) {
    return undefined;
  }
  if (!isRecord(raw)) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}", stage "${stageId}": ${field} must be an object.`,
      { workflowId, nodeId: stageId },
    );
  }
  const type = asNonEmptyString(raw.type);
  if (type === undefined) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}", stage "${stageId}": ${field}.type is required.`,
      { workflowId, nodeId: stageId },
    );
  }
  const key = asNonEmptyString(raw.key);
  const checks = parseStringArray(raw.checks, workflowId, stageId, `${field}.checks`);
  const params = isRecord(raw.params) ? raw.params : undefined;
  return {
    type,
    ...(key !== undefined ? { key } : {}),
    ...(checks !== undefined ? { checks } : {}),
    ...(params !== undefined ? { params } : {}),
  };
}

function parseRoute(
  workflowId: string,
  stageId: string,
  path: string,
  raw: unknown,
  elseDepth: number,
): ParsedRoute {
  if (typeof raw === 'string') {
    switch (raw) {
      case 'next':
        return { kind: 'next' };
      case 'complete':
        return { kind: 'end', target: 'completed' };
      case 'escalate':
        return { kind: 'escalate' };
      case 'halt':
        return { kind: 'halt' };
      case 'ask':
        return { kind: 'ask' };
      case 'retry':
        return { kind: 'retry' };
      default:
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}", ${path}: unknown route word "${raw}".`,
          { workflowId, nodeId: stageId },
        );
    }
  }

  if (!isRecord(raw)) {
    throw new ElsaConversionError(
      'INVALID_CATALOG_SPEC',
      `Workflow "${workflowId}", stage "${stageId}", ${path}: route must be a string or an object.`,
      { workflowId, nodeId: stageId },
    );
  }

  const keys = Object.keys(raw);
  const assertOnly = (allowed: readonly string[]): void => {
    for (const k of keys) {
      if (!allowed.includes(k)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}", ${path}: unexpected route field "${k}".`,
          { workflowId, nodeId: stageId },
        );
      }
    }
  };

  if (Object.prototype.hasOwnProperty.call(raw, 'goto')) {
    assertOnly(['goto', 'loop', 'else', 'reset', 'accepts_open_findings']);
    const target = asNonEmptyString(raw.goto);
    if (target === undefined) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: goto must be a non-empty string.`,
        { workflowId, nodeId: stageId },
      );
    }
    const loop = raw.loop !== undefined ? asNonEmptyString(raw.loop) : undefined;
    if (raw.loop !== undefined && loop === undefined) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: loop must be a non-empty string.`,
        { workflowId, nodeId: stageId },
      );
    }
    let elseRoute: ParsedRoute | undefined;
    if (raw.else !== undefined) {
      if (loop === undefined) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}", ${path}: else requires a loop.`,
          { workflowId, nodeId: stageId },
        );
      }
      if (elseDepth >= MAX_ELSES) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}", ${path}: exceeds maximum else nesting (${MAX_ELSES}).`,
          { workflowId, nodeId: stageId },
        );
      }
      elseRoute = parseRoute(workflowId, stageId, `${path}.else`, raw.else, elseDepth + 1);
    }
    const reset = parseStringArray(raw.reset, workflowId, stageId, `${path}.reset`);
    if (reset !== undefined && reset.length === 0) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: reset must be a non-empty array of loop names.`,
        { workflowId, nodeId: stageId },
      );
    }
    if (raw.accepts_open_findings !== undefined && raw.accepts_open_findings !== true) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: accepts_open_findings must be true when set.`,
        { workflowId, nodeId: stageId },
      );
    }
    return {
      kind: 'goto',
      target,
      ...(loop !== undefined ? { loop } : {}),
      ...(elseRoute !== undefined ? { elseRoute } : {}),
      ...(reset !== undefined ? { reset } : {}),
    };
  }

  if (Object.prototype.hasOwnProperty.call(raw, 'end')) {
    assertOnly(['end', 'next_flow', 'accepts_open_findings']);
    const target = asNonEmptyString(raw.end);
    if (target === undefined) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: end must be a non-empty string.`,
        { workflowId, nodeId: stageId },
      );
    }
    const nextFlow = raw.next_flow !== undefined ? asNonEmptyString(raw.next_flow) : undefined;
    if (raw.next_flow !== undefined && nextFlow === undefined) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: next_flow must be a non-empty string.`,
        { workflowId, nodeId: stageId },
      );
    }
    if (raw.accepts_open_findings !== undefined && raw.accepts_open_findings !== true) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: accepts_open_findings must be true when set.`,
        { workflowId, nodeId: stageId },
      );
    }
    return {
      kind: 'end',
      target,
      ...(nextFlow !== undefined ? { nextFlow } : {}),
    };
  }

  if (Object.prototype.hasOwnProperty.call(raw, 'ask')) {
    assertOnly(['ask']);
    const askRaw = raw.ask;
    if (!isRecord(askRaw)) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: ask must be an object.`,
        { workflowId, nodeId: stageId },
      );
    }
    const allowedAskKeys = ['choices', 'reason', 'timeout', 'answers', 'questions_from'];
    for (const ak of Object.keys(askRaw)) {
      if (!allowedAskKeys.includes(ak)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}", ${path}.ask: unexpected field "${ak}".`,
          { workflowId, nodeId: stageId },
        );
      }
    }
    if (askRaw.timeout !== undefined && askRaw.timeout !== 'none') {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}.ask: timeout must be "none" when set.`,
        { workflowId, nodeId: stageId },
      );
    }
    if (askRaw.answers !== undefined && askRaw.answers !== 'orchestrator') {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}.ask: answers must be "orchestrator" when set.`,
        { workflowId, nodeId: stageId },
      );
    }
    let askChoices: Record<string, ParsedRoute> | undefined;
    if (askRaw.choices !== undefined) {
      if (!isRecord(askRaw.choices) || Object.keys(askRaw.choices).length === 0) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stageId}", ${path}.ask.choices must be a non-empty object.`,
          { workflowId, nodeId: stageId },
        );
      }
      askChoices = {};
      for (const [cId, cRoute] of Object.entries(askRaw.choices)) {
        askChoices[cId] = parseRoute(workflowId, stageId, `${path}.ask.choices.${cId}`, cRoute, 0);
      }
    }
    return {
      kind: 'ask',
      ...(askChoices !== undefined ? { askChoices } : {}),
      askNoTimeout: askRaw.timeout === 'none',
      askOrchestrator: askRaw.answers === 'orchestrator',
    };
  }

  if (Object.prototype.hasOwnProperty.call(raw, 'retry')) {
    assertOnly(['retry']);
    const retryRaw = raw.retry;
    if (
      !isRecord(retryRaw) ||
      Object.keys(retryRaw).length !== 1 ||
      retryRaw.attempts !== 1
    ) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stageId}", ${path}: retry object takes only { "attempts": 1 }.`,
        { workflowId, nodeId: stageId },
      );
    }
    return { kind: 'retry' };
  }

  throw new ElsaConversionError(
    'INVALID_CATALOG_SPEC',
    `Workflow "${workflowId}", stage "${stageId}", ${path}: route object must contain goto, end, ask, or retry.`,
    { workflowId, nodeId: stageId },
  );
}

function takesNothingToDo(stage: ParsedStage): boolean {
  return (
    stage.call !== undefined &&
    stage.call.type === 'git_action' &&
    stage.call.key === 'commit' &&
    stage.forEach === undefined &&
    !(stage.result?.includes('nothing_to_do') ?? false)
  );
}

function declaredKeysOf(stage: ParsedStage): string[] {
  if (stage.subFlow !== undefined && stage.forEach !== undefined) {
    return [...CHILD_ENDINGS];
  }
  if (stage.subFlow !== undefined) {
    const keys: string[] = [...CHILD_ENDINGS];
    for (const k of Object.keys(stage.routes ?? {})) {
      if (!RESERVED_ROUTE_KEYS.has(k) && !keys.includes(k)) {
        keys.push(k);
      }
    }
    return keys;
  }
  const keys: string[] = [];
  if (stage.result !== undefined) {
    keys.push(...stage.result);
  }
  if (stage.choices !== undefined) {
    keys.push(...Object.keys(stage.choices));
  }
  return keys;
}

function reservedKeysOf(stage: ParsedStage): Set<string> {
  const keys = new Set<string>(['failed']);
  if (stage.subFlow !== undefined) {
    keys.add('depth_limit');
    return keys;
  }
  if (stage.kind === 'gate') {
    if (stage.timeout !== 'none') {
      keys.add('timed_out');
    }
    if (stage.choices === undefined) {
      keys.add('pass');
      keys.add('denied');
    }
    return keys;
  }
  if (stage.result === undefined) {
    keys.add('pass');
  }
  keys.add('revise');
  keys.add('blocked');
  keys.add('denied');
  keys.add('needs_approval');
  if (stage.humanApprovalAction !== undefined) {
    keys.add('timed_out');
  }
  if (stage.hash?.match !== undefined) {
    keys.add('hash_changed');
  }
  if (takesNothingToDo(stage)) {
    keys.add('nothing_to_do');
  }
  return keys;
}

function validateStageRoutes(
  workflowId: string,
  stage: ParsedStage,
  stages: readonly ParsedStage[],
  indexById: ReadonlyMap<string, number>,
  loops: Readonly<Record<string, { readonly max?: number | null }>>,
  outcomes: Readonly<Record<string, 'complete' | 'escalate'>>,
): void {
  const routes = stage.routes ?? {};
  const declared = new Set<string>(declaredKeysOf(stage));
  const reserved = reservedKeysOf(stage);

  for (const key of declared) {
    if (routes[key] === undefined) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stage.stageId}": routes has no entry for declared key "${key}".`,
        { workflowId, nodeId: stage.stageId },
      );
    }
  }

  const validateRouteTree = (route: ParsedRoute, path: string): void => {
    if (stage.isFinally && route.kind !== 'next') {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stage.stageId}", ${path}: a finally stage may only route to "next".`,
        { workflowId, nodeId: stage.stageId },
      );
    }
    if (stage.onlyOnFail && route.kind !== 'next' && route.kind !== 'escalate' && route.kind !== 'halt') {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stage.stageId}", ${path}: an only_on_fail stage may only route to next, escalate, or halt.`,
        { workflowId, nodeId: stage.stageId },
      );
    }

    if (route.kind === 'goto') {
      const targetIdx = indexById.get(route.target!);
      if (targetIdx === undefined) {
        throw new ElsaConversionError(
          'DANGLING_CONNECTION',
          `Workflow "${workflowId}", stage "${stage.stageId}", ${path}: goto "${route.target}" does not match any stage_id.`,
          { workflowId, nodeId: stage.stageId },
        );
      }
      if (stages[targetIdx]!.isFinally) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stage.stageId}", ${path}: goto cannot target finally stage "${route.target}".`,
          { workflowId, nodeId: stage.stageId },
        );
      }
      if (route.loop !== undefined && !Object.prototype.hasOwnProperty.call(loops, route.loop)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stage.stageId}", ${path}: loop "${route.loop}" is not declared in catalogSpec.loops.`,
          { workflowId, nodeId: stage.stageId },
        );
      }
      if (route.reset !== undefined) {
        for (const rLoop of route.reset) {
          if (!Object.prototype.hasOwnProperty.call(loops, rLoop)) {
            throw new ElsaConversionError(
              'INVALID_CATALOG_SPEC',
              `Workflow "${workflowId}", stage "${stage.stageId}", ${path}: reset loop "${rLoop}" is not declared in catalogSpec.loops.`,
              { workflowId, nodeId: stage.stageId },
            );
          }
        }
      }
      if (route.elseRoute !== undefined) {
        validateRouteTree(route.elseRoute, `${path}.else`);
      }
    } else if (route.kind === 'end') {
      if (route.target !== 'completed' && !Object.prototype.hasOwnProperty.call(outcomes, route.target!)) {
        throw new ElsaConversionError(
          'INVALID_CATALOG_SPEC',
          `Workflow "${workflowId}", stage "${stage.stageId}", ${path}: end "${route.target}" is not declared in catalogSpec.outcomes.`,
          { workflowId, nodeId: stage.stageId },
        );
      }
    } else if (route.kind === 'ask' && route.askChoices !== undefined) {
      for (const [cId, cRoute] of Object.entries(route.askChoices)) {
        validateRouteTree(cRoute, `${path}.ask.choices.${cId}`);
      }
    }
  };

  for (const [key, route] of Object.entries(routes)) {
    if (!declared.has(key) && !reserved.has(key)) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stage.stageId}": routes.${key} is neither a declared result/choice nor a valid reserved key for this stage.`,
        { workflowId, nodeId: stage.stageId },
      );
    }
    validateRouteTree(route, `routes.${key}`);
  }
}

// ---------------------------------------------------------------------------
// Stage index helpers (mirror CatalogFlowPolicy.Routes.cs)
// ---------------------------------------------------------------------------

function nextNormal(stages: readonly ParsedStage[], from: number): number {
  for (let i = from + 1; i < stages.length; i++) {
    const s = stages[i]!;
    if (!s.onlyOnFail && !s.isFinally) {
      return i;
    }
  }
  return -1;
}

function nextFinally(stages: readonly ParsedStage[], from: number): number {
  for (let i = from + 1; i < stages.length; i++) {
    if (stages[i]!.isFinally) {
      return i;
    }
  }
  return -1;
}

function nextInUndo(stages: readonly ParsedStage[], from: number): number {
  for (let i = from + 1; i < stages.length; i++) {
    const s = stages[i]!;
    if (s.isFinally) {
      continue;
    }
    return s.onlyOnFail ? i : -1;
  }
  return -1;
}

function routeFor(stage: ParsedStage, key: string): ParsedRoute | undefined {
  const explicit = stage.routes?.[key];
  if (explicit !== undefined) {
    return explicit;
  }
  if (key === 'failed' && stage.onFailGoto !== undefined) {
    return { kind: 'goto', target: stage.onFailGoto };
  }
  return undefined;
}

function undoTargetOf(spec: ParsedCatalogSpec, stage: ParsedStage): string | undefined {
  const find = (route: ParsedRoute | undefined): string | undefined => {
    if (route === undefined) {
      return undefined;
    }
    if (route.kind === 'goto' && route.target !== undefined) {
      const idx = spec.indexById.get(route.target);
      if (idx !== undefined && spec.stages[idx]!.onlyOnFail) {
        return route.target;
      }
    }
    const fromElse = find(route.elseRoute);
    if (fromElse !== undefined) {
      return fromElse;
    }
    if (route.askChoices !== undefined) {
      for (const choice of Object.values(route.askChoices)) {
        const found = find(choice);
        if (found !== undefined) {
          return found;
        }
      }
    }
    return undefined;
  };
  return find(routeFor(stage, 'failed'));
}

// ---------------------------------------------------------------------------
// Edge builders for unrouted & routed catalog specs
// ---------------------------------------------------------------------------

type EmitEndFn = (from: string, endKey: string, label: string, nextFlow?: string) => void;

function buildUnroutedEdges(
  spec: ParsedCatalogSpec,
  edges: WorkflowEdge[],
  emitEnd: EmitEndFn,
): void {
  const { stages } = spec;

  for (const stage of stages) {
    // 1. Forward / pass transition
    if (stage.onlyOnFail) {
      const nextUndoIdx = nextInUndo(stages, stage.index);
      const passLabel = stage.kind === 'gate' ? 'approve' : 'pass';
      if (nextUndoIdx >= 0) {
        edges.push({ from: stage.stageId, to: stages[nextUndoIdx]!.stageId, label: passLabel });
      } else {
        emitEnd(stage.stageId, 'escalate', passLabel);
      }
      // Failure while undoing escalates (ReasonUndoFailed).
      if (stage.kind === 'gate') {
        emitEnd(stage.stageId, 'escalate', 'decline');
        if (stage.timeout !== 'none') {
          emitEnd(stage.stageId, 'escalate', 'timed_out');
        }
      } else {
        emitEnd(stage.stageId, 'escalate', 'failed');
      }
      continue;
    }

    const nextIdx = nextNormal(stages, stage.index);
    const passLabel =
      stage.kind === 'gate'
        ? 'approve'
        : stage.subFlow !== undefined
          ? 'completed'
          : 'pass';

    if (nextIdx >= 0) {
      edges.push({ from: stage.stageId, to: stages[nextIdx]!.stageId, label: passLabel });
    } else {
      emitEnd(stage.stageId, 'completed', passLabel);
    }

    // 2. Revise transition (on_revise_stage)
    if (stage.kind !== 'gate' && stage.onReviseStage !== undefined) {
      edges.push({ from: stage.stageId, to: stage.onReviseStage, label: 'revise' });
    }

    // 3. Failure / decline / timeout transitions
    if (stage.kind === 'gate') {
      if (stage.onFailGoto !== undefined) {
        edges.push({ from: stage.stageId, to: stage.onFailGoto, label: 'decline' });
        if (stage.timeout !== 'none') {
          edges.push({ from: stage.stageId, to: stage.onFailGoto, label: 'timed_out' });
        }
      } else {
        emitEnd(stage.stageId, 'not_delivered', 'decline');
        if (stage.timeout !== 'none') {
          emitEnd(stage.stageId, 'halt', 'timed_out');
        }
      }
    } else {
      if (stage.humanApprovalAction !== undefined) {
        emitEnd(stage.stageId, 'not_delivered', 'decline');
        if (stage.timeout !== 'none') {
          emitEnd(stage.stageId, 'halt', 'timed_out');
        }
      }
      if (stage.onFailGoto !== undefined) {
        edges.push({ from: stage.stageId, to: stage.onFailGoto, label: 'failed' });
      } else {
        emitEnd(stage.stageId, 'escalate', 'failed');
      }
    }
  }
}

function buildRoutedEdges(
  _workflowId: string,
  spec: ParsedCatalogSpec,
  edges: WorkflowEdge[],
  emitEnd: EmitEndFn,
): void {
  const { stages } = spec;

  const followRoute = (
    stage: ParsedStage,
    triggerKey: string,
    route: ParsedRoute,
    label: string,
    visitedFallbacks: Set<string>,
  ): void => {
    switch (route.kind) {
      case 'next': {
        const nextIdx = stage.onlyOnFail
          ? nextInUndo(stages, stage.index)
          : nextNormal(stages, stage.index);
        if (nextIdx >= 0) {
          edges.push({ from: stage.stageId, to: stages[nextIdx]!.stageId, label });
        } else {
          emitEnd(stage.stageId, stage.onlyOnFail ? 'escalate' : 'completed', label);
        }
        return;
      }

      case 'end': {
        emitEnd(stage.stageId, route.target!, label, route.nextFlow);
        return;
      }

      case 'escalate': {
        emitEnd(stage.stageId, 'escalate', label);
        return;
      }

      case 'halt': {
        emitEnd(stage.stageId, 'halt', label);
        return;
      }

      case 'retry': {
        edges.push({ from: stage.stageId, to: stage.stageId, label });
        return;
      }

      case 'goto': {
        edges.push({ from: stage.stageId, to: route.target!, label });
        if (route.elseRoute !== undefined) {
          followRoute(stage, triggerKey, route.elseRoute, `${label} (else)`, visitedFallbacks);
        } else if (route.loop !== undefined) {
          const loopDef = spec.loops[route.loop];
          const isBounded = loopDef !== undefined && loopDef.max !== null && loopDef.max !== undefined;
          if (isBounded) {
            // Mirror FollowGoto: bounded loop without else falls back to failed (or escalate if already failed).
            if (triggerKey === 'failed') {
              emitEnd(stage.stageId, 'escalate', `${label} (loop cap)`);
            } else {
              const fallbackKey = `${stage.stageId}:failed`;
              const failedRoute = routeFor(stage, 'failed');
              if (failedRoute !== undefined && !visitedFallbacks.has(fallbackKey)) {
                const nextVisited = new Set(visitedFallbacks);
                nextVisited.add(fallbackKey);
                followRoute(stage, 'failed', failedRoute, `${label} (loop cap)`, nextVisited);
              } else {
                emitEnd(stage.stageId, 'escalate', `${label} (loop cap)`);
              }
            }
          }
        }
        return;
      }

      case 'ask': {
        if (route.askChoices !== undefined) {
          for (const [choiceId, choiceRoute] of Object.entries(route.askChoices)) {
            followRoute(stage, triggerKey, choiceRoute, `${label}: ${choiceId}`, visitedFallbacks);
          }
        } else if (triggerKey === 'needs_approval') {
          edges.push({ from: stage.stageId, to: stage.stageId, label: `${label}: approve` });
          const deniedRoute = routeFor(stage, 'denied');
          if (deniedRoute !== undefined) {
            followRoute(stage, 'denied', deniedRoute, `${label}: deny`, visitedFallbacks);
          } else {
            emitEnd(stage.stageId, 'not_delivered', `${label}: deny`);
          }
        } else {
          edges.push({ from: stage.stageId, to: stage.stageId, label: `${label}: retry` });
          emitEnd(stage.stageId, 'escalate', `${label}: abort`);
        }

        // Unanswered ask with a deadline goes to stage undo if present, else halts.
        if (route.askNoTimeout !== true) {
          const undo = undoTargetOf(spec, stage);
          if (undo !== undefined) {
            edges.push({ from: stage.stageId, to: undo, label: `${label} (timed_out)` });
          } else {
            emitEnd(stage.stageId, 'halt', `${label} (timed_out)`);
          }
        }
        return;
      }
    }
  };

  for (const stage of stages) {
    if (stage.isFinally) {
      // Wired centrally after all reachable terminal ends are discovered.
      continue;
    }

    const explicitRoutes = stage.routes ?? {};

    // 1. Implicit pass route when stage relies on default pass -> next
    const needsImplicitPass =
      stage.subFlow === undefined &&
      stage.result === undefined &&
      stage.choices === undefined &&
      explicitRoutes.pass === undefined;

    if (needsImplicitPass) {
      followRoute(stage, 'pass', { kind: 'next' }, 'pass', new Set());
    }

    // 2. Conditional stage (`when`) skip path (CatalogFlowPolicy.When.cs Arrive)
    if (stage.when !== undefined && !stage.onlyOnFail) {
      const nextIdx = nextNormal(stages, stage.index);
      if (nextIdx >= 0) {
        edges.push({ from: stage.stageId, to: stages[nextIdx]!.stageId, label: 'skip' });
      } else {
        emitEnd(stage.stageId, 'completed', 'skip');
      }
    }

    // 3. All explicitly declared routes on the stage (preserving author key order)
    for (const [key, route] of Object.entries(explicitRoutes)) {
      followRoute(stage, key, route, key, new Set());
    }

    // 4. Implicit on_fail when routes.failed is not written
    if (explicitRoutes.failed === undefined && stage.onFailGoto !== undefined) {
      followRoute(stage, 'failed', { kind: 'goto', target: stage.onFailGoto }, 'failed', new Set());
    }

    // 5. Implicit gate / approval / undo fallbacks not explicitly listed in routes
    if (stage.onlyOnFail) {
      if (explicitRoutes.failed === undefined) {
        emitEnd(stage.stageId, 'escalate', 'failed');
      }
      continue;
    }

    if (stage.kind === 'gate' && stage.choices === undefined) {
      if (explicitRoutes.denied === undefined) {
        const failedRoute = routeFor(stage, 'failed');
        if (failedRoute !== undefined) {
          followRoute(stage, 'failed', failedRoute, 'denied', new Set());
        } else {
          emitEnd(stage.stageId, 'not_delivered', 'denied');
        }
      }
      if (stage.timeout !== 'none' && explicitRoutes.timed_out === undefined) {
        const failedRoute = routeFor(stage, 'failed');
        if (failedRoute !== undefined) {
          followRoute(stage, 'failed', failedRoute, 'timed_out', new Set());
        } else {
          emitEnd(stage.stageId, 'escalate', 'timed_out');
        }
      }
    } else if (stage.kind !== 'gate' && stage.humanApprovalAction !== undefined) {
      if (explicitRoutes.denied === undefined) {
        emitEnd(stage.stageId, 'not_delivered', 'denied');
      }
      if (stage.timeout !== 'none' && explicitRoutes.timed_out === undefined) {
        emitEnd(stage.stageId, 'halt', 'timed_out');
      }
    }
  }
}

// ---------------------------------------------------------------------------
// Node builders for catalogSpec stages & terminal ends
// ---------------------------------------------------------------------------

function buildStageNode(
  workflowId: string,
  stage: ParsedStage,
  isStart: boolean,
  outcomes: string[],
): WorkflowNode {
  let kind: WorkflowNodeKind;
  let className: string;
  let subWorkflowId: string | undefined;

  if (stage.subFlow !== undefined) {
    kind = 'dispatch-subworkflow';
    className = 'CatalogSubFlow';
    subWorkflowId = stage.subFlow.workflowId;
  } else if (stage.call?.type === 'tracker_action' && stage.call.key === 'local_flow.run') {
    const localFlowId = asNonEmptyString(stage.call.params?.flow);
    if (localFlowId === undefined) {
      throw new ElsaConversionError(
        'INVALID_CATALOG_SPEC',
        `Workflow "${workflowId}", stage "${stage.stageId}": local_flow.run requires string params.flow.`,
        { workflowId, nodeId: stage.stageId },
      );
    }
    kind = 'dispatch-subworkflow';
    className = 'CatalogLocalFlow';
    subWorkflowId = localFlowId;
  } else if (stage.kind === 'gate') {
    kind = 'gate';
    className = 'CatalogGate';
  } else if (stage.kind === 'review_vote') {
    kind = 'decision';
    className = 'CatalogReviewVote';
  } else if (stage.call?.key === 'forge.pr.checks.wait') {
    kind = 'wait/bookmark';
    className = 'CatalogWait';
  } else if (stage.kind === 'bookkeeping') {
    kind = 'activity';
    className = 'CatalogBookkeeping';
  } else {
    kind = 'activity';
    className = 'CatalogWork';
  }

  const interactions: string[] = [];
  if (subWorkflowId !== undefined) {
    interactions.push(`Dispatches sub-workflow: ${subWorkflowId}`);
  }
  if (stage.humanApprovalAction !== undefined) {
    interactions.push(`Requires human approval: ${stage.humanApprovalAction}`);
  }
  if (stage.call !== undefined) {
    const callDesc =
      stage.call.key !== undefined
        ? `${stage.call.type} (${stage.call.key})`
        : stage.call.checks !== undefined
          ? `${stage.call.type} (${stage.call.checks.join(', ')})`
          : stage.call.type;
    interactions.push(`Calls ${callDesc}`);
  }
  if (stage.after !== undefined) {
    for (const c of stage.after) {
      const cDesc =
        c.key !== undefined
          ? `${c.type} (${c.key})`
          : c.checks !== undefined
            ? `${c.type} (${c.checks.join(', ')})`
            : c.type;
      interactions.push(`After call: ${cDesc}`);
    }
  }
  if (stage.forEach !== undefined) {
    interactions.push(`Repeats per target from '${stage.forEach.fromStage}' (${stage.forEach.mode})`);
  }
  if (stage.onlyOnFail) {
    interactions.push('Undo stage (runs only after failure)');
  }
  if (stage.isFinally) {
    interactions.push('Cleanup stage (runs before every end)');
  }
  if (stage.when !== undefined) {
    interactions.push(
      `Conditional stage (${stage.when.length} ${stage.when.length === 1 ? 'condition' : 'conditions'})`,
    );
  }
  if (stage.hash !== undefined) {
    interactions.push(
      stage.hash.lock !== undefined
        ? `Locks hash '${stage.hash.lock}'`
        : `Matches hash '${stage.hash.match}'`,
    );
  }
  if (stage.binds !== undefined) {
    interactions.push(`Binds approval to hash '${stage.binds}'`);
  }

  const inputs: WorkflowPort[] = [];
  const reads = stage.subFlow?.readsStages ?? stage.readsStages;
  if (reads !== undefined) {
    for (const ref of reads) {
      inputs.push({ name: ref, type: 'stage-output', description: 'Reads output from stage' });
    }
  }

  const outputs: WorkflowPort[] = [];
  if (stage.output !== undefined) {
    if (isRecord(stage.output.report)) {
      for (const fieldName of Object.keys(stage.output.report).sort(compareStrings)) {
        const fieldDef = stage.output.report[fieldName];
        const fieldType = isRecord(fieldDef)
          ? Array.isArray(fieldDef.enum)
            ? `enum(${fieldDef.enum.map(String).join('|')})`
            : fieldDef.count === true
              ? 'count'
              : fieldDef.bool === true
                ? 'bool'
                : fieldDef.sha256 === true
                  ? 'sha256'
                  : 'report'
          : 'report';
        outputs.push({ name: fieldName, type: fieldType, description: 'Reported output field' });
      }
    }
  }

  const descParts: string[] = [];
  if (stage.subFlow !== undefined) {
    descParts.push(
      `Runs sub-workflow '${stage.subFlow.workflowId}'${stage.subFlow.version.length > 0 ? ` (${stage.subFlow.version})` : ''}`,
    );
  } else if (stage.kind === 'gate') {
    descParts.push(`Human gate (${stage.role})`);
  } else if (stage.kind === 'review_vote') {
    descParts.push(
      stage.seats !== undefined
        ? `Panel review (${stage.seats.length} seats, pass: ${stage.pass ?? 'majority'})`
        : `Review vote (${stage.role})`,
    );
  } else if (stage.kind === 'bookkeeping') {
    descParts.push(`Bookkeeping (${stage.role})`);
  } else {
    descParts.push(`Work stage (${stage.role})`);
  }
  if (stage.readOnly) {
    descParts.push('[read-only]');
  }
  if (stage.onlyOnFail) {
    descParts.push('[only on fail]');
  }
  if (stage.isFinally) {
    descParts.push('[finally]');
  }

  const node: WorkflowNode = {
    id: stage.stageId,
    name: stage.title,
    className,
    kind,
    description: descParts.join(' '),
    inputs,
    outputs,
    outcomes,
    interactions,
  };
  if (isStart) {
    node.isStart = true;
  }
  if (subWorkflowId !== undefined) {
    node.subWorkflowId = subWorkflowId;
  }
  return node;
}

function buildEndNode(endId: string, endKey: string, spec: ParsedCatalogSpec): WorkflowNode {
  let label: string;
  let description: string;

  if (endKey === 'completed') {
    label = 'Completed';
    description = 'Workflow completed normally.';
  } else if (endKey === 'escalate') {
    label = 'Escalated';
    description = 'Workflow escalated for human intervention.';
  } else if (endKey === 'halt') {
    label = 'Halted';
    description = 'Workflow halted.';
  } else if (endKey === 'not_delivered') {
    label = 'Not Delivered';
    description = 'Workflow ended without delivery (approval declined).';
  } else {
    const outcomeKind = spec.outcomes[endKey] ?? 'escalate';
    label = formatEndLabel(endKey);
    description = `Workflow ended with outcome '${endKey}' (${outcomeKind}).`;
  }

  return {
    id: endId,
    name: label,
    className: 'CatalogEnd',
    kind: 'terminal',
    description,
    inputs: [],
    outputs: [],
    outcomes: [],
    interactions: [],
  };
}

function formatEndLabel(key: string): string {
  return key
    .split(/[_-]+/)
    .filter((part) => part.length > 0)
    .map((part) => part.charAt(0).toUpperCase() + part.slice(1))
    .join(' ');
}
