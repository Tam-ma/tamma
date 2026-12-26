import { useEffect, useState } from 'react';
import { loadLayoutEngine } from './layoutEngine';
import { layoutKey, layoutName, layoutWorkflow, type RoutedLayout, type RoutedLayoutOptions } from './routedLayout';
import type { WorkflowMetadata } from './types';

export interface RoutedLayoutState {
  layout?: RoutedLayout;
  failed: boolean;
}

/** Positions stored with the flow, when they belong to exactly these steps and routes. */
function stored(workflow: WorkflowMetadata | undefined, options: RoutedLayoutOptions): RoutedLayout | undefined {
  const layout = workflow?.layouts?.[layoutName(options)];
  return layout !== undefined && layout.key === layoutKey(workflow!) ? layout : undefined;
}

const cache = new WeakMap<WorkflowMetadata, Map<string, RoutedLayout>>();

/** Stored positions at once, otherwise computed off the page's main thread. */
export function useRoutedLayout(workflow: WorkflowMetadata | undefined, { failureRoutes = false, compact = false }: RoutedLayoutOptions): RoutedLayoutState {
  const name = layoutName({ failureRoutes, compact });
  const known = workflow && cache.get(workflow)?.get(name);
  const ready = stored(workflow, { failureRoutes, compact }) ?? (known !== undefined && known.key === layoutKey(workflow!) ? known : undefined);
  const [computed, setComputed] = useState<{ id: string; layout?: RoutedLayout; failed: boolean }>();

  useEffect(() => {
    if (workflow === undefined || ready !== undefined) return;
    let current = true;
    loadLayoutEngine()
      .then((engine) => layoutWorkflow(workflow, engine, { failureRoutes, compact }))
      .then(
        (layout) => {
          const all = cache.get(workflow) ?? new Map<string, RoutedLayout>();
          cache.set(workflow, all.set(name, layout));
          if (current) setComputed({ id: workflow.id, layout, failed: false });
        },
        () => {
          if (current) setComputed({ id: workflow.id, failed: true });
        },
      );
    return () => {
      current = false;
    };
  }, [workflow, ready, name, failureRoutes, compact]);

  if (ready !== undefined) return { layout: ready, failed: false };
  // While a changed version of the same flow is computed, its last map stays on the screen.
  if (computed !== undefined && computed.id === workflow?.id) return { ...(computed.layout ? { layout: computed.layout } : {}), failed: computed.failed };
  return { failed: false };
}
