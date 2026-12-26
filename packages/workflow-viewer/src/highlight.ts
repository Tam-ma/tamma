import { useCallback, useState } from 'react';

/** What the reader points at: a step, or the line between two steps. */
export type Focus = { step: string } | { from: string; to: string };

function readFocus(target: EventTarget | null): Focus | undefined {
  const el = target instanceof Element ? target.closest('[data-route],[data-route-key],.react-flow__node,[data-step-key]') : null;
  if (el === null) return undefined;
  const route = el.getAttribute('data-route') ?? el.getAttribute('data-route-key');
  if (route !== null) {
    const parts = route.split('\u0000');
    return { from: parts[parts.length - 2]!, to: parts[parts.length - 1]! };
  }
  const step = el.getAttribute('data-id') ?? el.getAttribute('data-step-key')?.split('\u0000').pop();
  return step !== undefined && step !== null ? { step } : undefined;
}

const same = (a: Focus | undefined, b: Focus | undefined): boolean => JSON.stringify(a) === JSON.stringify(b);

/** Handlers for the map surface; the same for the mouse and the keyboard. */
export function useFocusTracking(): {
  pointed: Focus | undefined;
  handlers: Pick<React.HTMLAttributes<HTMLDivElement>, 'onPointerOver' | 'onPointerLeave' | 'onFocus' | 'onBlur'>;
} {
  const [pointed, setPointed] = useState<Focus>();
  const update = useCallback((next: Focus | undefined) => setPointed((now) => (same(now, next) ? now : next)), []);
  return {
    pointed,
    handlers: {
      onPointerOver: (e) => {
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

export const touchesRoute = (focus: Focus, from: string, to: string): boolean =>
  'step' in focus ? focus.step === from || focus.step === to : focus.from === from && focus.to === to;

/** Steps that stay bright: the one pointed at and those its lines lead to. */
export function hotSteps(focus: Focus, routes: readonly { from: string; to: string }[]): Set<string> {
  const hot = new Set('step' in focus ? [focus.step] : [focus.from, focus.to]);
  if ('step' in focus) for (const r of routes) if (touchesRoute(focus, r.from, r.to)) hot.add(r.from).add(r.to);
  return hot;
}
