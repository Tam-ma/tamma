import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  ReactFlow,
  ReactFlowProvider,
  Background,
  BackgroundVariant,
  Controls,
  MiniMap,
  Position,
  useReactFlow,
  useStore,
  type EdgeMouseHandler,
  type EdgeTypes,
  type NodeTypes,
  type NodeMouseHandler,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import './styles.css';

import type { WorkflowDataset, WorkflowMetadata, WorkflowNode } from './types';
import { groupRoutes, hasFailureRoutes, type RoutedLayout } from './routedLayout';
import { useRoutedLayout } from './useRoutedLayout';
import { RoutedEdgeView, type RoutedFlowEdge } from './edges';
import { hotSteps, touchesRoute, useFocusTracking, type Focus } from './highlight';
import { WorkflowNodeView, type WorkflowFlowNode } from './nodes';
import { NodeDetailPanel } from './NodeDetailPanel';
import { LinkDetailPopup } from './LinkDetailPopup';
import { kindOf, KIND_ORDER, KIND_DESCRIPTORS } from './kinds';

const nodeTypes: NodeTypes = { workflowNode: WorkflowNodeView };
const edgeTypes: EdgeTypes = { routed: RoutedEdgeView };
/** Smaller than this, names cannot be read; a wider map then starts at its first step. */
const SMALLEST_FIT = 0.6;
const EMPTY: RoutedLayout = { key: '', width: 0, height: 0, nodes: [], edges: [] };

export interface WorkflowViewerProps {
  /** The full dataset (all workflows), enabling sub-workflow cross-navigation. */
  metadata: WorkflowDataset | WorkflowMetadata[];
  /** Which workflow to render (by id). Falls back to the first workflow. */
  workflowId?: string;
  /** Currently selected step/node id (controlled, for deep-links). */
  stepId?: string;
  /**
   * Called when the selected step changes (node clicked or panel closed),
   * so the host can sync the URL (`?step=…`). `null` means deselected.
   */
  onStepChange?: (stepId: string | null) => void;
  /**
   * Called when the user navigates to another workflow (sub-workflow link or
   * legend). The host updates `workflowId` (and URL `?workflow=…`).
   */
  onNavigate?: (workflowId: string, stepId?: string) => void;
  /** Diagram height (CSS value). Defaults to 600px. */
  height?: string | number;
  /** Render full-bleed (fills its container) instead of a fixed height. */
  fill?: boolean;
  /**
   * Show the routes that only matter on failure or stop. Without this prop the
   * viewer keeps the choice itself; its switch appears when a flow has such routes.
   */
  failureRoutes?: boolean;
  onFailureRoutesChange?: (shown: boolean) => void;
  /** Colours for a dark (default) or light page. */
  theme?: 'dark' | 'light';
}

interface SelectedRoutePair {
  workflowId: string;
  from: string;
  to: string;
}

type FocusOrigin =
  | { kind: 'route'; workflowId: string; from: string; to: string; element: Element | null }
  | { kind: 'step'; workflowId: string; stepId: string; element: Element | null };

function routeIdentityKey(workflowId: string, from: string, to: string): string {
  return `${workflowId}\u0000${from}\u0000${to}`;
}

function findByAttr(root: Element | null, attr: string, expected: string): Element | null {
  if (!root) return null;
  const candidates = root.querySelectorAll(`[${attr}]`);
  for (let i = 0; i < candidates.length; i++) {
    const el = candidates[i]!;
    if (el.getAttribute(attr) === expected) {
      return el;
    }
  }
  return null;
}

function normalizeDataset(
  metadata: WorkflowDataset | WorkflowMetadata[],
): WorkflowMetadata[] {
  if (Array.isArray(metadata)) return metadata;
  return metadata.workflows ?? [];
}

