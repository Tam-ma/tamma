import { useCallback, useEffect, useMemo, useState } from 'react';
import { Link, useLocation, useNavigate, useSearchParams } from 'react-router';
import { WorkflowViewer, type WorkflowDataset, type WorkflowMetadata } from '@tamma/workflow-viewer';
import { pageRoute } from '../public-pages';

/**
 * Wiki adapter around the reusable @tamma/workflow-viewer package.
 *
 * Responsibilities (host concerns the package deliberately does NOT own):
 *  - fetch the generated metadata dataset (`/workflows.json`)
 *  - resolve the wiki URL slug -> a workflow in the dataset
 *  - sync the selected step into the URL (`?step=…`) for shareable deep-links
 *  - cross-navigate to a sub-workflow's wiki page when a dispatch node links out
 *
 * The package itself is pure presentational: metadata in -> diagram out.
 */

let datasetCache: Promise<WorkflowDataset> | null = null;
function loadDataset(): Promise<WorkflowDataset> {
  if (!datasetCache) {
    datasetCache = fetch('/workflows.json').then((r) => {
      if (!r.ok) throw new Error('workflows.json not found');
      return r.json() as Promise<WorkflowDataset>;
    });
  }
  return datasetCache;
}

/** The way the reader came to a flow, kept in the browser history so that Back and Forward keep it too. */
export function flowTrailOf(state: unknown): string[] | undefined {
  const trail = (state as { flowTrail?: unknown } | null)?.flowTrail;
  return Array.isArray(trail) && trail.every((id) => typeof id === 'string') ? trail : undefined;
}

/** The wiki route of a dataset workflow (every published workflow has its own page). */
export function workflowRoute(w: WorkflowMetadata): string | null {
  return w.wikiPage ? pageRoute(w.wikiPage) : null;
}

/** Resolve a wiki URL slug to a workflow in the dataset. */
function resolveWorkflow(
  dataset: WorkflowDataset,
  slug: string,
): WorkflowMetadata | undefined {
  const wfs = dataset.workflows;
  return (
    wfs.find((w) => w.id === slug) ??
    wfs.find((w) => w.inventoryId === slug) ??
    wfs.find((w) => w.wikiPage && w.wikiPage.replace(/^.*Workflow-/, '').toLowerCase() === slug)
  );
}

interface Props {
  /** The wiki URL slug for the current workflow page. */
  slug: string;
  /** Diagram height. */
  height?: number;
}

export default function WorkflowDiagram({ slug, height = 600 }: Props) {
  const [dataset, setDataset] = useState<WorkflowDataset | null>(null);
  const [failed, setFailed] = useState(false);
  const [searchParams, setSearchParams] = useSearchParams();
  const navigate = useNavigate();
  const { state } = useLocation();

  useEffect(() => {
    let active = true;
    loadDataset()
      .then((d) => active && setDataset(d))
      .catch(() => active && setFailed(true));
    return () => {
      active = false;
    };
  }, []);

  const workflow = useMemo(
    () => (dataset ? resolveWorkflow(dataset, slug) : undefined),
    [dataset, slug],
  );

  const stepId = searchParams.get('step') ?? undefined;

  const handleStepChange = useCallback(
    (next: string | null) => {
      setSearchParams(
        (prev) => {
          const params = new URLSearchParams(prev);
          if (next) params.set('step', next);
          else params.delete('step');
          return params;
        },
        { replace: true, state },
      );
    },
    [setSearchParams, state],
  );

  const handleNavigate = useCallback(
    (targetWorkflowId: string, targetStep?: string, trail?: string[]) => {
      if (!dataset) return;
      const target = dataset.workflows.find(
        (w) => w.id === targetWorkflowId || w.inventoryId === targetWorkflowId,
      );
      const route = target && workflowRoute(target);
      if (!route) return;
      const search = targetStep ? `?step=${encodeURIComponent(targetStep)}` : '';
      navigate(route + search, { state: { flowTrail: trail } });
    },
    [dataset, navigate],
  );

  // A flow without a page of its own opens its details instead.
  const subWorkflowHref = useCallback(
    (id: string) => {
      const target = dataset?.workflows.find((w) => w.id === id || w.inventoryId === id);
      return target && (workflowRoute(target) ?? undefined);
    },
    [dataset],
  );

  if (failed || (dataset && !workflow?.nodes.length)) {
    // No graph for this slug — render nothing (the page shows other sections).
    return null;
  }

  if (!dataset || !workflow) {
    return (
      <div
        className="my-6 bg-zinc-900/40 border border-zinc-800 rounded-xl animate-pulse"
        style={{ height }}
      />
    );
  }

  return (
    <section aria-label="Interactive workflow diagram">
      <Link to={`${workflowRoute(workflow)}/map`} state={state}>Open the workflow map</Link>
      <div className="my-6" style={{ height }}>
        <WorkflowViewer
          metadata={dataset}
          workflowId={workflow.id}
          stepId={stepId}
          onStepChange={handleStepChange}
          onNavigate={handleNavigate}
          trail={flowTrailOf(state) ?? null}
          subWorkflowHref={subWorkflowHref}
          fill
          pageScroll
        />
      </div>
    </section>
  );
}
