import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  ReactFlow,
  ReactFlowProvider,
  Background,
  BackgroundVariant,
  Controls,
  MiniMap,
  Position,
  useKeyPress,
  useReactFlow,
  useStore,
  type EdgeMouseHandler,
  type EdgeTypes,
  type NodeTypes,
  type NodeMouseHandler,
  type Viewport,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import './styles.css';

import type { WorkflowDataset, WorkflowMetadata, WorkflowNode } from './types';
import { entryStep, failureRouteCount, shiftAt, shownRoutes, type RoutedLayout } from './routedLayout';
import { useRoutedLayout } from './useRoutedLayout';
import { RoutedEdgeView, type RoutedFlowEdge } from './edges';
import { hotSteps, routeKey, sameRoute, touchesRoute, useFocusTracking, type Focus, type RouteRef } from './highlight';
import { WorkflowNodeView, type WorkflowFlowNode } from './nodes';
import { BackLegend, OutLegend } from './BackLegend';
import { FlowPath } from './FlowPath';
import { FailureSwitch } from './FailureSwitch';
import { isEnd } from './oneLevel';
import { useFlowPath } from './useFlowPath';
import { NodeDetailPanel } from './NodeDetailPanel';
import { LinkDetailPopup } from './LinkDetailPopup';
import { kindOf, KIND_ORDER, KIND_DESCRIPTORS } from './kinds';

const nodeTypes: NodeTypes = { workflowNode: WorkflowNodeView };
const edgeTypes: EdgeTypes = { routed: RoutedEdgeView };
/** Smaller than this, names cannot be read; a wider map then starts at its first step. */
const SMALLEST_FIT = 0.8;
const SMALLEST_ZOOM = 0.03;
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
  onNavigate?: (workflowId: string, stepId?: string, trail?: string[]) => void;
  /**
   * The flows the reader came through, from the top to this one, as `onNavigate` gave them. A page
   * that keeps them in its history (router state) gets the same path back with Back and Forward;
   * it gives `null` when it has none, so that no older way is shown.
   */
  trail?: readonly string[] | null | undefined;
  /** Address of a flow's own page; undefined for a flow without one, whose box then opens the details. */
  subWorkflowHref?: (workflowId: string) => string | undefined;
  /** Diagram height (CSS value). Defaults to 600px. */
  height?: string | number;
  /** Render full-bleed (fills its container) instead of a fixed height. */
  fill?: boolean;
  /**
   * For a map in the middle of a page: the wheel scrolls the page. A pinch, or the wheel with
   * Ctrl or Cmd, still zooms, and so do the buttons.
   */
  pageScroll?: boolean;
  /**
   * Show the routes that only matter on failure or stop. Without this prop the
   * viewer keeps the choice itself; its switch appears when a flow has such routes.
   */
  failureRoutes?: boolean;
  onFailureRoutesChange?: (shown: boolean) => void;
  /** Colours for a dark (default) or light page. */
  theme?: 'dark' | 'light';
}

type SelectedRoute = RouteRef & { workflowId: string };

type FocusOrigin =
  | { kind: 'route'; workflowId: string; route: RouteRef; element: Element | null }
  | { kind: 'step'; workflowId: string; stepId: string; element: Element | null };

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

