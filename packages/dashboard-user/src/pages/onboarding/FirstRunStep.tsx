/**
 * FirstRunStep — Story 18-4 AC6 guided first run.
 *
 * Shown on /onboarding/success once the installation is linked. The user
 * picks one of their active repos and an issue number, and Tamma starts its
 * normal one-issue cycle on it through the tenant workflow-start endpoint.
 * A started run records onboarding as complete (ONBOARDING.COMPLETED.SUCCESS).
 */

import { useEffect, useState, type FormEvent, type JSX } from 'react';
import { Link } from 'react-router-dom';
import { ApiError, type ApiClient } from '../../api/client';
import {
  activeRepos,
  completeOnboarding,
  getOnboardingStatus,
  startFirstRun,
} from '../../api/onboarding';

export interface FirstRunStepProps {
  /** Client override for tests. */
  client?: ApiClient;
}

type LoadState =
  | { kind: 'loading' }
  | { kind: 'error' }
  | { kind: 'ready'; repos: string[]; hasFirstRun: boolean };

function startErrorMessage(err: unknown): string {
  if (err instanceof ApiError && err.status === 403) {
    return 'You do not have permission to start runs on this repository. Ask an organization owner or admin.';
  }
  return 'The run could not be started. Check the issue number and try again.';
}

/** A positive whole number written as plain digits; anything else (1e2, 1.5, -3, 0x10) is null. */
export function parseIssueNumber(raw: string): number | null {
  const trimmed = raw.trim();
  if (!/^[1-9][0-9]*$/.test(trimmed)) return null;
  const n = Number(trimmed);
  return Number.isSafeInteger(n) && n <= 2147483647 ? n : null;
}

export function FirstRunStep({ client }: FirstRunStepProps = {}): JSX.Element {
  const [load, setLoad] = useState<LoadState>({ kind: 'loading' });
  const [repository, setRepository] = useState('');
  const [issue, setIssue] = useState('');
  const [starting, setStarting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [instanceId, setInstanceId] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const status = await getOnboardingStatus(client);
        if (cancelled) return;
        const repos = activeRepos(status);
        setLoad({ kind: 'ready', repos, hasFirstRun: status.hasFirstRun === true });
        setRepository(repos[0] ?? '');
      } catch {
        if (!cancelled) setLoad({ kind: 'error' });
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [client]);

  const issueNumber = parseIssueNumber(issue);
  const canStart = repository !== '' && issueNumber !== null && !starting;

  async function onSubmit(e: FormEvent): Promise<void> {
    e.preventDefault();
    if (!canStart || issueNumber === null) return;
    setStarting(true);
    setError(null);
    try {
      const res = await startFirstRun(repository, issueNumber, client);
      setInstanceId(res.instanceId);
      try {
        await completeOnboarding(client);
      } catch {
        // The run started; the milestone event is idempotent and can be recorded later.
      }
    } catch (err) {
      setError(startErrorMessage(err));
    } finally {
      setStarting(false);
    }
  }

  if (instanceId !== null) {
    return (
      <section className="mt-6 text-left" aria-label="First run">
        <h2 className="text-sm font-medium text-gray-900">First run started</h2>
        <p className="mt-1 text-sm text-gray-500">
          Tamma is working on {repository}#{issueNumber}. Run id: <code>{instanceId}</code>
        </p>
        <Link to="/tasks" className="mt-2 inline-block text-sm font-medium text-gray-900 underline">
          Follow it in Tasks
        </Link>
      </section>
    );
  }

  return (
    <section className="mt-6 text-left" aria-label="First run">
      <h2 className="text-sm font-medium text-gray-900">Start your first run</h2>
      {load.kind === 'loading' && (
        <p className="mt-1 text-sm text-gray-500">Loading repositories…</p>
      )}
      {load.kind === 'error' && (
        <p className="mt-1 text-sm text-red-600" role="alert">
          Could not load your repositories. Reload the page to try again.
        </p>
      )}
      {load.kind === 'ready' && load.repos.length === 0 && (
        <p className="mt-1 text-sm text-gray-500">
          No active repositories yet. Activate one from the connected platforms page, then come
          back.
        </p>
      )}
      {load.kind === 'ready' && load.hasFirstRun && (
        <p className="mt-1 text-sm text-gray-500">
          You already started a first run.{' '}
          <Link to="/tasks" className="font-medium text-gray-900 underline">
            Follow it in Tasks
          </Link>
          , or start another below.
        </p>
      )}
      {load.kind === 'ready' && load.repos.length > 0 && (
        <form className="mt-2" onSubmit={(e) => void onSubmit(e)}>
          <fieldset className="space-y-2" disabled={starting}>
            <p className="text-sm text-gray-500">
              Pick a repository and an open issue. Tamma will work on it the same way it handles any
              issue.
            </p>
            <label className="block text-sm text-gray-700">
              Repository
              <select
                className="mt-1 block w-full border border-gray-300 rounded-md px-2 py-1"
                value={repository}
                onChange={(e) => setRepository(e.target.value)}
              >
                {load.repos.map((r) => (
                  <option key={r} value={r}>
                    {r}
                  </option>
                ))}
              </select>
            </label>
            <label className="block text-sm text-gray-700">
              Issue number
              <input
                className="mt-1 block w-full border border-gray-300 rounded-md px-2 py-1"
                type="text"
                inputMode="numeric"
                pattern="[1-9][0-9]*"
                value={issue}
                onChange={(e) => setIssue(e.target.value)}
              />
            </label>
            {error !== null && (
              <p className="text-sm text-red-600" role="alert">
                {error}
              </p>
            )}
            <button
              type="submit"
              disabled={!canStart}
              className="px-4 py-2 text-sm font-medium text-white bg-gray-900 rounded-md disabled:opacity-50"
            >
              {starting ? 'Starting…' : 'Start first run'}
            </button>
          </fieldset>
        </form>
      )}
    </section>
  );
}