function InnerViewer({
  metadata,
  workflowId,
  stepId,
  onStepChange,
  onNavigate,
  height = 600,
  fill = false,
  failureRoutes,
  onFailureRoutesChange,
  theme = 'dark',
}: WorkflowViewerProps) {
  const workflows = useMemo(() => normalizeDataset(metadata), [metadata]);

  const workflow = useMemo<WorkflowMetadata | undefined>(() => {
    if (workflowId) {
      const byId = workflows.find(
        (w) => w.id === workflowId || w.inventoryId === workflowId,
      );
      if (byId) return byId;
    }
    return workflows[0];
  }, [workflows, workflowId]);

  const [ownFailureRoutes, setOwnFailureRoutes] = useState(false);
  const showFailures = failureRoutes ?? ownFailureRoutes;
  const canHide = workflow !== undefined && hasFailureRoutes(workflow);
  const { layout: ready, failed } = useRoutedLayout(workflow, { failureRoutes: showFailures && canHide });
  const layout = ready ?? EMPTY;
  // Every route of the flow, drawn as a line or not.
  const routes = useMemo(
    () => (workflow ? groupRoutes(workflow.edges, new Set(workflow.nodes.map((n) => n.id))) : []),
    [workflow],
  );

  const regionRef = useRef<HTMLDivElement>(null);
  const onStepChangeRef = useRef(onStepChange);
  onStepChangeRef.current = onStepChange;

  const activeWorkflowId = workflow?.id;
  const activeWorkflowIdRef = useRef(activeWorkflowId);
  activeWorkflowIdRef.current = activeWorkflowId;
  const currentRoutesRef = useRef(routes);
  currentRoutesRef.current = routes;

  // Key the open route popup by stable (workflowId, from, to) identity so
  // reordering edges or clearing ?step= in a controlled parent never drops it.
  const [selectedRoute, setSelectedRoute] = useState<SelectedRoutePair | null>(null);
  const [panelOpenedFromRoute, setPanelOpenedFromRoute] = useState(false);
  const originFocusRef = useRef<FocusOrigin | null>(null);
  const suppressPanelReturnFocusRef = useRef(false);

  // Only a change of workflow (or disappearance of the selected route pair) may close the open route popup.
  useEffect(() => {
    setSelectedRoute(null);
    setPanelOpenedFromRoute(false);
  }, [activeWorkflowId]);

  useEffect(() => {
    if (
      selectedRoute !== null &&
      selectedRoute.workflowId === activeWorkflowId &&
      !routes.some((r) => r.from === selectedRoute.from && r.to === selectedRoute.to)
    ) {
      setSelectedRoute(null);
    }
  }, [selectedRoute, activeWorkflowId, routes]);

  const resolveOriginFocus = useCallback((): Element | null => {
    const origin = originFocusRef.current;
    const region = regionRef.current;
    if (!origin) {
      return region;
    }
    if (origin.kind === 'route') {
      const exists =
        origin.workflowId === activeWorkflowIdRef.current &&
        currentRoutesRef.current.some((r) => r.from === origin.from && r.to === origin.to);
      if (!exists) {
        // The route no longer exists in the current graph — focus the viewer region, never body.
        return region;
      }
      const key = routeIdentityKey(origin.workflowId, origin.from, origin.to);
      if (
        origin.element !== null &&
        origin.element.isConnected &&
        (origin.element.getAttribute('data-route-key') === key ||
          origin.element.getAttribute('data-route') === `${origin.from}\u0000${origin.to}`)
      ) {
        return origin.element;
      }
      return findByAttr(region, 'data-route-key', key) ?? findByAttr(region, 'data-route', `${origin.from}\u0000${origin.to}`) ?? region;
    }
    if (origin.element !== null && origin.element.isConnected) {
      return origin.element;
    }
    return findByAttr(region, 'data-id', origin.stepId) ?? region;
  }, []);

  const restoreOriginFocus = useCallback(() => {
    const target = resolveOriginFocus() ?? regionRef.current;
    if (target && target.isConnected && typeof (target as HTMLElement).focus === 'function') {
      (target as HTMLElement).focus();
    }
  }, [resolveOriginFocus]);

  // Stable callback (refs only) so changing parent onStepChange never rebuilds edges.
  const openEdgePopup = useCallback(
    (from: string, to: string, triggerEl?: Element | null) => {
      const wfId = activeWorkflowIdRef.current;
      if (wfId === undefined) return;
      suppressPanelReturnFocusRef.current = true;
      setPanelOpenedFromRoute(false);
      onStepChangeRef.current?.(null);
      originFocusRef.current = {
        kind: 'route',
        workflowId: wfId,
        from,
        to,
        element: triggerEl ?? null,
      };
      setSelectedRoute((prev) =>
        prev !== null && prev.workflowId === wfId && prev.from === from && prev.to === to
          ? null
          : { workflowId: wfId, from, to },
      );
    },
    [],
  );

  const { pointed, handlers } = useFocusTracking();
  // Pointing wins over what is selected, so a reader can look around with a step open.
  const focus = useMemo<Focus | undefined>(() => {
    if (pointed !== undefined) return pointed;
    if (selectedRoute !== null && selectedRoute.workflowId === activeWorkflowId) return { from: selectedRoute.from, to: selectedRoute.to };
    if (stepId !== undefined && layout.nodes.some((n) => n.id === stepId)) return { step: stepId };
    return undefined;
  }, [pointed, selectedRoute, activeWorkflowId, stepId, layout.nodes]);
  const hot = useMemo(() => (focus !== undefined ? hotSteps(focus, routes) : new Set<string>()), [focus, routes]);

  const names = useMemo(() => new Map(workflow?.nodes.map((n) => [n.id, n.name]) ?? []), [workflow]);

  const nodes = useMemo<WorkflowFlowNode[]>(() => {
    const byId = new Map(workflow?.nodes.map((n) => [n.id, n]) ?? []);
    return layout.nodes.flatMap((box) => {
      const node = byId.get(box.id);
      if (node === undefined) return [];
      return [{
        id: box.id,
        type: 'workflowNode' as const,
        position: { x: box.x, y: box.y },
        width: box.width,
        height: box.height,
        // Sizes are known, so React Flow need not measure; otherwise it would take the
        // lines away for a moment on every change, and the keyboard focus with them.
        measured: { width: box.width, height: box.height },
        handles: [
          { type: 'target' as const, position: Position.Top, x: box.width / 2, y: 0, width: 1, height: 1 },
          { type: 'source' as const, position: Position.Bottom, x: box.width / 2, y: box.height, width: 1, height: 1 },
        ],
        selected: box.id === stepId,
        data: { node, box, names, onOpenRoute: openEdgePopup, hot: hot.has(box.id) },
      }];
    });
  }, [layout, workflow, names, openEdgePopup, stepId, hot]);

  // Lines carry an accessible name, a stable identity and the button role, and open with Enter and Space.
  const edges = useMemo<RoutedFlowEdge[]>(() => {
    if (activeWorkflowId === undefined) return [];
    return layout.edges.map((route) => {
      const fromName = names.get(route.from) ?? route.from;
      const toName = names.get(route.to) ?? route.to;
      const count = route.routes?.length ?? 1;
      const ariaLabel =
        count > 1
          ? `Routes from ${fromName} to ${toName}: ${count}`
          : route.label !== undefined && route.label !== ''
            ? `Route from ${fromName} to ${toName}: ${route.label}`
            : `Route from ${fromName} to ${toName}`;
      return {
        // The pair, not the label: a line that keeps its steps keeps its element, and with it the focus.
        id: `${route.from}\u0000${route.to}`,
        type: 'routed' as const,
        source: route.from,
        target: route.to,
        data: { route, onOpenRoute: openEdgePopup, hot: focus !== undefined && touchesRoute(focus, route.from, route.to) },
        focusable: true,
        ariaRole: 'button',
        ariaLabel,
        domAttributes: {
          'aria-haspopup': 'dialog',
          'data-route-key': routeIdentityKey(activeWorkflowId, route.from, route.to),
          onKeyDown: (e: React.KeyboardEvent<SVGGElement>) => {
            if (e.key === 'Enter' || e.key === ' ') {
              e.preventDefault();
              e.stopPropagation();
              openEdgePopup(route.from, route.to, e.currentTarget);
            }
          },
        } as NonNullable<RoutedFlowEdge['domAttributes']>,
      };
    });
  }, [layout, activeWorkflowId, names, openEdgePopup, focus]);

  // Selected node is derived from the controlled `stepId`.
  const selectedNode = useMemo<WorkflowNode | undefined>(() => {
    if (!stepId || !workflow) return undefined;
    return workflow.nodes.find((n) => n.id === stepId);
  }, [stepId, workflow]);

  // When the side panel closes (selectedNode transitions from defined -> undefined)
  // without opening a route popup, return focus to the first trigger (or viewer region).
  const prevSelectedNodeIdRef = useRef<string | undefined>(undefined);
  useEffect(() => {
    const prevId = prevSelectedNodeIdRef.current;
    const nextId = selectedNode?.id;
    prevSelectedNodeIdRef.current = nextId;

    if (prevId !== undefined && nextId === undefined) {
      if (suppressPanelReturnFocusRef.current) {
        suppressPanelReturnFocusRef.current = false;
      } else if (selectedRoute === null) {
        setPanelOpenedFromRoute(false);
        restoreOriginFocus();
      }
    } else if (nextId !== undefined) {
      suppressPanelReturnFocusRef.current = false;
    }
  }, [selectedNode?.id, selectedRoute, restoreOriginFocus]);

  const handleNodeClick = useCallback<NodeMouseHandler<WorkflowFlowNode>>(
    (evt, node) => {
      setSelectedRoute(null);
      setPanelOpenedFromRoute(false);
      if (activeWorkflowId !== undefined) {
        originFocusRef.current = {
          kind: 'step',
          workflowId: activeWorkflowId,
          stepId: node.id,
          element: evt.currentTarget,
        };
      }
      onStepChangeRef.current?.(node.id === stepId ? null : node.id);
    },
    [activeWorkflowId, stepId],
  );

  const handleEdgeClick = useCallback<EdgeMouseHandler<RoutedFlowEdge>>(
    (evt, edge) => {
      openEdgePopup(edge.source, edge.target, evt.currentTarget);
    },
    [openEdgePopup],
  );

  const handleCloseEdgePopup = useCallback(() => setSelectedRoute(null), []);

  const handleGoToStepFromEdge = useCallback((id: string) => {
    // Keep originFocusRef (the original route line) across the transition to NodeDetailPanel!
    suppressPanelReturnFocusRef.current = false;
    setSelectedRoute(null);
    setPanelOpenedFromRoute(true);
    onStepChangeRef.current?.(id);
  }, []);

  const selectedEdgeInfo = useMemo(() => {
    if (selectedRoute === null || !workflow || selectedRoute.workflowId !== workflow.id) {
      return undefined;
    }
    const route = routes.find((r) => r.from === selectedRoute.from && r.to === selectedRoute.to);
    if (route === undefined) return undefined;
    return {
      source: { id: route.from, name: names.get(route.from) ?? route.from },
      target: { id: route.to, name: names.get(route.to) ?? route.to },
      trigger: route.label,
      routes: route.routes,
    };
  }, [selectedRoute, workflow, routes, names]);

  const handleClosePanel = useCallback(() => {
    onStepChangeRef.current?.(null);
  }, []);

  const handleOpenSub = useCallback(
    (targetId: string) => {
      onNavigate?.(targetId);
    },
    [onNavigate],
  );

  const containerStyle: React.CSSProperties = fill
    ? { position: 'relative', width: '100%', height: '100%' }
    : { position: 'relative', width: '100%', height: typeof height === 'number' ? `${height}px` : height };

  if (!workflow) {
    return <div className="twv-empty">No workflow metadata available.</div>;
  }

  const kindsPresent = new Set(workflow.nodes.map((n) => n.kind));

  return (
    <div
      ref={regionRef}
      className="twv-root"
      role="region"
      aria-label={`Workflow diagram: ${workflow.name}`}
      tabIndex={-1}
      data-has-panel={selectedNode ? 'true' : 'false'}
      data-theme={theme}
    >
      <div className="twv-main-col">
        {workflow.note !== undefined && workflow.note !== '' && (
          <div className="twv-notice" role="note">
            {workflow.note}
          </div>
        )}
        <MapView layout={layout} flowId={workflow.id} stepId={stepId}>
          {canHide && (
            <label className="twv-switch">
              <input
                type="checkbox"
                checked={showFailures}
                onChange={(e) => {
                  setOwnFailureRoutes(e.target.checked);
                  onFailureRoutesChange?.(e.target.checked);
                }}
              />
              Show failure and stop routes
            </label>
          )}
        </MapView>
        <div className="twv-canvas-wrap" style={containerStyle} dir="ltr" data-dim={focus !== undefined ? 'true' : undefined} {...handlers}>
          {ready === undefined && (
            <div className="twv-wait" role="status">
              {failed ? 'The map could not be drawn. Reload the page to try again.' : 'Drawing the map…'}
            </div>
          )}
          <ReactFlow<WorkflowFlowNode, RoutedFlowEdge>
            nodes={nodes}
            edges={edges}
            onNodeClick={handleNodeClick}
            onEdgeClick={handleEdgeClick}
            nodeTypes={nodeTypes}
            edgeTypes={edgeTypes}
            minZoom={0.03}
            maxZoom={2.5}
            nodesDraggable={false}
            nodesConnectable={false}
            proOptions={{ hideAttribution: true }}
          >
            <Background className="twv-dots" gap={20} variant={BackgroundVariant.Dots} />
            <Controls className="twv-controls" showInteractive={false} showFitView={false} />
            <MiniMap
              className="twv-minimap"
              pannable
              zoomable
              nodeColor={(n) => kindOf((n.data as WorkflowNodeMiniData)?.node?.kind).color}
              maskColor={theme === 'light' ? 'rgba(241,245,249,0.75)' : 'rgba(0,0,0,0.7)'}
            />
          </ReactFlow>
        </div>
        {/* Legend */}
        <div className="twv-legend" aria-label="Node kinds">
          {KIND_ORDER.filter((k) => kindsPresent.has(k)).map((k) => (
            <span key={k} className="twv-legend-item">
              <span className="twv-legend-dot" style={{ background: KIND_DESCRIPTORS[k].color }} />
              {KIND_DESCRIPTORS[k].label}
            </span>
          ))}
        </div>
      </div>

      {selectedNode && (
        <NodeDetailPanel
          node={selectedNode}
          onClose={handleClosePanel}
          onOpenSubWorkflow={handleOpenSub}
          autoFocus={panelOpenedFromRoute}
        />
      )}

      {selectedEdgeInfo !== undefined && (
        <LinkDetailPopup
          source={selectedEdgeInfo.source}
          target={selectedEdgeInfo.target}
          trigger={selectedEdgeInfo.trigger}
          routes={selectedEdgeInfo.routes}
          color="#71717a"
          onClose={handleCloseEdgePopup}
          onGoToStep={handleGoToStepFromEdge}
          resolveReturnFocus={resolveOriginFocus}
          fallbackFocusRef={regionRef}
        />
      )}
    </div>
  );
}

