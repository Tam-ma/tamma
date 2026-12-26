import { useEffect, useMemo, useRef } from 'react';
import { findWorkflow, trailTo } from './oneLevel';
import type { WorkflowMetadata } from './types';

export interface FlowPathProps {
  workflows: readonly WorkflowMetadata[];
  workflow: WorkflowMetadata;
  onOpen: ((workflowId: string) => void) | undefined;
  /** Gets the focus when a flow at the top is opened, which has no path. */
  top: React.RefObject<HTMLElement | null>;
}

/** The way back: the flows this map was opened from. Nothing for a flow at the top. */
export function FlowPath({ workflows, workflow, onOpen, top }: FlowPathProps) {
  const trail = useMemo(() => trailTo(workflows, workflow.id), [workflows, workflow.id]);
  const here = useRef<HTMLSpanElement>(null);
  const shown = useRef(workflow.id);
  // The box or marker that opened this map goes away; the keyboard goes on from the path, or from the map itself at the top.
  useEffect(() => {
    if (shown.current === workflow.id) return;
    shown.current = workflow.id;
    const at = document.activeElement;
    if (at === null || at === document.body || !at.isConnected || at.closest('.react-flow__node') !== null) (here.current ?? top.current)?.focus({ preventScroll: true });
  }, [workflow.id, top]);
  if (trail.length < 2) return null;
  return (
    <nav className="twv-path" aria-label="Path to this flow">
      <ol>
        {trail.map((id) => {
          const name = findWorkflow(workflows, id)?.name ?? id;
          return (
            <li key={id}>
              {id === workflow.id ? (
                <span ref={here} tabIndex={-1} aria-current="page" dir="auto">{name}</span>
              ) : onOpen !== undefined ? (
                <button type="button" dir="auto" onClick={() => onOpen(id)}>{name}</button>
              ) : (
                <span dir="auto">{name}</span>
              )}
            </li>
          );
        })}
      </ol>
    </nav>
  );
}
