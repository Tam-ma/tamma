import { Handle, Position, type NodeProps, type Node } from '@xyflow/react';
import { kindOf } from './kinds';
import { RouteMarkers } from './RouteMarkers';
import { StepNote, stepWords } from './StepNote';
import type { RouteRef } from './highlight';
import type { RoutedNode } from './routedLayout';
import type { WorkflowNode } from './types';

export interface WorkflowNodeData extends Record<string, unknown> {
  node: WorkflowNode;
  box: RoutedNode;
  names: ReadonlyMap<string, string>;
  onOpenRoute: (route: RouteRef, trigger: Element) => void;
  /** Selected, or at the other end of a highlighted line. */
  hot?: boolean;
  /** Set when a click on the box opens another map; the details then have a button of their own. */
  opens?: boolean;
  onDetails: (id: string, trigger: Element) => void;
}

export type WorkflowFlowNode = Node<WorkflowNodeData, 'workflowNode'>;

/**
 * One step on the map. The icon shows its kind; an outline is
 * blue on a box that opens a flow and on a marker green for a way in and pink for a way out. Routes to and from the shared recovery
 * step stand in the box as text.
 */
export function WorkflowNodeView({ data, selected }: NodeProps<WorkflowFlowNode>) {
  const { node, box } = data;
  const k = kindOf(node.kind);
  const text = box.lines.map((line, i) => <span key={i}>{line}</span>);
  if (node.kind === 'entry' || node.kind === 'exit') {
    return (
      <div className="twv-node twv-pill" data-out={node.kind === 'exit' ? 'true' : undefined} data-hot={data.hot === true ? 'true' : undefined} style={{ width: box.width, height: box.height }}>
        <Handle type="target" position={Position.Top} className="twv-handle" isConnectable={false} />
        <button type="button" className="twv-node-head nopan" disabled={data.opens !== true} aria-label={data.opens === true ? `${node.name} (open this part)` : node.name}>
          <span className="twv-pill-label" dir="auto">{text}</span>
        </button>
        <RouteMarkers box={box} names={data.names} onOpen={data.onOpenRoute} />
        <Handle type="source" position={Position.Bottom} className="twv-handle" isConnectable={false} />
      </div>
    );
  }

  return (
    <div
      className="twv-node"
      data-kind={node.kind}
      data-opens={data.opens === true ? 'true' : undefined}
      data-selected={selected ? 'true' : 'false'}
      data-hot={data.hot === true ? 'true' : undefined}
      style={{ '--twv-accent': k.color, width: box.width, height: box.height } as React.CSSProperties}
      title={`${node.name} (${k.label})`}
    >
      <Handle type="target" position={Position.Top} className="twv-handle" isConnectable={false} />
      {/* The click goes on to the box, which opens the details; the button brings the keyboard and the name. */}
      <button type="button" className="twv-node-head nopan" aria-label={`${node.name} (${k.label}${stepWords(node.stepCount)})`} {...(data.opens === true ? {} : { 'aria-pressed': selected })}>
        <svg className="twv-node-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.8} aria-hidden="true">
          <path strokeLinecap="round" strokeLinejoin="round" d={k.icon} />
        </svg>
        <span className="twv-node-label" dir="auto">
          {text}
        </span>
      </button>
      <StepNote node={node} opens={data.opens === true} onDetails={data.onDetails} />
      <RouteMarkers box={box} names={data.names} onOpen={data.onOpenRoute} />
      <Handle type="source" position={Position.Bottom} className="twv-handle" isConnectable={false} />
    </div>
  );
}
