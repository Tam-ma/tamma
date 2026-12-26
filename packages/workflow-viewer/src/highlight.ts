import { useCallback, useState } from 'react';

/** A route on the map: the line between two steps, or the text for it in a box. */
export interface RouteRef {
  from: string;
  to: string;
  marker?: boolean | undefined;
}

/** What the reader points at: a step or a route. */
export type Focus = { step: string } | RouteRef;

/** Value of `data-route`. */
export const routeKey = ({ from, to, marker }: RouteRef): string => `${marker === true ? 'text' : 'line'}\u0000${from}\u0000${to}`;
export const sameRoute = (a: RouteRef, b: RouteRef): boolean => routeKey(a) === routeKey(b);

function readFocus(target: EventTarget | null): Focus | undefined {
  const el = target instanceof Element ? target.closest('[data-route],.react-flow__node,[data-step-key]') : null;
  if (el === null) return undefined;
  const route = el.getAttribute('data-route');
  if (route !== null) {
    const parts = route.split('\u0000');
    return { from: parts[1]!, to: parts[2]!, marker: parts[0] === 'text' };
  }
  const step = el.getAttribute('data-id') ?? el.getAttribute('data-step-key')?.split('\u0000').pop();
  return step !== undefined && step !== null ? { step } : undefined;
}

const same = (a: Focus | undefined, b: Focus | undefined): boolean => JSON.stringify(a) === JSON.stringify(b);

/**
 * Handlers for the map surface; the same for the mouse and the keyboard. Only a mouse that moves
 * points at something: when another map opens under a resting mouse, nothing on it is chosen.
 */
export function useFocusTracking(workflowId: string | undefined): {
  pointed: Focus | undefined;
  handlers: Pick<React.HTMLAttributes<HTMLDivElement>, 'onPointerMove' | 'onPointerLeave' | 'onFocus' | 'onBlur'>;
} {
  const [seen, setSeen] = useState<{ workflowId: string | undefined; focus: Focus | undefined }>();
  // What was pointed at on one map is forgotten there, also when the reader comes back to it.
  if (seen !== undefined && seen.workflowId !== workflowId) setSeen(undefined);
  const update = useCallback(
    (focus: Focus | undefined) => setSeen((now) => (now?.workflowId === workflowId && same(now?.focus, focus) ? now : { workflowId, focus })),
    [workflowId],
  );
  return {
    pointed: seen?.workflowId === workflowId ? seen?.focus : undefined,
    handlers: {
      onPointerMove: (e) => {
        if (e.pointerType !== 'touch') update(readFocus(e.target));
      },
      onPointerLeave: () => update(undefined),
      onFocus: (e) => {
        if (e.target.matches(':focus-visible')) update(readFocus(e.target));
      },
      onBlur: () => update(undefined),
    },
  };
}

export const touchesRoute = (focus: Focus, route: RouteRef): boolean =>
  'step' in focus ? focus.step === route.from || focus.step === route.to : sameRoute(focus, route);

/** Steps that stay bright: the one pointed at and those its lines lead to. */
export function hotSteps(focus: Focus, routes: readonly RouteRef[]): Set<string> {
  const hot = new Set('step' in focus ? [focus.step] : [focus.from, focus.to]);
  if ('step' in focus) for (const r of routes) if (touchesRoute(focus, r)) hot.add(r.from).add(r.to);
  return hot;
}
