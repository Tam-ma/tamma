import { useEffect, useRef, useState, type RefObject } from 'react';
import type { GroupedRoute } from './types';
import { useModalFocus } from './useModalFocus';

export interface LinkDetailPopupProps {
  /** Source step of the transition. */
  source: { id: string; name: string };
  /** Target step of the transition. */
  target: { id: string; name: string };
  /** The trigger / branch condition, when the edge is conditional. */
  trigger?: string | undefined;
  /** Every individual route record when multiple parallel routes share `(source, target)`. */
  routes?: readonly GroupedRoute[] | undefined;
  /** Rail colour, for the header dot (matches the line on the map). */
  color: string;
  /** Dismiss the panel (X, backdrop, or Esc). */
  onClose: () => void;
  /** Open a step's own detail panel (replaces this link panel). */
  onGoToStep: (stepId: string) => void;
  /** Whether there is something to open for this end; when left out, there is. */
  canGoToStep?: ((stepId: string) => boolean) | undefined;
  /** Trigger element to restore keyboard focus to when closing the popup. */
  returnFocusTo?: Element | null | undefined;
  /** Resolver for locating the replacement element when the trigger was redrawn. */
  resolveReturnFocus?: (() => Element | null) | undefined;
  /** Viewer region fallback when the original trigger no longer exists. */
  fallbackFocusRef?: RefObject<HTMLElement | null> | undefined;
}

/**
 * Floating detail panel for a TRANSITION (a rail/link between two steps) — the
 * edge counterpart to {@link StationDetailPopup}. It names the source step and
 * the target step (each tappable to open that step's own details) and lists
 * every route between them.
 */
export function LinkDetailPopup({
  source,
  target,
  trigger,
  routes,
  color,
  onClose,
  onGoToStep,
  canGoToStep = () => true,
  returnFocusTo,
  resolveReturnFocus,
  fallbackFocusRef,
}: LinkDetailPopupProps) {
  const [variant, setVariant] = useState<'fullscreen' | 'modal'>('modal');
  const dialogRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (typeof window === 'undefined' || !window.matchMedia) return;
    const mq = window.matchMedia('(max-width: 640px)');
    const apply = () => setVariant(mq.matches ? 'fullscreen' : 'modal');
    apply();
    mq.addEventListener('change', apply);
    return () => mq.removeEventListener('change', apply);
  }, []);

  const { skipReturnFocus } = useModalFocus(
    dialogRef,
    onClose,
    returnFocusTo,
    resolveReturnFocus,
    fallbackFocusRef,
  );

  const isMulti = routes !== undefined && routes.length > 1;

  const handleGoToStep = (stepId: string) => {
    skipReturnFocus();
    onGoToStep(stepId);
  };

  return (
    <div
      className="twv-popup-backdrop"
      data-variant={variant}
      onClick={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div
        ref={dialogRef}
        className="twv-popup"
        data-variant={variant}
        role="dialog"
        aria-modal="true"
        tabIndex={-1}
        aria-label={`Transition from ${source.name} to ${target.name}`}
      >
        <div className="twv-popup-header">
          <div className="twv-popup-title">
            <span
              className="twv-panel-kind-dot"
              style={{ background: color }}
              aria-hidden="true"
            />
            <div className="twv-popup-title-text">
              <div className="twv-panel-name">Transition</div>
              <code className="twv-panel-class">
                {isMulti
                  ? `${routes.length} routes`
                  : trigger !== undefined && trigger !== ''
                    ? `when: ${trigger}`
                    : 'unconditional'}
              </code>
            </div>
          </div>
          <button
            type="button"
            className="twv-popup-close"
            onClick={onClose}
            aria-label="Close transition details"
          >
            <svg viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth={2} aria-hidden="true">
              <path strokeLinecap="round" strokeLinejoin="round" d="M6 6l12 12M18 6L6 18" />
            </svg>
          </button>
        </div>

        <div className="twv-popup-body">
          {/* source → target, each step tappable to open its own panel */}
          <div className="twv-link-flow">
            <button
              type="button"
              className="twv-link-step"
              disabled={!canGoToStep(source.id)}
              onClick={() => handleGoToStep(source.id)}
              title={canGoToStep(source.id) ? `Open ${source.name}` : undefined}
            >
              <span className="twv-link-step-role">From</span>
              <span className="twv-link-step-name">{source.name}</span>
            </button>
            <span className="twv-link-flow-arrow" aria-hidden="true">→</span>
            <button
              type="button"
              className="twv-link-step"
              disabled={!canGoToStep(target.id)}
              onClick={() => handleGoToStep(target.id)}
              title={canGoToStep(target.id) ? `Open ${target.name}` : undefined}
            >
              <span className="twv-link-step-role">To</span>
              <span className="twv-link-step-name">{target.name}</span>
            </button>
          </div>

          <section className="twv-section">
            <h4 className="twv-section-title">
              {isMulti ? `Routes (${routes.length})` : 'Trigger'}
            </h4>
            {isMulti ? (
              <ul className="twv-interactions">
                {routes.map((route) => (
                  <li key={route.index}>
                    {route.label !== undefined && route.label !== ''
                      ? route.label
                      : 'Unconditional'}
                  </li>
                ))}
              </ul>
            ) : (
              <p className="twv-panel-desc">
                {trigger !== undefined && trigger !== ''
                  ? trigger
                  : 'Unconditional — this transition is always taken once the source step completes.'}
              </p>
            )}
          </section>

          <p className="twv-panel-hint">Tap a step above to open its details.</p>
        </div>
      </div>
    </div>
  );
}

export default LinkDetailPopup;
