import type {
  WorkflowDataset,
  WorkflowEdge,
  WorkflowMetadata,
  WorkflowNode,
  WorkflowNodeKind,
  WorkflowPort,
} from './types';

/**
 * Deterministic converter from Elsa 3 Flowchart workflow definitions
 * (`root.type === "Elsa.Flowchart"`) into the `@tamma/workflow-viewer`
 * dataset contract (`WorkflowDataset` / `WorkflowMetadata`).
 *
 *  - One activity -> one node; one connection -> one edge with its outcome label.
 *  - Connections support both Elsa 3.11.3 formats (nested `{ source: { activity, port } }`
 *    and flat `{ source, target, sourcePort, targetPort }`, plus OData `$values` and
 *    single-object wrappers), matching `FlowchartJsonConverter.cs`.
 *  - Start step selection matches `Flowchart.Counters.cs` (`root.start` -> `Elsa.Start` ->
 *    `canStartWorkflow` -> first node with no inbound connections -> first activity).
 *  - Nested container activities (activities with their own `activities`, `body`, `then`/`else`,
 *    `branches`, `cases[].activity`, `default`, `child`/`children`/`root`) are refused with
 *    `UNSUPPORTED_NESTED_CONTAINER` rather than silently losing their children.
 *  - Dispatched sub-workflows (`Elsa.DispatchWorkflow`, `Elsa.ExecuteWorkflow`,
 *    `Elsa.RunWorkflow`) stay one node with `subWorkflowId`. Version resolution supports
 *    Tamma semver ranges (`x.y.z`, `^`, `~`) and Elsa `VersionOptions` (`published`, `latest`,
 *    `LatestOrPublished`, `LatestAndPublished`, `Draft`, integer version), defaulting to
 *    `published` when no selector is specified (never guessing if loaded files omit
 *    `isPublished`).
 *  - Outcomes come strictly from the connections in the file, never from the
 *    activity type registry.
 *  - Engine control-loop definitions (BrainCell loops, with or without
 *    `tamma:catalogSpec`) convert purely from what their own Flowchart JSON shows
 *    and carry `note = CODED_FLOW_DESCRIPTION`.
 *  - Error messages are always single-line with control characters escaped, each
 *    field capped at 120 characters, and never echo activity types, port names,
 *    labels, or raw JSON snippets.
 *
 * Pure TypeScript with zero runtime dependencies and strictly erasable syntax so
 * both bundlers and Node's native TypeScript runner execute the exact same source.
 */

export const CODED_FLOW_DESCRIPTION =
  'Engine control loop: the business steps are decided in engine code.';

export type ElsaConversionErrorCode =
  | 'INVALID_JSON'
  | 'INVALID_WORKFLOW'
  | 'MISSING_DEFINITION_ID'
  | 'EMPTY_FLOWCHART'
  | 'UNSUPPORTED_ROOT'
  | 'UNSUPPORTED_NESTED_CONTAINER'
  | 'UNKNOWN_NODE_TYPE'
  | 'DANGLING_CONNECTION'
  | 'DUPLICATE_ID'
  | 'DUPLICATE_WORKFLOW_ID'
  | 'MIXED_VERSIONED_WORKFLOW';

const MAX_ERROR_FIELD_LENGTH = 120;
const VALID_ID_RE = /^[A-Za-z0-9][A-Za-z0-9._:-]{0,119}$/;
const SEMVER_RE = /^(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})$/;
const NAMESPACED_ACTIVITY_TYPE_RE = /^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)+$/;

/**
 * Escape all control characters (C0, DEL, C1 U+0080-U+009F) and Unicode line
 * separators (U+2028, U+2029) so an error field is strictly single-line, and
 * cap the result at 120 characters.
 */
export function sanitizeErrorField(value: string, maxLength = MAX_ERROR_FIELD_LENGTH): string {
  let out = '';
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    let piece: string;
    if (code === 0x0a) {
      piece = '\\n';
    } else if (code === 0x0d) {
      piece = '\\r';
    } else if (code === 0x09) {
      piece = '\\t';
    } else if (code < 0x20 || (code >= 0x7f && code <= 0x9f)) {
      piece = `\\x${code.toString(16).padStart(2, '0')}`;
    } else if (code === 0x2028 || code === 0x2029) {
      piece = `\\u${code.toString(16).padStart(4, '0')}`;
    } else {
      piece = value.charAt(i);
    }
    if (out.length + piece.length > maxLength) {
      break;
    }
    out += piece;
  }
  return out;
}

