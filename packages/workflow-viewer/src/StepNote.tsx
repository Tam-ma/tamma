import type { WorkflowNode } from './types';

export const stepsText = (count: number): string => `${count} ${count === 1 ? 'step' : 'steps'}`;
export const stepWords = (count: number | undefined): string => (count === undefined ? '' : `, ${stepsText(count)}`);

export interface StepNoteProps {
  node: WorkflowNode;
  opens: boolean;
  onDetails: (id: string, trigger: Element) => void;
}

/** How many steps wait in the flow that a step opens. A click on the box opens it, so the details get a button. */
export function StepNote({ node, opens, onDetails }: StepNoteProps) {
  if (node.stepCount === undefined) return null;
  return (
    <div className="twv-note">
      <span aria-hidden="true">{stepsText(node.stepCount)}</span>
      {opens && (
        <button
          type="button"
          className="twv-details nodrag nopan"
          aria-label={`Details of ${node.name}`}
          title="Details of this step"
          onClick={(e) => {
            e.stopPropagation();
            onDetails(node.id, e.currentTarget);
          }}
        >
          i
        </button>
      )}
    </div>
  );
}
