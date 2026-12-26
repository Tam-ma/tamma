import { EdgeLabelRenderer, type Edge, type EdgeProps } from '@xyflow/react';
import { routeKey, type RouteRef } from './highlight';
import { roundedPath, type RoutedEdge, type RoutedPoint } from './routedLayout';

export interface RoutedEdgeData extends Record<string, unknown> {
  route: RoutedEdge;
  hot?: boolean;
  onOpenRoute: (route: RouteRef, trigger: Element | null) => void;
}

export type RoutedFlowEdge = Edge<RoutedEdgeData, 'routed'>;

/** Arrow tip at the last point, in the direction the line arrives from. */
export function arrowTip(points: readonly RoutedPoint[], size = 7): string {
  const end = points[points.length - 1];
  const before = points[points.length - 2];
  if (end === undefined || before === undefined) return '';
  const length = Math.hypot(end.x - before.x, end.y - before.y) || 1;
  const [dx, dy] = [(end.x - before.x) / length, (end.y - before.y) / length];
  const base = { x: end.x - dx * size, y: end.y - dy * size };
  const half = size * 0.55;
  return `M${end.x} ${end.y}L${base.x - dy * half} ${base.y + dx * half}L${base.x + dy * half} ${base.y - dx * half}Z`;
}

/** Draws exactly the points of the layout; React Flow's own positions are not used. */
export function RoutedEdgeView({ data }: EdgeProps<RoutedFlowEdge>) {
  if (data === undefined) return null;
  const { route, hot } = data;
  const d = roundedPath(route.points);
  const state = { 'data-back': route.back ? 'true' : undefined, 'data-main': route.main ? 'true' : undefined, 'data-hot': hot === true ? 'true' : undefined };
  return (
    <>
      <path className="twv-line" d={d} {...state} />
      <path className="twv-line-tip" d={arrowTip(route.points)} {...state} />
      <path className="react-flow__edge-interaction twv-line-hit" d={d} />
      {route.labelBox !== undefined && (
        <EdgeLabelRenderer>
          <div
            className="twv-line-label nodrag nopan"
            data-route={routeKey(route)}
            {...state}
            aria-hidden="true"
            title={route.label}
            style={{
              transform: `translate(${route.labelBox.x}px, ${route.labelBox.y}px)`,
              width: route.labelBox.width,
              height: route.labelBox.height,
            }}
            onClick={() => data.onOpenRoute({ from: route.from, to: route.to }, null)}
          >
            <span dir="auto">{route.labelText}</span>
          </div>
        </EdgeLabelRenderer>
      )}
    </>
  );
}