interface MapViewProps {
  layout: RoutedLayout;
  flowId: string;
  stepId: string | undefined;
  children?: React.ReactNode;
}

/** Opens the map fitted to its width, from the top; a button shows the whole flow. */
function MapView({ layout, flowId, stepId, children }: MapViewProps) {
  const { setViewport, fitView, setCenter } = useReactFlow();
  const width = useStore((s) => s.width);
  const height = useStore((s) => s.height);

  const fitWidth = useCallback(() => {
    if (width === 0 || layout.width === 0) return;
    const zoom = Math.min(1, Math.max(width / layout.width, SMALLEST_FIT));
    const first = layout.nodes[0];
    // A map that stays wider than the screen starts at its first step.
    const wanted = first !== undefined ? width / 2 - (first.x + first.width / 2) * zoom : 0;
    const x = layout.width * zoom <= width + 1 ? (width - layout.width * zoom) / 2 : Math.min(0, Math.max(width - layout.width * zoom, wanted));
    void setViewport({ x, y: 0, zoom });
  }, [width, layout, setViewport]);

  // Once per map; opening the details panel or turning a phone keeps the reader's place.
  const shown = useRef('');
  useEffect(() => {
    const map = `${flowId} ${layout.nodes.length}`;
    if (width === 0 || height === 0 || layout.width === 0 || shown.current === map) return;
    const first = !shown.current.startsWith(`${flowId} `);
    shown.current = map;
    fitWidth();
    const step = first ? layout.nodes.find((n) => n.id === stepId) : undefined;
    if (step !== undefined) {
      void setCenter(step.x + step.width / 2, step.y + step.height / 2, { zoom: Math.min(1, Math.max(width / layout.width, SMALLEST_FIT)) });
    }
  }, [flowId, layout, width, height, stepId, fitWidth, setCenter]);

  return (
    <div className="twv-view">
      {children}
      <button type="button" onClick={fitWidth}>
        Fit width
      </button>
      <button type="button" onClick={() => void fitView({ padding: 0.05, minZoom: 0.03 })}>
        Whole flow
      </button>
    </div>
  );
}

interface WorkflowNodeMiniData {
  node?: { kind?: string };
}

/**
 * Interactive workflow diagram. Presentational: pass `metadata` (the full
 * dataset) and a `workflowId`; the component renders the React Flow graph with
 * lines routed around the boxes, click-to-detail side panel, sub-workflow cross-navigation,
 * api-call endpoint detail, kind-coded nodes, and a legend. Selection is
 * controlled via `stepId`/`onStepChange` so the host can drive deep-links.
 */
export function WorkflowViewer(props: WorkflowViewerProps) {
  return (
    <ReactFlowProvider>
      <InnerViewer {...props} />
    </ReactFlowProvider>
  );
}

export default WorkflowViewer;
