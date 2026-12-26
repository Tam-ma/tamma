import type { RoutedNode } from './routedLayout';

export interface RouteMarkersProps {
  box: RoutedNode;
  names: ReadonlyMap<string, string>;
  onOpen: (from: string, to: string, trigger: Element) => void;
}

/** Routes shown as text in the box, because a line for each would cover the whole map. */
export function RouteMarkers({ box, names, onOpen }: RouteMarkersProps) {
  if (box.markers.length === 0) return null;
  return (
    <div className="twv-markers" style={{ gridTemplateColumns: `repeat(${box.columns}, minmax(0, 1fr))` }}>
      {box.markers.map((m) => (
        <button
          key={`${m.from}\u0000${m.to}`}
          type="button"
          className="twv-marker nodrag nopan"
          data-route={`${m.from}\u0000${m.to}`}
          aria-haspopup="dialog"
          aria-label={`Route from ${names.get(m.from) ?? m.from} to ${names.get(m.to) ?? m.to}`}
          title={m.text}
          onClick={(e) => {
            e.stopPropagation();
            onOpen(m.from, m.to, e.currentTarget);
          }}
          onKeyDown={(e) => {
            // The box around it opens its own details on the same keys.
            if (e.key === 'Enter' || e.key === ' ') e.stopPropagation();
          }}
        >
          <span dir="auto">{m.text}</span>
        </button>
      ))}
    </div>
  );
}
