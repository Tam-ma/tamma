/** One short note per map instead of a line for every failure: how many routes are hidden, and the switch to see them. */
export function FailureSwitch({ count, shown, onChange }: { count: number; shown: boolean; onChange: (shown: boolean) => void }) {
  return (
    <>
      {!shown && <span className="twv-hint">{count === 1 ? '1 failure or stop route is hidden' : `${count} failure and stop routes are hidden`}</span>}
      <label className="twv-switch">
        <input type="checkbox" checked={shown} onChange={(e) => onChange(e.target.checked)} />
        Show failure and stop routes
      </label>
    </>
  );
}
