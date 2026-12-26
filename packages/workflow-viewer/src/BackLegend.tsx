/** The one colour of the lines that has a meaning. */
export function BackLegend() {
  return (
    <span className="twv-legend-item">
      <span className="twv-legend-back" />
      Goes back
    </span>
  );
}

/** What the coloured markers at the top and the end of a part mean. */
export function WayLegend({ kinds }: { kinds: readonly (string | undefined)[] }) {
  return (
    <>
      {([['entry', 'in', 'Comes in'], ['exit', 'out', 'Leads out']] as const).map(([kind, way, words]) =>
        !kinds.includes(kind) ? null : (
          <span key={kind} className="twv-legend-item">
            <span className={`twv-legend-${way}`} aria-hidden="true" />
            {words}
          </span>
        ),
      )}
    </>
  );
}
