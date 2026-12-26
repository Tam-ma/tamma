import { useCallback, useMemo, useState } from 'react';
import { findWorkflow, nextTrail, oneLevel, targetOf, trailTo } from './oneLevel';
import type { WorkflowDataset, WorkflowMetadata, WorkflowNode } from './types';

export interface FlowPathOptions {
  metadata: WorkflowDataset | WorkflowMetadata[];
  workflowId: string | undefined;
  trail: readonly string[] | null | undefined;
  onNavigate: ((workflowId: string, stepId?: string, trail?: string[]) => void) | undefined;
  subWorkflowHref: ((workflowId: string) => string | undefined) | undefined;
}

export interface FlowPathState {
  workflows: WorkflowMetadata[];
  /** The map of the open flow: one level only. */
  workflow: WorkflowMetadata | undefined;
  trail: string[];
  /** Opens a flow, `beside` this one when a marker was clicked; undefined when the page has nowhere to go. */
  go: ((workflowId: string, beside?: boolean) => void) | undefined;
  /** Whether the page can show this flow. */
  canOpen: (workflowId: string) => boolean;
  /** The flow that a click on this step or marker opens. */
  opens: (node: WorkflowNode) => string | undefined;
}

/** Which flow is open, how the reader came to it, and where a click leads. Each map keeps its own way. */
export function useFlowPath({ metadata, workflowId, trail: kept, onNavigate, subWorkflowHref }: FlowPathOptions): FlowPathState {
  const workflows = useMemo(() => (Array.isArray(metadata) ? metadata : (metadata.workflows ?? [])), [metadata]);
  const [walked, setWalked] = useState<string[]>();
  const found = findWorkflow(workflows, workflowId) ?? workflows[0];
  const keptKey = kept === null ? null : kept?.join('\u0000');
  const trail = useMemo(
    () => (found !== undefined ? trailTo(workflows, found.id, keptKey === null ? null : keptKey?.split('\u0000'), walked) : []),
    [workflows, found, keptKey, walked],
  );
  const parent = trail[trail.length - 2];
  const workflow = useMemo(() => (found !== undefined ? oneLevel(workflows, found, parent) : undefined), [workflows, found, parent]);
  const canOpen = useCallback(
    (id: string) => onNavigate !== undefined && findWorkflow(workflows, id) !== undefined && (subWorkflowHref === undefined || subWorkflowHref(id) !== undefined),
    [workflows, onNavigate, subWorkflowHref],
  );
  const opens = useCallback(
    (node: WorkflowNode) => {
      const id = node.goTo ?? targetOf(workflows, node)?.id;
      return id !== undefined && canOpen(id) ? id : undefined;
    },
    [workflows, canOpen],
  );
  const go = useCallback(
    (id: string, beside = false) => {
      const next = nextTrail(workflows, trail, id, beside);
      setWalked(next);
      onNavigate?.(id, undefined, next);
    },
    [workflows, trail, onNavigate],
  );
  return { workflows, workflow, trail, go: onNavigate !== undefined ? go : undefined, canOpen, opens };
}
