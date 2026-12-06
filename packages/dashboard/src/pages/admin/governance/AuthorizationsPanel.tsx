/**
 * AuthorizationsPanel — actions waiting on a human decision.
 *
 * Reads GET /api/actions/authorizations (pending by default) and lets an
 * admin approve or deny each row via POST …/{id}/decide. This is the surface
 * that makes a suspended run actionable: when the autonomy dial says a person
 * must decide (for example a production deploy below the dial), the run waits
 * here until someone grants or denies it.
 *
 * A row past its expiry still says `pending` (expiry is enforced at the
 * transition, not by a sweeper); the API flags it as `expired` and a decide
 * would 409, so the buttons are hidden for those rows.
 */

import { useCallback, useEffect, useState, type JSX } from 'react';
import { LoadingSpinner } from '../../../components/common/LoadingSpinner.js';
import {
  actionsPolicyApi,
  type ActionAuthorization,
  type AuthorizationDecision,
  type ApprovalMemoryEntry,
} from '../../../services/admin/actions-policy-api-client.js';

function formatUtc(value: string | null): string {
  if (value === null) return '—';
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? value : parsed.toLocaleString();
}

export function AuthorizationsPanel(): JSX.Element {
  const [rows, setRows] = useState<ActionAuthorization[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [decidingId, setDecidingId] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [memory, setMemory] = useState<ApprovalMemoryEntry[]>([]);
  const [memoryError, setMemoryError] = useState<string | null>(null);

  // Remembered answers load on their own: a failure here never hides what is pending.
  const loadMemory = useCallback(async () => {
    setMemoryError(null);
    try {
      const response = await actionsPolicyApi.listApprovalMemory();
      setMemory(response.entries);
    } catch (err) {
      setMemoryError(err instanceof Error ? err.message : 'Failed to load remembered answers');
    }
  }, []);

  useEffect(() => {
    void loadMemory();
  }, [loadMemory]);

  const removeMemory = useCallback(
    async (id: string) => {
      setActionError(null);
      try {
        await actionsPolicyApi.removeApprovalMemory(id);
        await loadMemory();
      } catch (err) {
        setActionError(err instanceof Error ? err.message : 'Remove failed');
      }
    },
    [loadMemory],
  );

  const load = useCallback(async () => {
    setLoading(true);
    setError(null);
    try {
      const response = await actionsPolicyApi.listAuthorizations('pending');
      setRows(response.authorizations);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to load pending authorizations');
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  const decide = useCallback(
    async (id: string, decision: AuthorizationDecision, remember = false) => {
      setActionError(null);
      setNotice(null);
      setDecidingId(id);
      try {
        if (remember) {
          const result = await actionsPolicyApi.decideAuthorization(id, decision, undefined, true);
          if (result.rememberError) setNotice(result.rememberError);
          await loadMemory();
        } else {
          await actionsPolicyApi.decideAuthorization(id, decision);
        }
        await load();
      } catch (err) {
        setActionError(err instanceof Error ? err.message : 'Decision failed');
      } finally {
        setDecidingId(null);
      }
    },
    [load, loadMemory],
  );

  const memorySection = (
    <section data-testid="approval-memory" className="space-y-2">
      <h3 className="text-sm font-medium text-gray-900 dark:text-gray-100">Remembered answers</h3>
      {memoryError !== null ? (
        <p className="text-sm text-red-700 dark:text-red-300">{memoryError}</p>
      ) : memory.length === 0 ? (
        <p className="text-sm text-gray-600 dark:text-gray-400">
          None yet. Use “Always approve” or “Always deny” on a request to answer the same kind of
          request without asking again.
        </p>
      ) : (
        <div className="overflow-x-auto border border-gray-200 rounded-md dark:border-gray-700">
          <table className="min-w-full text-sm">
            <thead className="bg-gray-50 dark:bg-gray-800">
              <tr>
                <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Request</th>
                <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Answer</th>
                <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Since</th>
                <th className="px-4 py-2" />
              </tr>
            </thead>
            <tbody>
              {memory.map((entry) => (
                <tr
                  key={entry.id}
                  data-testid={`approval-memory-row-${entry.id}`}
                  className="border-t border-gray-100 dark:border-gray-800"
                >
                  <td className="px-4 py-2">
                    <div className="font-mono text-gray-900 dark:text-gray-100">{entry.shape}</div>
                    <div className="font-mono text-xs text-gray-500 dark:text-gray-400">{entry.actionKey}</div>
                  </td>
                  <td className="px-4 py-2 text-gray-700 dark:text-gray-300">
                    {entry.decision === 'allow' ? 'Always approve' : 'Always deny'}
                  </td>
                  <td className="px-4 py-2 text-gray-700 dark:text-gray-300">{formatUtc(entry.createdAtUtc)}</td>
                  <td className="px-4 py-2">
                    <button
                      type="button"
                      aria-label={`Remove remembered answer ${entry.shape}`}
                      onClick={() => void removeMemory(entry.id)}
                      className="px-3 py-1 text-xs font-medium text-gray-700 border border-gray-300 rounded hover:bg-gray-50 dark:text-gray-300 dark:border-gray-600 dark:hover:bg-gray-700"
                    >
                      Remove
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </section>
  );

  if (loading && rows.length === 0) {
    return (
      <div className="flex justify-center py-16">
        <LoadingSpinner size="lg" />
      </div>
    );
  }

  if (error !== null) {
    return (
      <div className="bg-red-50 border border-red-200 rounded-md p-4 text-sm text-red-700 dark:bg-red-950 dark:text-red-300 dark:border-red-800">
        <div className="font-medium mb-1">Failed to load pending authorizations</div>
        <div className="mb-3">{error}</div>
        <button
          type="button"
          onClick={() => void load()}
          className="px-3 py-1.5 text-xs font-medium text-red-700 border border-red-300 bg-white rounded-md hover:bg-red-100 dark:bg-gray-800 dark:text-red-300 dark:border-red-700"
        >
          Retry
        </button>
      </div>
    );
  }

  if (rows.length === 0) {
    return (
      <div className="space-y-4">
      {actionError !== null && (
        <div
          role="alert"
          className="bg-red-50 border border-red-200 rounded-md p-3 text-sm text-red-700 dark:bg-red-950 dark:text-red-300 dark:border-red-800"
        >
          {actionError}
        </div>
      )}
      {notice !== null && (
        <div role="status" className="bg-amber-50 border border-amber-200 rounded-md p-3 text-sm text-amber-800 dark:bg-amber-950 dark:text-amber-300 dark:border-amber-800">
          {notice}
        </div>
      )}
      <div
        data-testid="authorizations-empty"
        className="bg-white rounded-lg border border-gray-200 shadow-sm p-6 text-sm text-gray-600 dark:bg-gray-800 dark:border-gray-700 dark:text-gray-400"
      >
        <p className="font-medium text-gray-900 mb-1 dark:text-gray-100">
          Nothing is waiting on a person.
        </p>
        <p>
          Actions that need a human decision — for example a production deploy below the
          autonomy dial — appear here until someone approves or denies them.
        </p>
      </div>
      {memorySection}
      </div>
    );
  }

  return (
    <div className="space-y-4">
      {actionError !== null && (
        <div
          role="alert"
          className="bg-red-50 border border-red-200 rounded-md p-3 text-sm text-red-700 dark:bg-red-950 dark:text-red-300 dark:border-red-800"
        >
          {actionError}
        </div>
      )}
      {notice !== null && (
        <div role="status" className="bg-amber-50 border border-amber-200 rounded-md p-3 text-sm text-amber-800 dark:bg-amber-950 dark:text-amber-300 dark:border-amber-800">
          {notice}
        </div>
      )}

      <div className="overflow-x-auto border border-gray-200 rounded-md dark:border-gray-700">
        <table className="min-w-full text-sm">
          <thead className="bg-gray-50 dark:bg-gray-800">
            <tr>
              <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Action</th>
              <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Requested</th>
              <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Expires</th>
              <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Dial at request</th>
              <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Reason</th>
              <th className="px-4 py-2 text-left font-medium text-gray-600 dark:text-gray-300">Decide</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((row) => (
              <tr
                key={row.id}
                data-testid={`authorization-row-${row.id}`}
                className="border-t border-gray-100 dark:border-gray-800"
              >
                <td className="px-4 py-2">
                  <div className="font-mono text-gray-900 dark:text-gray-100">{row.targetKey}</div>
                  <div className="font-mono text-xs text-gray-500 dark:text-gray-400">
                    run {row.correlationId}
                  </div>
                </td>
                <td className="px-4 py-2 text-gray-700 dark:text-gray-300">
                  {formatUtc(row.requestedAtUtc)}
                </td>
                <td className="px-4 py-2 text-gray-700 dark:text-gray-300">
                  {formatUtc(row.expiresAtUtc)}
                  {row.expired && (
                    <span
                      data-testid={`authorization-expired-${row.id}`}
                      className="ml-2 inline-block px-2 py-0.5 rounded text-xs font-medium bg-amber-100 text-amber-800 dark:bg-amber-950 dark:text-amber-300"
                    >
                      Expired
                    </span>
                  )}
                </td>
                <td className="px-4 py-2 text-gray-700 dark:text-gray-300">
                  {row.autonomyLevelAtRequest ?? '—'}
                </td>
                <td className="px-4 py-2 text-gray-700 dark:text-gray-300">
                  {row.reason ?? '—'}
                  {row.shape && (
                    <div className="mt-1 font-mono text-xs text-gray-500 dark:text-gray-400">
                      Remembers as: {row.shape}
                    </div>
                  )}
                </td>
                <td className="px-4 py-2">
                  {row.expired ? (
                    <span className="text-xs text-gray-500 dark:text-gray-400">
                      Expired — no longer decidable
                    </span>
                  ) : (
                    <div className="flex items-center gap-2">
                      <button
                        type="button"
                        aria-label={`Approve ${row.targetKey}`}
                        disabled={decidingId !== null}
                        onClick={() => void decide(row.id, 'granted')}
                        className="px-3 py-1 text-xs font-medium text-white bg-green-600 rounded hover:bg-green-700 disabled:opacity-40"
                      >
                        Approve
                      </button>
                      <button
                        type="button"
                        aria-label={`Deny ${row.targetKey}`}
                        disabled={decidingId !== null}
                        onClick={() => void decide(row.id, 'denied')}
                        className="px-3 py-1 text-xs font-medium text-red-700 border border-red-300 rounded hover:bg-red-50 disabled:opacity-40 dark:text-red-300 dark:border-red-700 dark:hover:bg-red-950"
                      >
                        Deny
                      </button>
                      {row.shape && (
                        <>
                          <button
                            type="button"
                            aria-label={`Always approve ${row.shape}`}
                            disabled={decidingId !== null}
                            onClick={() => void decide(row.id, 'granted', true)}
                            className="px-3 py-1 text-xs font-medium text-green-700 border border-green-300 rounded hover:bg-green-50 disabled:opacity-40 dark:text-green-300 dark:border-green-700 dark:hover:bg-green-950"
                          >
                            Always approve
                          </button>
                          <button
                            type="button"
                            aria-label={`Always deny ${row.shape}`}
                            disabled={decidingId !== null}
                            onClick={() => void decide(row.id, 'denied', true)}
                            className="px-3 py-1 text-xs font-medium text-red-700 border border-red-300 rounded hover:bg-red-50 disabled:opacity-40 dark:text-red-300 dark:border-red-700 dark:hover:bg-red-950"
                          >
                            Always deny
                          </button>
                        </>
                      )}
                    </div>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      {memorySection}
    </div>
  );
}
