/** The one colour of the lines that has a meaning. */
export function BackLegend() {
  return (
    <span className="twv-legend-item">
      <span className="twv-legend-back" />
      Goes back
    </span>
  );
}

/** What the coloured markers at the end of a part mean. */
export function OutLegend() {
  return (
    <span className="twv-legend-item">
      <span className="twv-legend-out" aria-hidden="true" />
      Leads out
    </span>
  );
}
