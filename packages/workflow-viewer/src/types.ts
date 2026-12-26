/**
 * Workflow metadata contract.
 *
 * This is the data contract produced by `scripts/generate-metadata.js`
 * (a static parser of the C# Elsa workflow builders + activity attributes)
 * and `convertElsaWorkflow` / `convertElsaDataset` (Elsa Flowchart JSON),
 * and consumed by `<WorkflowViewer />` and `<WorkflowMap />`. The package is
 * purely presentational: metadata in → interactive diagram out. Nothing here
 * fetches data.
 */

import type { LayoutName, RoutedLayout } from './routedLayout';

/** Node kinds. Each maps to a distinct color/icon in the viewer. */
export type WorkflowNodeKind =
  | 'activity'
  | 'dispatch-subworkflow'
  | 'api-call'
  | 'wait/bookmark'
  | 'gate'
  | 'decision'
  | 'terminal'
  /** Where a part of a larger flow begins, and how it ends. Drawn as a small marker, never as a step. */
  | 'entry'
  | 'exit';

/** A single typed input/output port on an activity, with its description. */
export interface WorkflowPort {
  name: string;
  type: string;
  description: string;
}

/** Endpoint detail for an `api-call` node (service/method/route/purpose). */
export interface WorkflowApiDetail {
  service: string;
  method: string;
  route: string;
  purpose: string;
}

/**
 * Resolved source-code reference for a node (the "Code" tab). Present only when
 * the metadata generator could map the node's backing activity class to a file.
 */
export interface WorkflowCodeRef {
  /** Repo-relative path (e.g. `apps/tamma-elsa/src/Tamma.Activities/Foo.cs`). */
  file: string;
  /** 1-based line of the class declaration, if found. */
  line?: number;
  /** C# namespace of the activity class, if found. */
  namespace?: string;
  /** Permalink to the file (and line) on GitHub. */
  githubUrl?: string;
  /** Short, sanitized snippet around the declaration (doc-tag stripped). */
  snippet?: string;
}

/** A single route record inside a grouped parallel `(from, to)` transition. */
export interface GroupedRoute {
  /** 0-based index of this route in `WorkflowMetadata.edges`. */
  index: number;
  /** Branch/outcome label, or undefined when the route is unconditional. */
  label?: string | undefined;
}

/** A node in a workflow graph (one Elsa activity / control-flow node). */
export interface WorkflowNode {
  /** Stable id (the activity `Id` literal from the C# builder or Flowchart JSON). */
  id: string;
  /** Human-readable display name. */
  name: string;
  /** C# class or Elsa activity type backing the node (e.g. `SelectWorkItemActivity`). */
  className: string;
  /** Visual + semantic kind. */
  kind: WorkflowNodeKind;
  /** Prose description (from `[Activity]`/doc-comment or activity metadata). */
  description: string;
  /** Typed inputs, each with a description. */
  inputs: WorkflowPort[];
  /** Typed outputs, each with a description. */
  outputs: WorkflowPort[];
  /** Named branch outcomes (e.g. `True`/`False`, `Approved`/`NeedsHuman`). */
  outcomes: string[];
  /** Free-text interaction hints (emits events, dispatches workflow, ...). */
  interactions: string[];
  /** True if this is the workflow's entry node. */
  isStart?: boolean;
  /** For dispatch nodes: the requested target workflow's base id. */
  subWorkflowId?: string;
  /** Optional exact version or semver range requested for the sub-workflow (e.g. `^1.0.0`). */
  subWorkflowVersion?: string;
  /** Resolved dataset `WorkflowMetadata.id` of the highest matching version, when available. */
  subWorkflowTargetId?: string;
  /** Whether a matching workflow (and version, if requested) exists in the same dataset. */
  subWorkflowResolves?: boolean;
  /** For `api-call` nodes: the endpoint detail panel content. */
  api?: WorkflowApiDetail;
  /** Resolved backing source file/line (the "Code" tab). */
  code?: WorkflowCodeRef;
  /** Stage this step belongs to (id in `WorkflowMetadata.stages`). */
  stage?: string;
  /** Special case inside the stage (id in `WorkflowStage.groups`); left out for the normal way. */
  group?: string;
  /** For an `entry`: the code with which the larger flow chooses it. */
  enterAt?: string;
  /** For an `exit`: the code of the outcome. Its `name` is the outcome of the step that opens this flow. */
  outcome?: string;
  /** Set for the map: how many steps the flow has that this step opens. */
  stepCount?: number;
  /** Set for the map: the flow a small marker leads to. */
  goTo?: string;
  /** True for the shared step that every failed step goes to and comes back from. */
  recovery?: boolean;
}