function InnerViewer({
  metadata,
  workflowId,
  stepId,
  onStepChange,
  onNavigate,
  trail,
  subWorkflowHref,
  height = 600,
  fill = false,
  pageScroll = false,
  failureRoutes,
  onFailureRoutesChange,
  theme = 'dark',
}: WorkflowViewerProps) {
  // One level only: what this flow opens is a box on its map, never more.
  const { workflows, workflow, trail: path, go, canOpen, opens } = useFlowPath({ metadata, workflowId, trail, onNavigate, subWorkflowHref });

  // React Flow zooms with Cmd and the wheel on a Mac only while the map holds back the page.
  const commandHeld = useKeyPress('Meta');
  const [ownFailureRoutes, setOwnFailureRoutes] = useState(false);
  const showFailures = failureRoutes ?? ownFailureRoutes;
  const failureCount = workflow !== undefined ? failureRouteCount(workflow) : 0;
  const canHide = failureCount > 0;
  const { layout: ready, failed } = useRoutedLayout(workflow, { failureRoutes: showFailures && canHide });
  const layout = ready ?? EMPTY;
  // The routes the reader can see: details and highlights never speak of a hidden one.
  const routes = useMemo(() => (workflow ? shownRoutes(workflow, showFailures && canHide) : []), [workflow, showFailures, canHide]);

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
  const [selectedRoute, setSelectedRoute] = useState<SelectedRoute | null>(null);
  const [focusPanel, setFocusPanel] = useState(false);
  const originFocusRef = useRef<FocusOrigin | null>(null);
  const suppressPanelReturnFocusRef = useRef(false);

  // Only a change of workflow (or disappearance of the selected route pair) may close the open route popup.
  useEffect(() => {
    setSelectedRoute(null);
    setFocusPanel(false);
  }, [activeWorkflowId]);

  useEffect(() => {
    if (stepId !== undefined) setSelectedRoute(null);
  }, [stepId]);

  useEffect(() => {
    if (
      selectedRoute !== null &&
      selectedRoute.workflowId === activeWorkflowId &&
      !routes.some((r) => sameRoute(r, selectedRoute))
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
        currentRoutesRef.current.some((r) => sameRoute(r, origin.route));
      if (!exists) {
        // The route no longer exists in the current graph — focus the viewer region, never body.
        return region;
      }
      const key = routeKey(origin.route);
      if (origin.element !== null && origin.element.isConnected && origin.element.getAttribute('data-route') === key) return origin.element;
      return findByAttr(region, 'data-route', key) ?? region;
    }
    if (origin.element !== null && origin.element.isConnected) {
      return origin.element;
    }
    return findByAttr(region, 'data-id', origin.stepId)?.querySelector('.twv-node-head') ?? region;
  }, []);

  const restoreOriginFocus = useCallback(() => {
    const target = resolveOriginFocus() ?? regionRef.current;
    if (target && target.isConnected && typeof (target as HTMLElement).focus === 'function') {
      (target as HTMLElement).focus();
    }
  }, [resolveOriginFocus]);

  // Stable callback (refs only) so changing parent onStepChange never rebuilds edges.
  const openEdgePopup = useCallback(
    ({ from, to, marker }: RouteRef, triggerEl?: Element | null) => {
      const wfId = activeWorkflowIdRef.current;
      if (wfId === undefined) return;
      suppressPanelReturnFocusRef.current = true;
      setFocusPanel(false);
      onStepChangeRef.current?.(null);
      originFocusRef.current = {
        kind: 'route',
        workflowId: wfId,
        route: { from, to, marker },
        element: triggerEl ?? null,
      };
      setSelectedRoute((prev) =>
        prev !== null && prev.workflowId === wfId && sameRoute(prev, { from, to, marker })
          ? null
          : { workflowId: wfId, from, to, marker },
      );
    },
    [],
  );

  /** The panel of a step. `trigger` gets the focus back when it closes. */
  const showStep = useCallback(
    (id: string, trigger: Element | null, byKeyboard: boolean) => {
      setSelectedRoute(null);
      setFocusPanel(byKeyboard);
      const wfId = activeWorkflowIdRef.current;
      if (wfId !== undefined) originFocusRef.current = { kind: 'step', workflowId: wfId, stepId: id, element: trigger };
      onStepChangeRef.current?.(id === stepId ? null : id);
    },
    [stepId],
  );
  const openDetails = useCallback((id: string, trigger: Element) => showStep(id, trigger, true), [showStep]);

  const { pointed, handlers } = useFocusTracking(activeWorkflowId);
  // Pointing wins over what is selected, so a reader can look around with a step open.
  const focus = useMemo<Focus | undefined>(() => {
    if (pointed !== undefined) return pointed;
    if (selectedRoute !== null && selectedRoute.workflowId === activeWorkflowId) return { from: selectedRoute.from, to: selectedRoute.to, marker: selectedRoute.marker };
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
        data: { node, box, names, onOpenRoute: openEdgePopup, hot: hot.has(box.id), opens: opens(node) !== undefined, onDetails: openDetails },
      }];
    });
  }, [layout, workflow, names, openEdgePopup, stepId, hot, opens, openDetails]);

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
        data: { route, onOpenRoute: openEdgePopup, hot: focus !== undefined && touchesRoute(focus, { from: route.from, to: route.to }) },
        focusable: true,
        ariaRole: 'button',
        ariaLabel,
        domAttributes: {
          'aria-haspopup': 'dialog',
          'data-route': routeKey({ from: route.from, to: route.to }),
          onKeyDown: (e: React.KeyboardEvent<SVGGElement>) => {
            if (e.key === 'Enter' || e.key === ' ') {
              e.preventDefault();
              e.stopPropagation();
              openEdgePopup({ from: route.from, to: route.to }, e.currentTarget);
            }
          },
        } as NonNullable<RoutedFlowEdge['domAttributes']>,
      };
    });
  }, [layout, activeWorkflowId, names, openEdgePopup, focus]);

  // Selected node is derived from the controlled `stepId`.
  const selectedNode = useMemo<WorkflowNode | undefined>(() => {
    if (!stepId || !workflow) return undefined;
    return workflow.nodes.find((n) => n.id === stepId && !isEnd(n));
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
        setFocusPanel(false);
        restoreOriginFocus();
      }
    } else if (nextId !== undefined) {
      suppressPanelReturnFocusRef.current = false;
    }
  }, [selectedNode?.id, selectedRoute, restoreOriginFocus]);

  const handleNodeClick = useCallback<NodeMouseHandler<WorkflowFlowNode>>(
    (evt, node) => {
      const target = opens(node.data.node);
      if (target !== undefined) go?.(target, isEnd(node.data.node));
      else if (!isEnd(node.data.node)) showStep(node.id, evt.currentTarget.querySelector('.twv-node-head'), evt.detail === 0); // opened with the keyboard: go on in the panel
    },
    [opens, go, showStep],
  );

  const handleEdgeClick = useCallback<EdgeMouseHandler<RoutedFlowEdge>>(
    (evt, edge) => {
      openEdgePopup({ from: edge.source, to: edge.target }, evt.currentTarget);
    },
    [openEdgePopup],
  );

  const handleCloseEdgePopup = useCallback(() => setSelectedRoute(null), []);

  const handleGoToStepFromEdge = useCallback((id: string) => {
    // Keep originFocusRef (the original route line) across the transition to NodeDetailPanel!
    suppressPanelReturnFocusRef.current = false;
    setSelectedRoute(null);
    const node = workflow?.nodes.find((n) => n.id === id);
    if (node !== undefined && isEnd(node)) {
      const target = opens(node);
      if (target !== undefined) go?.(target, true);
      return;
    }
    setFocusPanel(true);
    onStepChangeRef.current?.(id);
  }, [workflow, opens, go]);

  const canGoToStep = (id: string): boolean => {
    const node = workflow?.nodes.find((n) => n.id === id);
    return node === undefined || !isEnd(node) || opens(node) !== undefined;
  };

  const selectedEdgeInfo = useMemo(() => {
    if (selectedRoute === null || !workflow || selectedRoute.workflowId !== workflow.id) {
      return undefined;
    }
    const route = routes.find((r) => sameRoute(r, selectedRoute));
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


  // However large the map is, all of it fits on the screen.
  const canvasWidth = useStore((s) => s.width);
  const canvasHeight = useStore((s) => s.height);
  const whole = Math.min(canvasWidth / (layout.width || 1), canvasHeight / (layout.height || 1));
  const minZoom = whole > 0 ? Math.min(SMALLEST_ZOOM, whole * 0.9) : SMALLEST_ZOOM;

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
        <FlowPath workflows={workflows} workflow={workflow} trail={path} onOpen={go} canOpen={canOpen} top={regionRef} />
        <MapView layout={layout} workflow={workflow} stepId={stepId}>
          {canHide && (
            <FailureSwitch
              count={failureCount}
              shown={showFailures}
              onChange={(next) => {
                setOwnFailureRoutes(next);
                onFailureRoutesChange?.(next);
              }}
            />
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
            minZoom={minZoom}
            maxZoom={2.5}
            nodesDraggable={false}
            zoomOnScroll={!pageScroll}
            preventScrolling={!pageScroll || commandHeld}
            nodesConnectable={false}
            nodesFocusable={false}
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
          {layout.edges.some((e) => e.back) && <BackLegend />}
          {layout.nodes.some((n) => workflow.nodes.find((w) => w.id === n.id)?.kind === 'exit') && <OutLegend />}
        </div>
      </div>

      {selectedNode && (
        <NodeDetailPanel
          node={selectedNode}
          onClose={handleClosePanel}
          {...(go !== undefined && opens(selectedNode) !== undefined ? { onOpenSubWorkflow: go } : {})}
          autoFocus={focusPanel}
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
          canGoToStep={canGoToStep}
          resolveReturnFocus={resolveOriginFocus}
          fallbackFocusRef={regionRef}
        />
      )}
    </div>
  );
}

interface MapViewProps {
  layout: RoutedLayout;
  workflow: WorkflowMetadata;
  stepId: string | undefined;
  children?: React.ReactNode;
}

/** Opens the map as wide as the screen but readable, at its start; buttons show its width or all of it. */
function MapView({ layout, workflow, stepId, children }: MapViewProps) {
  const { setViewport, getViewport, fitBounds } = useReactFlow();
  const width = useStore((s) => s.width);
  const height = useStore((s) => s.height);
  const readable = Math.min(1, Math.max(width / (layout.width || 1), SMALLEST_FIT));
  const tooWide = width > 0 && layout.width * readable > width + 1;

  const opening = useCallback(
    (zoom: number): Viewport => {
      const entry = entryStep(workflow, layout);
      const over = width - layout.width * zoom;
      // A map wider than the screen starts at its first step, not at its left edge.
      const wanted = entry !== undefined ? width / 2 - (entry.x + entry.width / 2) * zoom : 0;
      const y = entry !== undefined ? -Math.max(0, entry.y - 60) * zoom : 0;
      return { x: over >= 0 ? over / 2 : Math.min(0, Math.max(over, wanted)), y, zoom };
    },
    [width, layout, workflow],
  );

  /*
   * Opens once per flow. After that the point in the middle of the screen stays there: when failure
   * routes come or go, and when the screen or the panel changes the room. A reader who has not
   * moved yet gets the opening position for the new room.
   */
  const shown = useRef<{ id: string; layout: RoutedLayout; width: number; height: number; set: Viewport; moved: boolean }>(undefined);
  useEffect(() => {
    const last = shown.current;
    if (width === 0 || height === 0 || layout.width === 0) return;
    if (last?.layout === layout && last.width === width && last.height === height) return;
    const now = getViewport();
    const step = layout.nodes.find((n) => n.id === stepId);
    let next: Viewport;
    let moved = false;
    if (last?.id !== workflow.id) {
      next = step === undefined ? opening(readable) : { x: width / 2 - (step.x + step.width / 2) * readable, y: height / 2 - (step.y + step.height / 2) * readable, zoom: readable };
    } else {
      moved = last.moved || now.x !== last.set.x || now.y !== last.set.y || now.zoom !== last.set.zoom;
      const resized = last.width !== width || last.height !== height;
      if (!moved && step === undefined) next = opening(readable);
      else {
        const { zoom } = now;
        const middle = { x: (last.width / 2 - now.x) / zoom, y: (last.height / 2 - now.y) / zoom };
        const shift = shiftAt(middle, last.layout, layout);
        next = { x: width / 2 - (middle.x + shift.x) * zoom, y: height / 2 - (middle.y + shift.y) * zoom, zoom };
        // The panel of a step takes room: the step itself stays in sight.
        if (resized && step !== undefined) {
          next.x = Math.min(Math.max(next.x, 8 - step.x * zoom), width - 8 - (step.x + step.width) * zoom);
          next.y = Math.min(Math.max(next.y, 8 - step.y * zoom), height - 8 - (step.y + step.height) * zoom);
        }
      }
    }
    void setViewport(next);
    shown.current = { id: workflow.id, layout, width, height, set: next, moved };
  }, [workflow, layout, width, height, stepId, readable, opening, getViewport, setViewport]);

  return (
    <div className="twv-view">
      {tooWide && <span className="twv-hint">Wider than the screen: drag to see the rest</span>}
      {children}
      <button type="button" onClick={() => void setViewport(opening(Math.min(1, width / (layout.width || 1))))}>
        Fit width
      </button>
      <button type="button" onClick={() => void fitBounds({ x: 0, y: 0, width: layout.width, height: layout.height }, { padding: 0.02 })}>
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
