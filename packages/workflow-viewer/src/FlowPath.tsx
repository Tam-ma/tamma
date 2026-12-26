import { useEffect, useRef } from 'react';
import { findWorkflow } from './oneLevel';

/** For the box of a map that is wider than the page: Tab reaches it, and the arrow keys then scroll it. */
export const SCROLLS = { tabIndex: 0, role: 'group', 'aria-label': 'Map, wider than the page: the arrow keys scroll it' } as const;
import type { WorkflowMetadata } from './types';

export interface FlowPathProps {
  workflows: readonly WorkflowMetadata[];
  workflow: WorkflowMetadata;
  trail: readonly string[];
  onOpen: ((workflowId: string) => void) | undefined;
  canOpen: (workflowId: string) => boolean;
  /** Gets the focus when a flow at the top is opened, which has no path. */
  top: React.RefObject<HTMLElement | null>;
}

/** The way back: the flows this map was opened from. Nothing for a flow at the top. */
export function FlowPath({ workflows, workflow, trail, onOpen, canOpen, top }: FlowPathProps) {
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
              ) : onOpen !== undefined && canOpen(id) ? (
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