/** A directed edge between two nodes, optionally labelled by an outcome. */
export interface WorkflowEdge {
  from: string;
  to: string;
  /** Branch label (e.g. an outcome name) shown on the edge. */
  label?: string;
  /** `stop`: a person ends the flow here. `resume`: a lost run goes on here. Left out for all others. */
  kind?: 'stop' | 'resume';
  /** In a flow made of parts: the `entry` of the next part at which this route goes on. */
  enterAt?: string;
}

/** Steps used only in a special case, shown under their own heading. */
export interface WorkflowStageGroup {
  id: string;
  name: string;
  /** Step these steps belong beside, e.g. the tool calls of one AI turn. */
  beside?: string;
}

/** A stage of a workflow. The order of stages, and of steps in the file, is the reading order. */
export interface WorkflowStage {
  id: string;
  name: string;
  summary?: string;
  groups?: WorkflowStageGroup[];
}

/** A few plain words for the way from one stage to another; also for a line that stands for several routes between two one-step stages. */
export interface WorkflowStageLink {
  from: string;
  to: string;
  label: string;
}

/** A single workflow: its graph plus catalogue metadata. */
export interface WorkflowMetadata {
  /** Unique id in the dataset (the definition id, or `<flowId>@<version>` for non-latest versions). */
  id: string;
  /** Base workflow definition id (same as `id` for the latest or only version). */
  flowId?: string;
  /** Published semantic version (`major.minor.patch`), when present. */
  version?: string;
  /** Inventory id from the wiki catalogue (may differ via aliasing). */
  inventoryId?: string;
  /** Display name. */
  name: string;
  /** Short description. */
  description: string;
  /** Visible viewer notice (e.g. engine control-loop notice for coded flows). */
  note?: string;
  /** Source wiki page slug (if catalogued). */
  wikiPage?: string | null;
  /** Sort order within the catalogue. */
  order?: number;
  /** Whether this workflow is part of the documented inventory. */
  inInventory?: boolean;
  /** Repo-relative path to the source file. */
  sourceFile?: string;
  /** Whether the graph was successfully parsed (vs. a metadata-only stub). */
  parsed?: boolean;
  /** Graph nodes. */
  nodes: WorkflowNode[];
  /** Graph edges. */
  edges: WorkflowEdge[];
  /** Stages in reading order. */
  stages?: WorkflowStage[];
  /** Words for the ways between stages. */
  stageLinks?: WorkflowStageLink[];
  /** Map positions computed when the site was built (see `scripts/add-layouts.js`). */
  layouts?: Partial<Record<LayoutName, RoutedLayout>>;
  /** The same for a flow with ways in and out that several flows open: its markers name the one the reader came from. */
  callerLayouts?: Partial<Record<LayoutName, RoutedLayout>>[];
}

/** Top-level dataset: the full `workflows.json` shape. */
export interface WorkflowDataset {
  generatedAt?: string;
  generator?: string;
  source?: string;
  kinds?: WorkflowNodeKind[];
  workflowCount?: number;
  inventoryCount?: number;
  workflows: WorkflowMetadata[];
}
