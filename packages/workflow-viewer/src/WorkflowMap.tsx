import { useCallback, useMemo, useRef, useState, useEffect, useLayoutEffect } from 'react';
import './styles.css';

import type { WorkflowDataset, WorkflowMetadata, WorkflowNode } from './types';
import { arrowTip } from './edges';
import { hotSteps, routeKey, sameRoute, touchesRoute, useFocusTracking, type Focus, type RouteRef } from './highlight';
import { entryStep, failureRouteCount, roundedPath, shiftAt, shownRoutes, type RoutedLayout, type RoutedPoint } from './routedLayout';
import { BackLegend, WayLegend } from './BackLegend';
import { FlowPath, SCROLLS } from './FlowPath';
import { FailureSwitch } from './FailureSwitch';
import { isEnd, targetOf } from './oneLevel';
import { useFlowPath } from './useFlowPath';
import { StepNote, stepWords } from './StepNote';
import { RouteMarkers } from './RouteMarkers';
import { useRoutedLayout } from './useRoutedLayout';
import { waysOut } from './WaysOut';
import { StationDetailPopup } from './StationDetailPopup';
import { LinkDetailPopup } from './LinkDetailPopup';
import { kindOf, KIND_ORDER, KIND_DESCRIPTORS } from './kinds';

export interface WorkflowMapProps {
  /** The full dataset (all workflows), enabling sub-workflow cross-navigation. */
  metadata: WorkflowDataset | WorkflowMetadata[];
  /** Which workflow to render (by id). Falls back to the first workflow. */
  workflowId?: string;
  /** Currently selected step/node id (controlled, for deep-links). */
  stepId?: string;
  /** Called when the selected step changes (clicked, or popup closed). */
  onStepChange?: (stepId: string | null) => void;
  /** Called when the user opens a sub-workflow (its map). */
  onNavigate?: (workflowId: string, stepId?: string, trail?: string[]) => void;
  /**
   * The flows the reader came through, from the top to this one, as `onNavigate` gave them. A page
   * that keeps them in its history (router state) gets the same path back with Back and Forward;
   * it gives `null` when it has none, so that no older way is shown.
   */
  trail?: readonly string[] | null | undefined;
  /**
   * Real href for a sub-workflow's page, so the popup's name pill is a true
   * `<a>` link (middle/ctrl-click opens a new tab). Returns undefined when the
   * target isn't in the dataset. If omitted, the pill falls back to in-app
   * navigation only.
   */
  subWorkflowHref?: (workflowId: string) => string | undefined;
  /** Colours for a dark (default) or light page. */
  theme?: 'dark' | 'light';
}

function stepIdentityKey(workflowId: string, stepId: string): string {
  return `${workflowId}\u0000${stepId}`;
}

type FocusOrigin =
  | { kind: 'route'; workflowId: string; route: RouteRef; element: Element | null }
  | { kind: 'step'; workflowId: string; stepId: string; element: Element | null };

type SelectedRoute = RouteRef & { workflowId: string };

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

/**
 * The map for reading by scrolling, made for phones: no zoom and no dragging. It uses the
 * same routed layout as `<WorkflowViewer />` with smaller boxes and gaps, as wide as the screen.
 *
 * Selection is controlled via `stepId`/`onStepChange` (deep-link friendly), and
 * sub-workflow steps navigate via `onNavigate`. Tapping a step opens a
 * floating popup (full-screen on phones, centred modal on desktop).
 */
