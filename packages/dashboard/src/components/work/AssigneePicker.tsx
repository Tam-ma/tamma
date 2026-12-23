/**
 * AssigneePicker — the people one work item can be given to (GET /api/work-items/assignable
 * with the item's id): the members who can read its repository, or every member when its project
 * has none. The current assignee stays in the list even when they can no longer be assigned.
 */

import { useEffect, useState, type JSX } from 'react';
import { trackerApi, type AssignableResponse } from '../../services/tracker/tracker-api-client.js';
import { formatAssigneeName, formatMemberName } from './work-format.js';

export interface AssigneePickerProps {
  workItemId: string;
  value: string | null;
  onChange: (userId: string | null) => void;
  disabled?: boolean;
  label?: string;
  id?: string;
  className?: string;
}

export function AssigneePicker({
  workItemId,
  value,
  onChange,
  disabled = false,
  label = 'Assignee',
  id = 'assignee-picker',
  className = '',
}: AssigneePickerProps): JSX.Element {
  const [assignable, setAssignable] = useState<AssignableResponse | null>(null);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    let current = true;
    const load = async (): Promise<void> => {
      setAssignable(null);
      setFailed(false);
      try {
        const people = await trackerApi.getAssignable(workItemId);
        if (current) setAssignable(people);
      } catch {
        if (current) setFailed(true);
      }
    };
    void load();
    return () => {
      current = false;
    };
  }, [workItemId]);

  const members = (assignable?.members ?? []).filter(
    (m) => m.canBeAssigned !== false || m.userId === value,
  );
  const nobody = assignable !== null && !members.some((m) => m.canBeAssigned !== false);
  const withoutAccess = members.some((m) => m.userId === value && m.canBeAssigned === false);

  let note: string | null = null;
  if (failed) note = 'The list of people could not be loaded. Reload the page to try again.';
  else if (assignable?.repositoryNotRegistered)
    note = "No one can be assigned: this project's repository is not registered.";
  else if (nobody) note = 'No one in this organization can be assigned to this item.';
  else if (withoutAccess) note = 'This person can no longer read the repository.';

  return (
    <div className={className} data-testid="assignee-picker">
      <label
        htmlFor={id}
        className="block text-xs font-medium text-gray-600 dark:text-gray-400"
      >
        {label}
      </label>
      <select
        id={id}
        aria-label={label}
        disabled={disabled}
        value={value ?? ''}
        onChange={(e) => onChange(e.target.value === '' ? null : e.target.value)}
        className="mt-1 block w-full rounded-md border border-gray-300 bg-white px-2.5 py-1.5 text-sm text-gray-800 focus:border-blue-500 focus:outline-none focus:ring-1 focus:ring-blue-500 disabled:opacity-50 dark:border-gray-600 dark:bg-gray-800 dark:text-gray-100"
      >
        <option value="">Unassigned</option>
        {/* Without this, an assignee who is not in the list would read as "Unassigned". */}
        {value && !members.some((m) => m.userId === value) && (
          <option value={value}>{formatAssigneeName(value, assignable, !failed)}</option>
        )}
        {members.map((m) => (
          <option key={m.userId} value={m.userId}>
            {formatMemberName(m)} ({m.role})
          </option>
        ))}
      </select>

      {note && (
        <p
          data-testid="assignee-note"
          className="mt-1 text-xs text-amber-700 dark:text-amber-300"
        >
          {note}
        </p>
      )}
    </div>
  );
}
