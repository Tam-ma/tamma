import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import {
  ReactFlow,
  ReactFlowProvider,
  Position,
  type EdgeMouseHandler,
  type EdgeTypes,
  type NodeTypes,
  type NodeMouseHandler,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import './styles.css';

import type { WorkflowDataset, WorkflowMetadata, WorkflowNode } from './types';
import { entryStep, failureRouteCount, shownRoutes, type RoutedLayout } from './routedLayout';
import { useRoutedLayout } from './useRoutedLayout';
import { RoutedEdgeView, type RoutedFlowEdge } from './edges';
import { hotSteps, routeKey, sameRoute, touchesRoute, useFocusTracking, type Focus, type RouteRef } from './highlight';
import { WorkflowNodeView, type WorkflowFlowNode } from './nodes';
import { BackLegend, WayLegend } from './BackLegend';
import { FlowPath, SCROLLS } from './FlowPath';
import { FailureSwitch } from './FailureSwitch';
import { isEnd, targetOf } from './oneLevel';
import { useFlowPath } from './useFlowPath';
import { waysOut } from './WaysOut';
import { NodeDetailPanel } from './NodeDetailPanel';
import { LinkDetailPopup } from './LinkDetailPopup';
import { KIND_ORDER, KIND_DESCRIPTORS } from './kinds';

const nodeTypes: NodeTypes = { workflowNode: WorkflowNodeView };
const edgeTypes: EdgeTypes = { routed: RoutedEdgeView };
/** Smaller than this, names cannot be read; the map then scrolls sideways. */
const SMALLEST = 0.7;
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
  failureRoutes,
  onFailureRoutesChange,
  theme = 'dark',
}: WorkflowViewerProps) {
  // One level only: what this flow opens is a box on its map, never more.
  const { workflows, workflow, trail: path, go, canOpen, opens } = useFlowPath({ metadata, workflowId, trail, onNavigate, subWorkflowHref });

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

  // When the details close (selectedNode transitions from defined -> undefined)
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


  // As wide as the page, never larger than drawn, and at its full height: the page scrolls, not the map.
  const wrapRef = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(0);
  useLayoutEffect(() => {
    const el = wrapRef.current;
    if (el === null) return;
    const ro = new ResizeObserver((entries) => setWidth(entries[0]?.contentRect.width ?? 0));
    ro.observe(el);
    setWidth(el.clientWidth);
    return () => ro.disconnect();
  }, [workflow === undefined]);
  const scale = width > 0 && layout.width > 0 ? Math.min(1, Math.max(width / layout.width, SMALLEST)) : 1;
  const tooWide = width > 0 && layout.width * scale > width + 1;

  // A map wider than the page opens at its left edge, or as far right as its first step needs.
  const shown = useRef<string>(undefined);
  useLayoutEffect(() => {
    if (workflow === undefined || ready === undefined || width === 0 || shown.current === workflow.id) return;
    shown.current = workflow.id;
    const entry = entryStep(workflow, ready);
    if (entry !== undefined && wrapRef.current !== null) wrapRef.current.scrollLeft = Math.max(0, (entry.x + entry.width + 24) * scale - width);
  }, [workflow, ready, width, scale]);

  // The details stand below the map; they come into sight when a step is chosen.
  const panelRef = useRef<HTMLDivElement>(null);
  const drawn = ready !== undefined && width > 0;
  useEffect(() => {
    if (selectedNode !== undefined && drawn) panelRef.current?.scrollIntoView?.({ block: 'nearest' });
  }, [selectedNode?.id, drawn, activeWorkflowId]);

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
      data-theme={theme}
    >
      <div>
        {workflow.note !== undefined && workflow.note !== '' && (
          <div className="twv-notice" role="note">
            {workflow.note}
          </div>
        )}
        <FlowPath workflows={workflows} workflow={workflow} trail={path} onOpen={go} canOpen={canOpen} top={regionRef} />
        {(canHide || tooWide) && (
        <div className="twv-view">
          {tooWide && <span className="twv-hint">Wider than the page: scroll sideways to see the rest</span>}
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
        </div>
        )}
        <div ref={wrapRef} className="twv-canvas-wrap" dir="ltr" data-dim={focus !== undefined ? 'true' : undefined} {...(tooWide ? SCROLLS : {})} {...handlers}>
          {ready === undefined && (
            <div className="twv-wait" role="status">
              {failed ? 'The map could not be drawn. Reload the page to try again.' : 'Drawing the map…'}
            </div>
          )}
          <div className="twv-canvas" style={{ width: layout.width * scale, height: Math.max(layout.height * scale, 1) }}>
          <ReactFlow<WorkflowFlowNode, RoutedFlowEdge>
            viewport={{ x: 0, y: 0, zoom: scale }}
            nodes={nodes}
            edges={edges}
            onNodeClick={handleNodeClick}
            onEdgeClick={handleEdgeClick}
            nodeTypes={nodeTypes}
            edgeTypes={edgeTypes}
            minZoom={SMALLEST / 2}
            nodesDraggable={false}
            panOnDrag={false}
            zoomOnScroll={false}
            zoomOnPinch={false}
            zoomOnDoubleClick={false}
            preventScrolling={false}
            nodesConnectable={false}
            nodesFocusable={false}
            proOptions={{ hideAttribution: true }}
          />
          </div>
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
          <WayLegend kinds={layout.nodes.map((n) => workflow.nodes.find((w) => w.id === n.id)?.kind)} />
        </div>
      </div>

      {selectedNode && (
        <div ref={panelRef}>
        <NodeDetailPanel
          node={selectedNode}
          ways={waysOut(workflow, selectedNode.id)}
          subWorkflowName={targetOf(workflows, selectedNode)?.name}
          onClose={handleClosePanel}
          {...(go !== undefined && opens(selectedNode) !== undefined ? { onOpenSubWorkflow: go } : {})}
          autoFocus={focusPanel}
        />
        </div>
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

/**
 * Interactive workflow diagram. Presentational: pass `metadata` (the full
 * dataset) and a `workflowId`; the component renders the React Flow graph with
 * lines routed around the boxes, step details below the map, sub-workflow cross-navigation,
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
