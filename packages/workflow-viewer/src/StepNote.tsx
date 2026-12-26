import type { WorkflowNode } from './types';

export const stepsText = (count: number): string => `${count} ${count === 1 ? 'step' : 'steps'}`;
export const stepWords = (count: number | undefined): string => (count === undefined ? '' : `, ${stepsText(count)}`);

export interface StepNoteProps {
  node: WorkflowNode;
  opens: boolean;
  onDetails: (id: string, trigger: Element) => void;
  /** For the map without React Flow: the identity of the step, so that the focus can come back here. */
  stepKey?: string;
  /** A click beside the button counts as a click on the box; the keyboard has the box's own button. */
  onOpen?: () => void;
}

/** How many steps wait in the flow that a step opens. A click on the box opens it, so the details get a button. */
export function StepNote({ node, opens, onDetails, stepKey, onOpen }: StepNoteProps) {
  if (node.stepCount === undefined) return null;
  return (
    <div className="twv-note" onClick={onOpen}>
      <span aria-hidden="true">{stepsText(node.stepCount)}</span>
      {opens && (
        <button
          type="button"
          className="twv-details nodrag nopan"
          data-step-key={stepKey}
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