function asValidId(value: unknown): string | undefined {
  return typeof value === 'string' && VALID_ID_RE.test(value) ? value : undefined;
}

function asValidVersion(value: unknown): string | undefined {
  return typeof value === 'string' && SEMVER_RE.test(value) ? value : undefined;
}

export interface ElsaConversionErrorContext {
  readonly sourceFile?: string | undefined;
  readonly workflowId?: string | undefined;
  readonly version?: string | undefined;
  readonly nodeId?: string | undefined;
}

function formatSafeErrorMessage(
  code: ElsaConversionErrorCode,
  context?: ElsaConversionErrorContext,
): string {
  const parts: string[] = [];
  if (context?.sourceFile !== undefined && context.sourceFile.length > 0) {
    parts.push(`file=${sanitizeErrorField(context.sourceFile)}`);
  }
  const safeFlowId = asValidId(context?.workflowId);
  if (safeFlowId !== undefined) {
    parts.push(`flow=${sanitizeErrorField(safeFlowId)}`);
  }
  const safeVersion = asValidVersion(context?.version);
  if (safeVersion !== undefined) {
    parts.push(`version=${sanitizeErrorField(safeVersion)}`);
  }
  const safeNodeId = asValidId(context?.nodeId);
  if (safeNodeId !== undefined) {
    parts.push(`step=${sanitizeErrorField(safeNodeId)}`);
  }
  return parts.length > 0 ? `${parts.join(' ')}: ${code}` : code;
}

export class ElsaConversionError extends Error {
  readonly code: ElsaConversionErrorCode;
  readonly sourceFile?: string;
  readonly workflowId?: string;
  readonly version?: string;
  readonly nodeId?: string;

  constructor(code: ElsaConversionErrorCode, context?: ElsaConversionErrorContext) {
    const safeSourceFile =
      context?.sourceFile !== undefined && context.sourceFile.length > 0
        ? sanitizeErrorField(context.sourceFile)
        : undefined;
    const safeFlowId = asValidId(context?.workflowId);
    const safeVersion = asValidVersion(context?.version);
    const safeNodeId = asValidId(context?.nodeId);

    super(
      formatSafeErrorMessage(code, {
        sourceFile: safeSourceFile,
        workflowId: safeFlowId,
        version: safeVersion,
        nodeId: safeNodeId,
      }),
    );
    this.name = 'ElsaConversionError';
    this.code = code;
    if (safeSourceFile !== undefined) {
      this.sourceFile = safeSourceFile;
    }
    if (safeFlowId !== undefined) {
      this.workflowId = safeFlowId;
    }
    if (safeVersion !== undefined) {
      this.version = safeVersion;
    }
    if (safeNodeId !== undefined) {
      this.nodeId = safeNodeId;
    }
  }
}

export interface ElsaActivityTypeInfo {
  readonly kind: WorkflowNodeKind;
  readonly description?: string;
  readonly interactions?: readonly string[];
  readonly isSubWorkflowDispatch?: boolean;
}

