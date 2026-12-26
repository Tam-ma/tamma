import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  ReactFlow,
  ReactFlowProvider,
  Background,
  BackgroundVariant,
  Controls,
  MiniMap,
  useNodesState,
  useEdgesState,
  type Edge,
  type EdgeMouseHandler,
  type NodeTypes,
  type NodeMouseHandler,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import './styles.css';

import type { GroupedRoute, WorkflowDataset, WorkflowMetadata, WorkflowNode } from './types';
import { buildGraph } from './layout';
import { WorkflowNodeView, type WorkflowFlowNode } from './nodes';
import { NodeDetailPanel } from './NodeDetailPanel';
import { LinkDetailPopup } from './LinkDetailPopup';
import { kindOf, KIND_ORDER, KIND_DESCRIPTORS } from './kinds';

const nodeTypes: NodeTypes = { workflowNode: WorkflowNodeView };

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
}

interface EdgeRouteData {
  routes?: readonly GroupedRoute[];
  count?: number;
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

  const graph = useMemo(
    () => (workflow ? buildGraph(workflow) : { nodes: [], edges: [] }),
    [workflow],
  );

  const regionRef = useRef<HTMLDivElement>(null);
  const onStepChangeRef = useRef(onStepChange);
  onStepChangeRef.current = onStepChange;

  const activeWorkflowId = workflow?.id;
  const activeWorkflowIdRef = useRef(activeWorkflowId);
  activeWorkflowIdRef.current = activeWorkflowId;
  const currentGraphEdgesRef = useRef(graph.edges);
  currentGraphEdgesRef.current = graph.edges;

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
      !graph.edges.some((e) => e.source === selectedRoute.from && e.target === selectedRoute.to)
    ) {
      setSelectedRoute(null);
    }
  }, [selectedRoute, activeWorkflowId, graph.edges]);

  const resolveOriginFocus = useCallback((): Element | null => {
    const origin = originFocusRef.current;
    const region = regionRef.current;
    if (!origin) {
      return region;
    }
    if (origin.kind === 'route') {
      const matchingEdge =
        origin.workflowId === activeWorkflowIdRef.current
          ? currentGraphEdgesRef.current.find(
              (e) => e.source === origin.from && e.target === origin.to,
            )
          : undefined;
      if (matchingEdge === undefined) {
        // The route no longer exists in the current graph — focus the viewer region, never body.
        return region;
      }
      const key = routeIdentityKey(origin.workflowId, origin.from, origin.to);
      if (
        origin.element !== null &&
        origin.element.isConnected &&
        origin.element.getAttribute('data-route-key') === key &&
        origin.element.getAttribute('data-id') === matchingEdge.id
      ) {
        return origin.element;
      }
      return findByAttr(region, 'data-route-key', key) ?? region;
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

  // Enhance laid-out edges with accessible names, stable identity key, button
  // role, and Enter/Space keyboard activation while leaving `buildGraph` output untouched.
  const accessibleEdges = useMemo<Edge[]>(() => {
    if (!workflow) return [];
    const wfId = workflow.id;
    const nameById = new Map(workflow.nodes.map((n) => [n.id, n.name]));
    return graph.edges.map((edge) => {
      const fromName = nameById.get(edge.source) ?? edge.source;
      const toName = nameById.get(edge.target) ?? edge.target;
      const data = edge.data as EdgeRouteData | undefined;
      const routeCount = data?.routes !== undefined ? data.routes.length : 1;
      const labelText = typeof edge.label === 'string' && edge.label !== '' ? edge.label : undefined;
      const ariaLabel =
        routeCount > 1
          ? `Routes from ${fromName} to ${toName}: ${routeCount}`
          : labelText !== undefined
            ? `Route from ${fromName} to ${toName}: ${labelText}`
            : `Route from ${fromName} to ${toName}`;

      return {
        ...edge,
        focusable: true,
        ariaRole: 'button',
        ariaLabel,
        domAttributes: {
          'aria-haspopup': 'dialog',
          'data-route-key': routeIdentityKey(wfId, edge.source, edge.target),
          onKeyDown: (e: React.KeyboardEvent<SVGGElement>) => {
            if (e.key === 'Enter' || e.key === ' ') {
              e.preventDefault();
              e.stopPropagation();
              openEdgePopup(edge.source, edge.target, e.currentTarget);
            }
          },
        },
      };
    });
  }, [workflow, graph.edges, openEdgePopup]);

  const [nodes, setNodes, onNodesChange] = useNodesState<WorkflowFlowNode>(
    graph.nodes as WorkflowFlowNode[],
  );
  const [edges, setEdges, onEdgesChange] = useEdgesState(accessibleEdges);

  // Re-seed nodes and edges when the graph changes — never clear selectedRoute here.
  useEffect(() => {
    setNodes(graph.nodes as WorkflowFlowNode[]);
  }, [graph.nodes, setNodes]);

  useEffect(() => {
    setEdges(accessibleEdges);
  }, [accessibleEdges, setEdges]);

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

  // Reflect selection into React Flow node `selected` flags.
  useEffect(() => {
    setNodes((nds) =>
      nds.map((n) => ({ ...n, selected: n.id === stepId })),
    );
  }, [stepId, setNodes]);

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

  const handleEdgeClick = useCallback<EdgeMouseHandler>(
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
    const edge = graph.edges.find(
      (e) => e.source === selectedRoute.from && e.target === selectedRoute.to,
    );
    if (!edge) return undefined;
    const data = edge.data as EdgeRouteData | undefined;
    const sourceNode = workflow.nodes.find((n) => n.id === edge.source);
    const targetNode = workflow.nodes.find((n) => n.id === edge.target);
    return {
      source: { id: edge.source, name: sourceNode?.name ?? edge.source },
      target: { id: edge.target, name: targetNode?.name ?? edge.target },
      trigger: typeof edge.label === 'string' ? edge.label : undefined,
      routes: data?.routes,
    };
  }, [selectedRoute, workflow, graph.edges]);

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
    >
      <div className="twv-main-col">
        {workflow.note !== undefined && workflow.note !== '' && (
          <div className="twv-notice" role="note">
            {workflow.note}
          </div>
        )}
        <div className="twv-canvas-wrap" style={containerStyle}>
          <ReactFlow<WorkflowFlowNode>
            nodes={nodes}
            edges={edges}
            onNodesChange={onNodesChange}
            onEdgesChange={onEdgesChange}
            onNodeClick={handleNodeClick}
            onEdgeClick={handleEdgeClick}
            nodeTypes={nodeTypes}
            fitView
            fitViewOptions={{ padding: 0.2 }}
            minZoom={0.1}
            maxZoom={2.5}
            nodesConnectable={false}
            proOptions={{ hideAttribution: true }}
          >
            <Background color="#27272a" gap={20} variant={BackgroundVariant.Dots} />
            <Controls className="twv-controls" showInteractive={false} />
            <MiniMap
              className="twv-minimap"
              pannable
              zoomable
              nodeColor={(n) => kindOf((n.data as WorkflowNodeMiniData)?.node?.kind).color}
              maskColor="rgba(0,0,0,0.7)"
            />
          </ReactFlow>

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

interface WorkflowNodeMiniData {
  node?: { kind?: string };
}

/**
 * Interactive workflow diagram. Presentational: pass `metadata` (the full
 * dataset) and a `workflowId`; the component renders the React Flow graph with
 * dagre layout, click-to-detail side panel, sub-workflow cross-navigation,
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