export function WorkflowMap({
  metadata,
  workflowId,
  stepId,
  onStepChange,
  onNavigate,
  trail,
  theme = 'dark',
  subWorkflowHref,
}: WorkflowMapProps) {
  // One level only: what this flow opens is a box on its map, never more.
  const { workflows, workflow, trail: path, go, canOpen, opens } = useFlowPath({ metadata, workflowId, trail, onNavigate, subWorkflowHref });

  const [showFailures, setShowFailures] = useState(false);
  const failureCount = workflow !== undefined ? failureRouteCount(workflow) : 0;
  const canHide = failureCount > 0;
  const { layout, failed } = useRoutedLayout(workflow, { failureRoutes: showFailures && canHide, compact: true });
  // The routes the reader can see: details and highlights never speak of a hidden one.
  const routes = useMemo(() => (workflow ? shownRoutes(workflow, showFailures && canHide) : []), [workflow, showFailures, canHide]);
  const routesRef = useRef(routes);
  routesRef.current = routes;
  const names = useMemo(() => new Map(workflow?.nodes.map((n) => [n.id, n.name]) ?? []), [workflow]);
  const { pointed, handlers } = useFocusTracking(workflow?.id);

  // Measure the container, so that the map is as wide as the screen.
  const regionRef = useRef<HTMLDivElement>(null);
  const wrapRef = useRef<HTMLDivElement>(null);
  const [{ width, height }, setSize] = useState({ width: 0, height: 0 });
  useEffect(() => {
    const el = wrapRef.current;
    if (!el) return;
    const ro = new ResizeObserver((entries) => {
      const { width: w = 0, height: h = 0 } = entries[0]?.contentRect ?? {};
      setSize({ width: w, height: h });
    });
    ro.observe(el);
    setSize({ width: el.clientWidth, height: el.clientHeight });
    return () => ro.disconnect();
  }, []);

  // As wide as the screen, but never so small that names cannot be read: then the map scrolls sideways.
  const scale = layout !== undefined && layout.width > 0 && width > 0 ? Math.min(MAX_SCALE, Math.max(width / layout.width, MIN_SCALE)) : 1;
  /*
   * Opens at the first step. After that the point in the middle of the screen stays there: when
   * failure routes come or go, and when the screen is turned. That point is kept in map
   * coordinates, because the browser cuts the scroll position before a new size can be read.
   */
  const shown = useRef<{ id: string; layout: RoutedLayout; width: number; height: number; middle: RoutedPoint; left: number; top: number; moved: boolean }>(undefined);
  const middleOf = useCallback(
    (el: HTMLElement, map: RoutedLayout): RoutedPoint => ({
      x: (el.scrollLeft + width / 2 - Math.max(0, (width - map.width * scale) / 2)) / scale,
      y: (el.scrollTop + height / 2) / scale,
    }),
    [width, height, scale],
  );
  useLayoutEffect(() => {
    const el = wrapRef.current;
    const last = shown.current;
    if (el === null || workflow === undefined || layout === undefined || width === 0) return;
    if (last?.layout === layout && last.width === width && last.height === height) return;
    const same = last?.id === workflow.id;
    if (same && (last.moved || (last.width === width && last.height === height))) {
      const shift = shiftAt(last.middle, last.layout, layout);
      el.scrollLeft = (last.middle.x + shift.x) * scale + Math.max(0, (width - layout.width * scale) / 2) - width / 2;
      el.scrollTop = (last.middle.y + shift.y) * scale - height / 2;
    } else {
      const entry = entryStep(workflow, layout);
      // At the left edge, or as far right as the first step needs.
      el.scrollLeft = entry !== undefined ? Math.max(0, (entry.x + entry.width + 12) * scale - width) : 0;
      el.scrollTop = entry !== undefined ? Math.max(0, entry.y - 60) * scale : 0;
    }
    shown.current = { id: workflow.id, layout, width, height, middle: middleOf(el, layout), left: el.scrollLeft, top: el.scrollTop, moved: same && last.moved };
  }, [workflow, layout, width, height, scale, middleOf]);
  const handleScroll = useCallback(() => {
    const el = wrapRef.current;
    const at = shown.current;
    if (el === null || at === undefined || at.layout !== layout || at.width !== width || at.height !== height) return;
    if (Math.abs(el.scrollLeft - at.left) <= 1 && Math.abs(el.scrollTop - at.top) <= 1) return;
    shown.current = { ...at, middle: middleOf(el, at.layout), left: el.scrollLeft, top: el.scrollTop, moved: true };
  }, [layout, width, height, middleOf]);

  const selectedNode = useMemo<WorkflowNode | undefined>(() => {
    if (!stepId || !workflow) return undefined;
    return workflow.nodes.find((n) => n.id === stepId && !isEnd(n));
  }, [stepId, workflow]);

  // Key the open transition popup by stable (workflowId, from, to) identity so
  // reordering edges never drops the popup or loses focus restoration.
  const [selectedRoute, setSelectedRoute] = useState<SelectedRoute | null>(null);
  const originFocusRef = useRef<FocusOrigin | null>(null);
  const activeWorkflowId = workflow?.id;

  // Clear route selection only when switching to a different workflow or opening a step.
  useEffect(() => {
    setSelectedRoute(null);
  }, [activeWorkflowId]);

  useEffect(() => {
    if (stepId) setSelectedRoute(null);
  }, [stepId]);

  // Clear route selection if the selected pair disappears so the popup never
  // spontaneously re-opens if that pair later returns.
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
      // A route that is gone may still be on the screen until the new map is ready.
      if (!routesRef.current.some((r) => sameRoute(r, origin.route))) return region;
      const key = routeKey(origin.route);
      if (origin.element !== null && origin.element.isConnected && origin.element.getAttribute('data-route') === key) return origin.element;
      return findByAttr(region, 'data-route', key) ?? region;
    }
    const key = stepIdentityKey(origin.workflowId, origin.stepId);
    if (
      origin.element !== null &&
      origin.element.isConnected &&
      origin.element.getAttribute('data-step-key') === key
    ) {
      return origin.element;
    }
    return findByAttr(region, 'data-step-key', key) ?? region;
  }, []);

  const handleStationClick = useCallback(
    (id: string, triggerEl?: Element | null) => {
      setSelectedRoute(null);
      if (activeWorkflowId !== undefined) {
        originFocusRef.current = {
          kind: 'step',
          workflowId: activeWorkflowId,
          stepId: id,
          element: triggerEl ?? null,
        };
      }
      onStepChange?.(id === stepId ? null : id);
    },
    [activeWorkflowId, onStepChange, stepId],
  );
  const handleClose = useCallback(() => onStepChange?.(null), [onStepChange]);
  const handleRailOpen = useCallback(
    ({ from, to, marker }: RouteRef, triggerEl?: Element | null) => {
      if (activeWorkflowId === undefined) return;
      onStepChange?.(null); // close any open step panel
      originFocusRef.current = {
        kind: 'route',
        workflowId: activeWorkflowId,
        route: { from, to, marker },
        element: triggerEl ?? null,
      };
      setSelectedRoute((cur) =>
        cur !== null && cur.workflowId === activeWorkflowId && sameRoute(cur, { from, to, marker })
          ? null
          : { workflowId: activeWorkflowId, from, to, marker },
      );
    },
    [activeWorkflowId, onStepChange],
  );
  const handleLinkClose = useCallback(() => setSelectedRoute(null), []);
  const handleGoToStep = useCallback(
    (id: string) => {
      // Preserve originFocusRef (the original route line) across popup handoff!
      setSelectedRoute(null);
      const node = workflow?.nodes.find((n) => n.id === id);
      if (node === undefined || !isEnd(node)) onStepChange?.(id);
      else if (opens(node) !== undefined) go?.(opens(node)!, true);
    },
    [onStepChange, workflow, opens, go],
  );

  const canGoToStep = (id: string): boolean => {
    const node = workflow?.nodes.find((n) => n.id === id);
    return node === undefined || !isEnd(node) || opens(node) !== undefined;
  };

  if (!workflow) {
    return <div className="twv-empty">No workflow metadata available.</div>;
  }
  if (workflow.nodes.length === 0) {
    return (
      <div className="twv-map-root" data-theme={theme}>
        <div className="twv-empty">
          No diagram metadata for this workflow — its graph could not be parsed.
        </div>
      </div>
    );
  }

  const map: RoutedLayout = layout ?? { key: '', width: 0, height: 0, nodes: [], edges: [] };
  const left = Math.max(0, (width - map.width * scale) / 2);
  const stepById = new Map(workflow.nodes.map((n) => [n.id, n]));
  const kindsPresent = new Set(workflow.nodes.map((n) => n.kind));
  const selected =
    selectedRoute !== null && selectedRoute.workflowId === workflow.id
      ? routes.find((r) => sameRoute(r, selectedRoute))
      : undefined;
  const focus: Focus | undefined =
    pointed ??
    (selected !== undefined ? { from: selected.from, to: selected.to, marker: selected.marker } : map.nodes.some((n) => n.id === stepId) ? { step: stepId! } : undefined);
  const hot = focus !== undefined ? hotSteps(focus, routes) : new Set<string>();
  const describe = (from: string, to: string, label: string | undefined, count: number): string => {
    const way = `from ${names.get(from) ?? from} to ${names.get(to) ?? to}`;
    if (count > 1) return `Routes ${way}: ${count}`;
    return label !== undefined && label !== '' ? `Route ${way}: ${label}` : `Route ${way}`;
  };

  return (
    <div
      ref={regionRef}
      className="twv-map-root"
      role="region"
      aria-label={`Workflow map: ${workflow.name}`}
      tabIndex={-1}
      data-theme={theme}
    >
      {workflow.note !== undefined && workflow.note !== '' && (
        <div className="twv-notice" role="note">
          {workflow.note}
        </div>
      )}
      <FlowPath workflows={workflows} workflow={workflow} trail={path} onOpen={go} canOpen={canOpen} top={regionRef} />
      <div className="twv-map-scroll" ref={wrapRef} onScroll={handleScroll} {...(width > 0 && map.width * scale > width + 1 ? SCROLLS : {})}>
        {layout === undefined && (
          <div className="twv-wait" role="status">
            {failed ? 'The map could not be drawn. Reload the page to try again.' : 'Drawing the map…'}
          </div>
        )}
        <div
          className="twv-map-canvas"
          dir="ltr"
          data-dim={focus !== undefined ? 'true' : undefined}
          style={{ width: Math.max(map.width * scale, width), height: map.height * scale }}
          {...handlers}
        >
          <div className="twv-map-plane" style={{ width: map.width, height: map.height, transform: `translate(${left}px, 0) scale(${scale})` }}>
            <svg className="twv-map-rails" width={map.width} height={map.height} viewBox={`0 0 ${map.width} ${map.height}`} role="group" aria-label="Workflow routes">
              {map.edges.map((route) => {
                const d = roundedPath(route.points, 6);
                const isHot = focus !== undefined && touchesRoute(focus, { from: route.from, to: route.to });
                const state = { 'data-back': route.back ? 'true' : undefined, 'data-main': route.main ? 'true' : undefined, 'data-hot': isHot ? 'true' : undefined };
                const name = describe(route.from, route.to, route.label, route.routes?.length ?? 1);
                return (
                  <g key={`${route.from}\u0000${route.to}`} className="twv-rail">
                    <path className="twv-line" d={d} aria-hidden="true" {...state} />
                    <path className="twv-line-tip" d={arrowTip(route.points)} aria-hidden="true" {...state} />
                    {/* wide invisible hit area — reachable with Tab, opens with Click / Enter / Space */}
                    <path
                      className="twv-rail-hit"
                      d={d}
                      fill="none"
                      role="button"
                      tabIndex={0}
                      aria-haspopup="dialog"
                      aria-label={name}
                      data-route={routeKey({ from: route.from, to: route.to })}
                      onClick={(e) => handleRailOpen({ from: route.from, to: route.to }, e.currentTarget)}
                      onKeyDown={(e) => {
                        if (e.key === 'Enter' || e.key === ' ') {
                          e.preventDefault();
                          handleRailOpen({ from: route.from, to: route.to }, e.currentTarget);
                        }
                      }}
                    >
                      <title>{name}</title>
                    </path>
                  </g>
                );
              })}
            </svg>

            {/* Labels are decorative; screen readers read the name of the line. */}
            {map.edges.map((route) =>
              route.labelBox === undefined ? null : (
                <span
                  key={route.id}
                  className="twv-line-label"
                  data-route={routeKey({ from: route.from, to: route.to })}
                  data-back={route.back ? 'true' : undefined}
                  data-hot={focus !== undefined && touchesRoute(focus, { from: route.from, to: route.to }) ? 'true' : undefined}
                  style={{
                    transform: `translate(${route.labelBox.x}px, ${route.labelBox.y}px)`,
                    width: route.labelBox.width,
                    height: route.labelBox.height,
                  }}
                  aria-hidden="true"
                  title={route.label}
                  onClick={() => handleRailOpen({ from: route.from, to: route.to })}
                >
                  <span dir="auto">{route.labelText}</span>
                </span>
              ),
            )}

            {map.nodes.map((box) => {
              const node = stepById.get(box.id);
              if (node === undefined) return null;
              const k = kindOf(node.kind);
              const target = opens(node);
              const end = isEnd(node);
              return (
                <div
                  key={box.id}
                  className={end ? 'twv-station-box twv-pill' : 'twv-station-box'}
                  data-out={node.kind === 'exit' ? 'true' : undefined}
                  data-opens={!end && target !== undefined ? 'true' : undefined}
                  data-hot={hot.has(box.id) ? 'true' : undefined}
                  style={{ left: box.x, top: box.y, width: box.width, height: box.height, '--twv-accent': k.color } as React.CSSProperties}
                >
                  <button
                    type="button"
                    className="twv-station"
                    data-step-key={stepIdentityKey(workflow.id, box.id)}
                    data-kind={node.kind}
                    data-selected={box.id === stepId ? 'true' : 'false'}
                    data-sub={node.kind === 'dispatch-subworkflow' || Boolean(node.subWorkflowId) ? 'true' : 'false'}
                    disabled={end && target === undefined}
                    onClick={(e) => (target !== undefined ? go?.(target, end) : handleStationClick(box.id, e.currentTarget))}
                    aria-label={end ? (target !== undefined ? `${node.name} (open this part)` : node.name) : `${node.name} (${k.label}${stepWords(node.stepCount)})`}
                    title={node.name}
                  >
                    <span className="twv-station-label" dir="auto">
                      {box.lines.map((line, i) => (
                        <span key={i}>{line}</span>
                      ))}
                    </span>
                  </button>
                  <StepNote node={node} opens={target !== undefined} onDetails={handleStationClick} stepKey={stepIdentityKey(workflow.id, box.id)} onOpen={() => (target !== undefined ? go?.(target) : handleStationClick(box.id))} />
                  <RouteMarkers box={box} names={names} onOpen={handleRailOpen} />
                </div>
              );
            })}
          </div>
        </div>
      </div>

      <div className="twv-map-legend">
        {canHide && (
          <FailureSwitch count={failureCount} shown={showFailures} onChange={setShowFailures} />
        )}
        {KIND_ORDER.filter((k) => kindsPresent.has(k)).map((k) => (
          <span key={k} className="twv-legend-item">
            <span className="twv-legend-dot" style={{ background: KIND_DESCRIPTORS[k].color }} />
            {KIND_DESCRIPTORS[k].label}
          </span>
        ))}
        {map.edges.some((e) => e.back) && <BackLegend />}
        <WayLegend kinds={map.nodes.map((n) => stepById.get(n.id)?.kind)} />
        {width > 0 && map.width * scale > width + 1 && <span className="twv-hint">Wider than the screen: swipe to see the rest</span>}
      </div>

      {selectedNode && (
        <StationDetailPopup
          node={selectedNode}
          ways={waysOut(workflow, selectedNode.id)}
          subWorkflowName={targetOf(workflows, selectedNode)?.name}
          onClose={handleClose}
          {...(go !== undefined && opens(selectedNode) !== undefined ? { onOpenSubWorkflow: go } : {})}
          subWorkflowHref={subWorkflowHref}
          resolveReturnFocus={resolveOriginFocus}
          fallbackFocusRef={regionRef}
        />
      )}

      {selected && !selectedNode && (
        <LinkDetailPopup
          source={{ id: selected.from, name: names.get(selected.from) ?? selected.from }}
          target={{ id: selected.to, name: names.get(selected.to) ?? selected.to }}
          trigger={selected.label}
          routes={selected.routes}
          color="#71717a"
          onClose={handleLinkClose}
          onGoToStep={handleGoToStep}
          canGoToStep={canGoToStep}
          resolveReturnFocus={resolveOriginFocus}
          fallbackFocusRef={regionRef}
        />
      )}
    </div>
  );
}

/** Below this, names in the boxes cannot be read on a phone. */
const MIN_SCALE = 0.75;
const MAX_SCALE = 1.35;

export default WorkflowMap;
