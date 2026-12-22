/**
 * One provider-health control in the top bar (port of tamma-desktop #630).
 * "✓ AI providers ready" when every provider can take work; otherwise a
 * warning with the number that can't. Clicking it opens a list of every
 * provider with its own icon and colour, and a link to the model settings.
 * Provider problems themselves are told by the Orchestrator in the chat; this
 * control never shows a banner.
 *
 * Hidden when the list can't be read (for example a member without
 * settings:view).
 */

import { useCallback, useEffect, useRef, useState } from 'react';
import { ApiError } from '../../api/client';
import { Link } from 'react-router-dom';
import {
  fetchProviderHealth,
  isIssue,
  providerStatus,
  type ProviderHealthRow,
  type ProviderStatus,
} from '../../api/providerHealth';

import type { JSX } from 'react';

export const PROVIDER_HEALTH_POLL_MS = 60_000;

const LOOK: Record<ProviderStatus, { icon: string; colour: string; label: string }> = {
  out_of_usage: { icon: '◷', colour: 'text-red-600', label: 'Out of usage' },
  needs_key: { icon: '⚿', colour: 'text-amber-600', label: 'Key refused' },
  not_responding: { icon: '⚡', colour: 'text-blue-600', label: 'Not responding' },
  payment_due: { icon: '$', colour: 'text-red-600', label: 'Payment past due' },
  subscription_unusable: { icon: '⊘', colour: 'text-red-600', label: "Subscription can't be used" },
  recovering: { icon: '↻', colour: 'text-amber-600', label: 'Trying again' },
  ready: { icon: '✓', colour: 'text-green-600', label: 'Ready' },
};

function when(iso: string | null | undefined): string | null {
  if (!iso) return null;
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return null;
  return d.toLocaleString(undefined, { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
}

function detail(row: ProviderHealthRow, status: ProviderStatus): string {
  const untilIso = status === 'recovering' ? null : row.problem?.until ?? (status === 'not_responding' ? row.circuitOpenUntil : null);
  // A time already past says nothing.
  const until = untilIso && new Date(untilIso).getTime() > Date.now() ? when(untilIso) : null;
  // Out of usage with no reset time from the provider says so, as the chat does.
  const noReset = status === 'out_of_usage' && !untilIso ? ', no reset time given' : '';
  const parts = [LOOK[status].label + (until ? ` until ${until}` : noReset)];
  if (row.problem?.fallback) parts.push(`work moved to ${row.problem.fallback}`);
  return parts.join('; ');
}

export function ProviderHealthControl(): JSX.Element | null {
  const [rows, setRows] = useState<ProviderHealthRow[] | null>(null);
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  const panel = useRef<HTMLDivElement>(null);

  useEffect(() => {
    let alive = true;
    let timer: ReturnType<typeof setInterval> | undefined;
    const load = async (): Promise<void> => {
      if (typeof document !== 'undefined' && document.visibilityState === 'hidden') return;
      try {
        const next = await fetchProviderHealth();
        if (alive) setRows(Array.isArray(next) ? next : []);
      } catch (err) {
        if (!alive) return;
        // A caller who may not read provider health never will: stop asking.
        if (err instanceof ApiError && (err.status === 401 || err.status === 403)) {
          clearInterval(timer);
          setOpen(false);
          setRows(null);
        }
        // Any other failure keeps the last list, so a blip neither hides nor reopens it.
      }
    };
    void load();
    timer = setInterval(() => void load(), PROVIDER_HEALTH_POLL_MS);
    return () => {
      alive = false;
      clearInterval(timer);
    };
  }, []);

  const close = useCallback((returnFocus: boolean) => {
    setOpen(false);
    if (returnFocus) button.current?.focus();
  }, []);

  useEffect(() => {
    if (!open) return undefined;
    const onKey = (e: KeyboardEvent): void => {
      if (e.key === 'Escape') close(true);
    };
    const onClick = (e: MouseEvent): void => {
      const t = e.target as Node;
      // A click elsewhere leaves focus where the person put it.
      if (!panel.current?.contains(t) && !button.current?.contains(t)) close(false);
    };
    document.addEventListener('keydown', onKey);
    document.addEventListener('mousedown', onClick);
    return () => {
      document.removeEventListener('keydown', onKey);
      document.removeEventListener('mousedown', onClick);
    };
  }, [open, close]);

  if (rows === null) return null;

  const listed = rows
    .map((row) => ({ row, status: providerStatus(row) }))
    .sort((a, b) => a.row.providerKey.localeCompare(b.row.providerKey));
  const issues = listed.filter((x) => isIssue(x.status)).length;
  const summary =
    rows.length === 0
      ? 'No provider has run yet'
      : issues === 0
      ? 'Every provider can take work'
      : `${issues} provider${issues === 1 ? '' : 's'} can't take work`;

  return (
    <div className="relative mr-4">
      <button
        ref={button}
        type="button"
        aria-haspopup="dialog"
        aria-expanded={open}
        aria-label={`Provider health: ${summary}`}
        title={summary}
        onClick={() => setOpen((v) => !v)}
        className={`flex items-center gap-1 px-2 py-1 rounded hover:bg-gray-100 ${
          rows.length === 0 ? 'text-gray-600' : issues === 0 ? 'text-green-700' : 'text-amber-700'
        } text-sm whitespace-nowrap`}
      >
        {rows.length > 0 && <span aria-hidden="true">{issues === 0 ? '✓' : '⚠'}</span>}
        {rows.length === 0 && 'No AI provider used yet'}
        {rows.length > 0 && issues === 0 && 'AI providers ready'}
        {issues > 0 && (
          <span>
            <span data-testid="provider-health-count">{issues}</span> AI provider{issues === 1 ? '' : 's'} can&apos;t work
          </span>
        )}
      </button>
      {open && (
        <div
          ref={panel}
          role="dialog"
          aria-label="Provider health"
          className="absolute right-0 mt-1 w-80 max-w-[calc(100vw-2rem)] bg-white border border-gray-200 rounded shadow-lg z-20 p-3 text-sm"
        >
          <div className="font-medium text-gray-900 mb-2">{summary}</div>
          {listed.length === 0 ? (
            <p className="text-gray-600">No provider has run yet.</p>
          ) : (
            <ul className="flex flex-col gap-1.5">
              {listed.map(({ row, status }) => (
                <li key={row.providerKey} className="flex items-start gap-2">
                  <span aria-hidden="true" className={`w-4 text-center ${LOOK[status].colour}`}>
                    {LOOK[status].icon}
                  </span>
                  <span className="flex-1 min-w-0">
                    <span className="font-medium text-gray-900 break-all">{row.providerKey}</span>
                    <span className="block text-gray-600">{detail(row, status)}</span>
                  </span>
                </li>
              ))}
            </ul>
          )}
          <div className="mt-3 pt-2 border-t border-gray-200">
            <Link to="/settings/models" className="text-blue-700 hover:underline" onClick={() => setOpen(false)}>
              Provider settings
            </Link>
          </div>
        </div>
      )}
    </div>
  );
}