export interface ConvertElsaWorkflowOptions {
  /** Optional source file name attached to `WorkflowMetadata.sourceFile` and error context. */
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

/**
 * Authoritative registry of known Elsa 3 built-in primitives and Tamma BrainCell
 * activities. Any activity type absent from this map (and `options.activityTypes`)
 * is an error. Outcomes are NEVER read from this registry — they come strictly
 * from the connections in the workflow file.
 */
export const BUILTIN_ELSA_ACTIVITY_TYPES: Readonly<Record<string, ElsaActivityTypeInfo>> = {
  // Standard Elsa 3 primitives
  'Elsa.Start': { kind: 'activity', description: 'Marks the starting point of a flowchart.' },
  'Elsa.Finish': { kind: 'terminal', description: 'Completes the workflow.' },
  'Elsa.End': { kind: 'terminal', description: 'Ends the workflow.' },
  'Elsa.Complete': { kind: 'terminal', description: 'Completes the workflow.' },
  'Elsa.Fault': { kind: 'terminal', description: 'Faults the workflow.' },
  'Elsa.Flowchart': { kind: 'activity', description: 'Nested flowchart container.' },
  'Elsa.FlowNode': { kind: 'activity', description: 'Flowchart node wrapping a body activity.' },
  'Elsa.Sequence': { kind: 'activity', description: 'Runs child activities in sequence.' },
  'Elsa.Parallel': { kind: 'activity', description: 'Runs child activities in parallel.' },
  'Elsa.ParallelForEach': { kind: 'decision', description: 'Iterates over a collection in parallel.' },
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
    description: 'Boolean branch — routes based on a condition.',
  },
  'Elsa.If': {
    kind: 'decision',
    description: 'Conditional branch.',
  },
  'Elsa.FlowSwitch': {
    kind: 'decision',
    description: 'Multi-way branch — routes to one of several named outcomes.',
  },
  'Elsa.Switch': {
    kind: 'decision',
    description: 'Multi-way branch — routes to one of several named outcomes.',
  },
  'Elsa.ForEach': { kind: 'decision', description: 'Iterates over a collection.' },
  'Elsa.While': { kind: 'decision', description: 'Repeats while a condition holds.' },
  'Elsa.For': { kind: 'decision', description: 'Counted loop.' },
  'Elsa.FlowJoin': { kind: 'decision', description: 'Joins incoming branches.' },
  'Elsa.Fork': { kind: 'decision', description: 'Splits execution into parallel branches.' },
  'Elsa.Join': { kind: 'decision', description: 'Joins parallel branches.' },
  'Elsa.DispatchWorkflow': {
    kind: 'dispatch-subworkflow',
    description: 'Dispatches a sub-workflow (Elsa.DispatchWorkflow).',
    interactions: ['Dispatches another workflow'],
    isSubWorkflowDispatch: true,
  },
  'Elsa.ExecuteWorkflow': {
    kind: 'dispatch-subworkflow',
    description: 'Executes a sub-workflow (Elsa.ExecuteWorkflow).',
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

  // Tamma BrainCell activities
  'Tamma.BrainCell.InitCatalogFlow': {
    kind: 'activity',
    description: 'Initialize catalog flow state and record run.started.',
  },
  'Tamma.BrainCell.PrepareCatalogStep': {
    kind: 'decision',
    description: 'Resolve the next catalog flow step, human gate, or terminal state.',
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
    interactions: ['Waits on a bookmark (client step receipt)'],
  },
  'Tamma.BrainCell.WaitForHumanResponseActivity': {
    kind: 'gate',
    description: 'Suspends waiting for a human approval or decision.',
    interactions: ['Waits on a bookmark (human response)'],
  },
  'Tamma.BrainCell.DesktopCodingInitActivity': {
    kind: 'activity',
    description: 'Initialize the Desktop coding state from the task and record run.started.',
  },
  'Tamma.BrainCell.DesktopCodingPrepareStepActivity': {
    kind: 'decision',
    description: 'Resolve the next coding step, debug hand-off, pending wait, or terminal state.',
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

function parseJsonObject(input: unknown, sourceFile?: string): JsonRecord {
  let parsed: unknown = input;
  if (typeof input === 'string') {
    try {
      parsed = JSON.parse(input);
    } catch {
      // Never forward JSON.parse's message: V8 quotes snippets of the raw input.
      throw new ElsaConversionError('INVALID_JSON', { sourceFile });
    }
  }
  if (!isRecord(parsed)) {
    throw new ElsaConversionError('INVALID_WORKFLOW', { sourceFile });
  }
  return parsed;
}

const SKIP_ACTIVITY_WALK_PROPS = new Set<string>([
  'id',
  'nodeId',
  'name',
  'type',
  'version',
  'customProperties',
  'metadata',
  'variables',
  'variable',
  'Variable',
  'runAsynchronously',
  'canStartWorkflow',
  'source',
  'line',
]);

function isTypedInputWrapper(value: JsonRecord): boolean {
  return (
    typeof value.typeName === 'string' &&
    (isRecord(value.expression) || isRecord(value.memoryReference))
  );
}

/**
 * Returns true when `value` is a nested step: an object whose string `type` is
 * a namespaced activity type name (contains a dot, e.g. `Elsa.WriteLine` or
 * `Elsa.NotFoundActivity`) or is present in the converter's activity registry.
 * Does NOT require `id` (Elsa generates missing ids in `IdentityGraphService.cs`)
 * and does NOT skip objects solely for having `expression` or `memoryReference`.
 */
function isNestedStepObject(
  value: JsonRecord,
  registry: Readonly<Record<string, ElsaActivityTypeInfo>>,
): boolean {
  const type = value.type;
  if (typeof type !== 'string') {
    return false;
  }
  return registry[type] !== undefined || NAMESPACED_ACTIVITY_TYPE_RE.test(type);
}

function containsNestedActivity(
  value: unknown,
  registry: Readonly<Record<string, ElsaActivityTypeInfo>>,
): boolean {
  if (Array.isArray(value)) {
    return value.some((item) => containsNestedActivity(item, registry));
  }
  if (!isRecord(value)) {
    return false;
  }
  // Check step shape BEFORE any input-wrapper check so a child activity that
  // itself carries `expression` or `memoryReference` is never skipped.
  if (isNestedStepObject(value, registry)) {
    return true;
  }
  // Do not walk into literal payloads inside Elsa `{ typeName, expression }` wrappers.
  if (isTypedInputWrapper(value)) {
    return false;
  }
  for (const child of Object.values(value)) {
    if (containsNestedActivity(child, registry)) {
      return true;
    }
  }
  return false;
}

/**
 * General deep-walk check: detects any nested step object on an activity's
 * properties at any depth regardless of property name, while skipping step
 * metadata, `customProperties`, and Elsa variable properties (`variables`, `variable`).
 */
function hasNestedContainer(
  act: JsonRecord,
  registry: Readonly<Record<string, ElsaActivityTypeInfo>>,
): boolean {
  for (const [key, val] of Object.entries(act)) {
    if (SKIP_ACTIVITY_WALK_PROPS.has(key)) {
      continue;
    }
    if (containsNestedActivity(val, registry)) {
      return true;
    }
  }
  return false;
}

interface NormalizedConnection {
  readonly from: string;
  readonly to: string;
  readonly port: string | undefined;
  readonly targetPort: string | undefined;
}

function asOptionalPort(value: unknown): string | undefined {
  // Preserve exact string (including "") distinct from missing/null (undefined),
  // matching C# `x.Source.Port == y.Source.Port` in ConnectionComparer.cs:24.
  return typeof value === 'string' ? value : undefined;
}

function connectionDedupKey(conn: NormalizedConnection): string {
  const encodePort = (p: string | undefined): string => (p === undefined ? '\u0001' : `\u0002${p}`);
  return `${conn.from}\u0000${conn.to}\u0000${encodePort(conn.port)}\u0000${encodePort(conn.targetPort)}`;
}

/**
 * Normalise `root.connections` (and `root.customProperties.notFoundConnections`)
 * matching Elsa 3.11.3 `FlowchartJsonConverter.cs`:
 *  - undefined / null -> empty
 *  - `{ "$values": [...] }` OData wrapper -> unwrap
 *  - `{ "source": ... }` single-object form -> wrap as 1-element array
 *  - Flat connection: `{ source: "A", target: "B", sourcePort?: "Done", targetPort?: "In" }`
 *  - Nested connection: `{ source: { activity: "A", port?: "Done" }, target: { activity: "B", port?: "In" } }`
 *  - Supports camelCase and PascalCase keys (matching `ConnectionJsonConverter.cs`).
 */
function normalizeRawConnections(
  rawConnections: unknown,
  errCtx: (nodeId?: string) => ElsaConversionErrorContext,
  allowIncomplete = false,
): NormalizedConnection[] {
  if (rawConnections === undefined || rawConnections === null) {
    return [];
  }

  let items: unknown[];
  if (Array.isArray(rawConnections)) {
    items = rawConnections;
  } else if (isRecord(rawConnections) && Array.isArray(rawConnections.$values)) {
    items = rawConnections.$values;
  } else if (
    isRecord(rawConnections) &&
    (Object.prototype.hasOwnProperty.call(rawConnections, 'source') ||
      Object.prototype.hasOwnProperty.call(rawConnections, 'Source'))
  ) {
    items = [rawConnections];
  } else {
    if (allowIncomplete) {
      return [];
    }
    throw new ElsaConversionError('INVALID_WORKFLOW', errCtx());
  }

  const out: NormalizedConnection[] = [];
  for (const conn of items) {
    if (!isRecord(conn)) {
      if (allowIncomplete) {
        continue;
      }
      throw new ElsaConversionError('INVALID_WORKFLOW', errCtx());
    }
    const rawSource = conn.source ?? conn.Source;
    const rawTarget = conn.target ?? conn.Target;

    if (typeof rawSource === 'string' && typeof rawTarget === 'string') {
      const from = asNonEmptyString(rawSource);
      const to = asNonEmptyString(rawTarget);
      if (from === undefined || to === undefined) {
        if (allowIncomplete) {
          continue;
        }
        throw new ElsaConversionError('DANGLING_CONNECTION', errCtx());
      }
      const port = asOptionalPort(conn.sourcePort ?? conn.SourcePort);
      const targetPort = asOptionalPort(conn.targetPort ?? conn.TargetPort);
      out.push({ from, to, port, targetPort });
    } else if (isRecord(rawSource) && isRecord(rawTarget)) {
      const from = asNonEmptyString(rawSource.activity ?? rawSource.Activity);
      const to = asNonEmptyString(rawTarget.activity ?? rawTarget.Activity);
      if (from === undefined || to === undefined) {
        if (allowIncomplete) {
          continue;
        }
        throw new ElsaConversionError('DANGLING_CONNECTION', errCtx());
      }
      const port = asOptionalPort(rawSource.port ?? rawSource.Port);
      const targetPort = asOptionalPort(rawTarget.port ?? rawTarget.Port);
      out.push({ from, to, port, targetPort });
    } else {
      if (allowIncomplete) {
        continue;
      }
      throw new ElsaConversionError('INVALID_WORKFLOW', errCtx());
    }
  }
  return out;
}

/**
 * Reads `canStartWorkflow` with Elsa's exact precedence (`ActivityConstructorContext.cs:233-255`):
 *  1. `customProperties.canStartWorkflow`
 *  2. top-level `canStartWorkflow`
 *  3. `customProperties.CanStartWorkflow`
 */
function getCanStartWorkflow(act: JsonRecord): boolean {
  const actCustom = isRecord(act.customProperties) ? act.customProperties : undefined;
  if (typeof actCustom?.canStartWorkflow === 'boolean') {
    return actCustom.canStartWorkflow;
  }
  if (typeof act.canStartWorkflow === 'boolean') {
    return act.canStartWorkflow;
  }
  if (typeof actCustom?.CanStartWorkflow === 'boolean') {
    return actCustom.CanStartWorkflow;
  }
  return false;
}

// ---------------------------------------------------------------------------
// Public entry points
// ---------------------------------------------------------------------------

interface ParsedWorkflowMeta {
  readonly workflow: WorkflowMetadata;
  readonly isPublished: boolean | undefined;
}

/**
 * Convert a single Elsa Flowchart workflow definition JSON into
 * `@tamma/workflow-viewer`'s `WorkflowMetadata`.
 */
export function convertElsaWorkflow(
  input: unknown,
  options: ConvertElsaWorkflowOptions = {},
): WorkflowMetadata {
  const doc = parseJsonObject(input, options.sourceFile);
  return convertElsaFlowchartInternal(doc, options).workflow;
}

interface LoadedVersionEntry {
  readonly version: string | undefined;
  readonly isPublished: boolean | undefined;
  readonly datasetId: string;
}

function resolveVersionSelector(
  entries: readonly LoadedVersionEntry[],
  selector: string,
): LoadedVersionEntry | undefined {
  const trimmed = selector.trim();
  if (trimmed.length === 0) {
    return undefined;
  }

  if (trimmed.toLowerCase() === 'published') {
    const published = entries.filter((e) => e.isPublished === true);
    return published.length > 0 ? published[published.length - 1] : undefined;
  }

  // Semver exact or ^/~ range: iterate highest to lowest.
  for (let i = entries.length - 1; i >= 0; i--) {
    const entry = entries[i]!;
    if (entry.version !== undefined && matchesSemVerRange(entry.version, trimmed)) {
      return entry;
    }
  }
  return undefined;
}

/**
 * Convert a collection of Elsa Flowchart workflow definitions into a
 * deterministic `WorkflowDataset`.
 *
 * Multiple versions of the same `flowId` load together:
 *  - Duplicate `(flowId, version)` (or duplicate unversioned id) is an error.
 *  - Mixing unversioned and versioned files of the same `flowId` is refused with
 *    `MIXED_VERSIONED_WORKFLOW` so dataset ids can never collide.
 *  - The highest semver version of each `flowId` keeps `id = flowId`.
 *  - Older versions receive `id = "<flowId>@<version>"`.
 *  - Workflows are sorted deterministically by `(flowId, semver ascending)`.
 *  - Sub-workflow calls resolve by Elsa `VersionOptions` (`published`, `latest`,
 *    `LatestOrPublished`, `LatestAndPublished`, `Draft`, integer version) or
 *    Tamma semver range (`x.y.z`, `^`, `~`) to the highest MATCHING version's
 *    own dataset id (`subWorkflowTargetId`), never guessing when published state
 *    is not present on loaded files.
 */
export function convertElsaDataset(
  inputs: ReadonlyArray<unknown>,
  options: ConvertElsaDatasetOptions = {},
): WorkflowDataset {
  const parsedItems: ParsedWorkflowMeta[] = [];

  for (const item of inputs) {
    let rawDef: unknown = item;
    let sourceFile: string | undefined;
    if (isWorkflowInputWrapper(item)) {
      rawDef = item.definition;
      sourceFile = item.sourceFile;
    }

    const wfOptions: ConvertElsaWorkflowOptions = {};
    if (sourceFile !== undefined) {
      (wfOptions as { sourceFile?: string }).sourceFile = sourceFile;
    }
    if (options.activityTypes !== undefined) {
      (
        wfOptions as { activityTypes?: Readonly<Record<string, ElsaActivityTypeInfo>> }
      ).activityTypes = options.activityTypes;
    }
    const doc = parseJsonObject(rawDef, sourceFile);
    parsedItems.push(convertElsaFlowchartInternal(doc, wfOptions));
  }

  // Group by base flowId, check for duplicates and mixed versioned/unversioned files.
  const byFlowId = new Map<string, ParsedWorkflowMeta[]>();
  const seenKeys = new Set<string>();

  for (const item of parsedItems) {
    const wf = item.workflow;
    const flowId = wf.flowId ?? wf.id;
    const dedupKey = `${flowId}@${wf.version ?? ''}`;
    if (seenKeys.has(dedupKey)) {
      throw new ElsaConversionError('DUPLICATE_WORKFLOW_ID', {
        sourceFile: wf.sourceFile,
        workflowId: flowId,
        version: wf.version,
      });
    }
    seenKeys.add(dedupKey);
    const list = byFlowId.get(flowId) ?? [];
    list.push(item);
    byFlowId.set(flowId, list);
  }

  const workflows: WorkflowMetadata[] = [];
  const entriesByFlowId = new Map<string, LoadedVersionEntry[]>();

  for (const flowId of [...byFlowId.keys()].sort(compareStrings)) {
    const group = byFlowId.get(flowId)!;

    const hasVersioned = group.some((g) => g.workflow.version !== undefined);
    const hasUnversioned = group.some((g) => g.workflow.version === undefined);
    if (hasVersioned && hasUnversioned) {
      const sample = group.find((g) => g.workflow.sourceFile !== undefined) ?? group[0]!;
      throw new ElsaConversionError('MIXED_VERSIONED_WORKFLOW', {
        sourceFile: sample.workflow.sourceFile,
        workflowId: flowId,
      });
    }

    group.sort((a, b) => compareVersionStrings(a.workflow.version, b.workflow.version));

    const entries: LoadedVersionEntry[] = [];
    for (let i = 0; i < group.length; i++) {
      const item = group[i]!;
      const wf = item.workflow;
      const isLatest = i === group.length - 1;
      const datasetId = isLatest || wf.version === undefined ? flowId : `${flowId}@${wf.version}`;
      wf.flowId = flowId;
      wf.id = datasetId;
      entries.push({
        version: wf.version,
        isPublished: item.isPublished,
        datasetId,
      });
      workflows.push(wf);
    }
    entriesByFlowId.set(flowId, entries);
  }

  // Version-aware sub-workflow resolution.
  for (const wf of workflows) {
    for (const node of wf.nodes) {
      if (node.subWorkflowId === undefined) {
        continue;
      }
      const entries = entriesByFlowId.get(node.subWorkflowId);
      if (entries === undefined || entries.length === 0) {
        node.subWorkflowResolves = false;
        delete node.subWorkflowTargetId;
        continue;
      }

      const selector = node.subWorkflowVersion ?? 'published';
      if (node.subWorkflowVersion === undefined) {
        node.subWorkflowVersion = selector;
      }

      const matched = resolveVersionSelector(entries, selector);
      if (matched !== undefined) {
        node.subWorkflowResolves = true;
        node.subWorkflowTargetId = matched.datasetId;
      } else {
        node.subWorkflowResolves = false;
        delete node.subWorkflowTargetId;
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
    !Object.prototype.hasOwnProperty.call(value, 'root')
  );
}

// ---------------------------------------------------------------------------
// Elsa Flowchart JSON converter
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
  'canStartWorkflow',
  'source',
  'line',
]);

function convertElsaFlowchartInternal(
  doc: JsonRecord,
  options: ConvertElsaWorkflowOptions,
): ParsedWorkflowMeta {
  const sourceFile = options.sourceFile;
  const customProps = isRecord(doc.customProperties) ? doc.customProperties : undefined;
  const flowVersion = asNonEmptyString(customProps?.['tamma:flowVersion']);
  const isPublished = typeof doc.isPublished === 'boolean' ? doc.isPublished : undefined;

  const definitionId = asNonEmptyString(doc.definitionId);
  if (definitionId === undefined) {
    if (isRecord(doc.root) && doc.root.type === 'Elsa.Flowchart') {
      throw new ElsaConversionError('MISSING_DEFINITION_ID', { sourceFile, version: flowVersion });
    }
    throw new ElsaConversionError('INVALID_WORKFLOW', { sourceFile, version: flowVersion });
  }

  const errCtx = (nodeId?: string): ElsaConversionErrorContext => ({
    sourceFile,
    workflowId: definitionId,
    version: flowVersion,
    nodeId,
  });

  let name = definitionId;
  if (doc.name !== undefined) {
    if (typeof doc.name !== 'string') {
      throw new ElsaConversionError('INVALID_WORKFLOW', errCtx());
    }
    if (doc.name.trim().length > 0) {
      name = doc.name;
    }
  }

  let description = '';
  if (doc.description !== undefined) {
    if (typeof doc.description !== 'string') {
      throw new ElsaConversionError('INVALID_WORKFLOW', errCtx());
    }
    description = doc.description;
  }

  const root = doc.root;
  if (!isRecord(root) || root.type !== 'Elsa.Flowchart') {
    throw new ElsaConversionError('UNSUPPORTED_ROOT', errCtx());
  }

  if (root.activities === undefined || root.activities === null) {
    throw new ElsaConversionError('EMPTY_FLOWCHART', errCtx());
  }
  if (!Array.isArray(root.activities)) {
    throw new ElsaConversionError('INVALID_WORKFLOW', errCtx());
  }
  if (root.activities.length === 0) {
    throw new ElsaConversionError('EMPTY_FLOWCHART', errCtx());
  }

  const rawActivities: JsonRecord[] = [];
  for (let i = 0; i < root.activities.length; i++) {
    const raw: unknown = root.activities[i];
    if (!isRecord(raw)) {
      throw new ElsaConversionError('INVALID_WORKFLOW', errCtx());
    }
    rawActivities.push(raw);
  }

  const registry: Record<string, ElsaActivityTypeInfo> =
    options.activityTypes !== undefined
      ? { ...BUILTIN_ELSA_ACTIVITY_TYPES, ...options.activityTypes }
      : { ...BUILTIN_ELSA_ACTIVITY_TYPES };

  const activityIds = new Set<string>();
  for (let i = 0; i < rawActivities.length; i++) {
    const raw = rawActivities[i]!;
    const id = asNonEmptyString(raw.id);
    if (id === undefined) {
      throw new ElsaConversionError('INVALID_WORKFLOW', errCtx());
    }
    if (activityIds.has(id)) {
      throw new ElsaConversionError('DUPLICATE_ID', errCtx(id));
    }
    const type = asNonEmptyString(raw.type);
    if (type === undefined) {
      throw new ElsaConversionError('INVALID_WORKFLOW', errCtx(id));
    }
    if (hasNestedContainer(raw, registry)) {
      throw new ElsaConversionError('UNSUPPORTED_NESTED_CONTAINER', errCtx(id));
    }
    if (registry[type] === undefined) {
      throw new ElsaConversionError('UNKNOWN_NODE_TYPE', errCtx(id));
    }
    activityIds.add(id);
  }

  const normalizedConnections = normalizeRawConnections(root.connections, errCtx);
  const seenConnKeys = new Set<string>();
  const allConnections: NormalizedConnection[] = [];

  for (const conn of normalizedConnections) {
    if (!activityIds.has(conn.from)) {
      throw new ElsaConversionError('DANGLING_CONNECTION', errCtx());
    }
    if (!activityIds.has(conn.to)) {
      throw new ElsaConversionError('DANGLING_CONNECTION', errCtx(conn.from));
    }
    const key = connectionDedupKey(conn);
    if (seenConnKeys.has(key)) {
      continue;
    }
    seenConnKeys.add(key);
    allConnections.push(conn);
  }

  // Restore connections kept in root.customProperties.notFoundConnections when
  // both endpoints exist, deduplicated by (from, to, sourcePort, targetPort)
  // matching FlowchartJsonConverter.cs:40-44 & ConnectionComparer.cs.
  const rootCustomProps = isRecord(root.customProperties) ? root.customProperties : undefined;
  if (rootCustomProps?.notFoundConnections !== undefined && rootCustomProps.notFoundConnections !== null) {
    const restorable = normalizeRawConnections(rootCustomProps.notFoundConnections, errCtx, true);
    for (const conn of restorable) {
      if (!activityIds.has(conn.from) || !activityIds.has(conn.to)) {
        continue;
      }
      const key = connectionDedupKey(conn);
      if (seenConnKeys.has(key)) {
        continue;
      }
      seenConnKeys.add(key);
      allConnections.push(conn);
    }
  }

  const edges: WorkflowEdge[] = [];
  const outgoingPorts = new Map<string, string[]>();
  const incomingCount = new Map<string, number>();

  for (const conn of allConnections) {
    const label = asNonEmptyString(conn.port);
    edges.push(
      label !== undefined
        ? { from: conn.from, to: conn.to, label }
        : { from: conn.from, to: conn.to },
    );

    incomingCount.set(conn.to, (incomingCount.get(conn.to) ?? 0) + 1);
    if (label !== undefined) {
      const list = outgoingPorts.get(conn.from) ?? [];
      if (!list.includes(label)) {
        list.push(label);
        outgoingPorts.set(conn.from, list);
      }
    }
  }

  // Start step selection matching Elsa Flowchart.Counters.cs & ActivityConstructorContext.cs:
  // 1. Explicit root.start
  // 2. First Elsa.Start activity
  // 3. First activity with canStartWorkflow (customProperties.canStartWorkflow > top-level > CanStartWorkflow)
  // 4. First activity with no inbound connections
  // 5. First activity in root.activities
  let startId: string | undefined;
  if (root.start !== undefined && root.start !== null) {
    const explicitStart = asNonEmptyString(root.start);
    if (explicitStart === undefined || !activityIds.has(explicitStart)) {
      throw new ElsaConversionError('DANGLING_CONNECTION', errCtx());
    }
    startId = explicitStart;
  } else {
    const startActivity = rawActivities.find((act) => act.type === 'Elsa.Start');
    if (startActivity !== undefined) {
      startId = startActivity.id as string;
    } else {
      for (const act of rawActivities) {
        if (getCanStartWorkflow(act)) {
          startId = act.id as string;
          break;
        }
      }
      if (startId === undefined) {
        const firstRoot = rawActivities.find(
          (act) => (incomingCount.get(act.id as string) ?? 0) === 0,
        );
        startId = (firstRoot ?? rawActivities[0]!).id as string;
      }
    }
  }

  const hasCatalogSpec =
    customProps?.['tamma:catalogSpec'] !== undefined && customProps['tamma:catalogSpec'] !== null;
  const isBrainCellLoop =
    hasCatalogSpec ||
    rawActivities.some(
      (act) => typeof act.type === 'string' && act.type.startsWith('Tamma.BrainCell.'),
    );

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

    // Outcomes come strictly from connections in the file, never from the registry.
    const outcomes = [...(outgoingPorts.get(id) ?? [])];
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
      // Use Tamma's own explicit version field when present; otherwise Elsa's
      // DispatchWorkflow/ExecuteWorkflow always ask for VersionOptions.Published.
      const explicitSelector = asNonEmptyString(actCustom?.['tamma:subWorkflowVersion']);
      if (explicitSelector !== undefined) {
        node.subWorkflowVersion = explicitSelector;
      } else if (meta.isSubWorkflowDispatch === true) {
        node.subWorkflowVersion = 'published';
      }
      if (!node.interactions.includes('Dispatches another workflow')) {
        node.interactions.push('Dispatches another workflow');
      }
    }

    return node;
  });

  const workflow: WorkflowMetadata = {
    id: definitionId,
    flowId: definitionId,
    name,
    description,
    parsed: true,
    nodes,
    edges,
  };
  if (isBrainCellLoop) {
    workflow.note = CODED_FLOW_DESCRIPTION;
  }
  if (flowVersion !== undefined) {
    workflow.version = flowVersion;
  }
  if (sourceFile !== undefined) {
    workflow.sourceFile = sourceFile;
  }

  return { workflow, isPublished };
}
