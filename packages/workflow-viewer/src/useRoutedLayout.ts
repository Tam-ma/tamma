import { useEffect, useMemo, useState } from 'react';
import { loadLayoutEngine } from './layoutEngine';
import { layoutKey, layoutName, layoutWorkflow, type LayoutName, type RoutedLayout, type RoutedLayoutOptions } from './routedLayout';
import type { WorkflowMetadata } from './types';

export interface RoutedLayoutState {
  layout?: RoutedLayout;
  failed: boolean;
}

/** By what the map shows, not by object: a page may hand over a new, equal copy at any time. */
const cache = new Map<string, RoutedLayout>();
const place = (workflow: WorkflowMetadata, name: LayoutName, key: string): string => JSON.stringify([workflow.id, name, key]);

/** Positions stored with the flow or computed before, when they belong to exactly these steps and routes. */
function known(workflow: WorkflowMetadata, name: LayoutName, key: string): RoutedLayout | undefined {
  return [workflow.layouts?.[name], ...(workflow.callerLayouts ?? []).map((l) => l[name]), cache.get(place(workflow, name, key))].find((l) => l?.key === key);
}

/** Stored positions at once, otherwise computed off the page's main thread. */
export function useRoutedLayout(workflow: WorkflowMetadata | undefined, { failureRoutes = false, compact = false }: RoutedLayoutOptions): RoutedLayoutState {
  const name = layoutName({ failureRoutes, compact });
  const key = useMemo(() => (workflow !== undefined ? layoutKey(workflow) : ''), [workflow]);
  const ready = workflow !== undefined ? known(workflow, name, key) : undefined;
  const [, redraw] = useState(0);
  const [failed, setFailed] = useState<string>();

  useEffect(() => {
    if (workflow === undefined || ready !== undefined) return;
    let current = true;
    loadLayoutEngine()
      .then((engine) => layoutWorkflow(workflow, engine, { failureRoutes, compact }))
      .then(
        (layout) => {
          cache.set(place(workflow, name, key), layout);
          if (current) redraw((n) => n + 1);
        },
        () => {
          if (current) setFailed(place(workflow, name, key));
        },
      );
    return () => {
      current = false;
    };
  }, [workflow, ready, name, key, failureRoutes, compact]);

  if (workflow === undefined) return { failed: false };
  if (ready !== undefined) return { layout: ready, failed: false };
  if (failed === place(workflow, name, key)) return { failed: true };
  // While failure routes come or go, the map of the same steps and routes stays on the screen.
  const other = known(workflow, layoutName({ failureRoutes: !failureRoutes, compact }), key);
  return { ...(other !== undefined ? { layout: other } : {}), failed: false };
}
