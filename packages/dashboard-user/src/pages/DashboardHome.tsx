/**
 * DashboardHome — landing page after login. Three widgets pull from
 * /api/v1/orgs/{tenantId}/dashboard/{summary,runs,stats}.
 *
 * When the user has no active tenant (fresh sign-up), show an empty
 * state pointing at /onboarding so we never issue calls against a null
 * tenantId.
 */

import { useEffect, useState, type JSX } from 'react';
import { Link } from 'react-router-dom';
import { useAuth } from '../hooks/useAuth';
import {
  fetchDashboardSummary,
  fetchRecentRuns,
  fetchDashboardStats,
  type DashboardSummary,
  type DashboardRuns,
  type DashboardStats,
} from '../api/dashboard';
import { When } from '../lib/When';
import { words } from '../lib/words';

export function DashboardHome(): JSX.Element {
  const { user } = useAuth();
  const [summary, setSummary] = useState<DashboardSummary | null>(null);
  const [runs, setRuns] = useState<DashboardRuns | null>(null);
  const [stats, setStats] = useState<DashboardStats | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const tenantId = user?.tenantId;
    if (!tenantId) return;

    let cancelled = false;
    async function load(): Promise<void> {
      try {
        const [s, r, st] = await Promise.all([
          fetchDashboardSummary(tenantId!),
          fetchRecentRuns(tenantId!, 10),
          fetchDashboardStats(tenantId!),
        ]);
        if (cancelled) return;
        setSummary(s);
        setRuns(r);
        setStats(st);
      } catch (err) {
        if (cancelled) return;
        setError(err instanceof Error ? err.message : 'Failed to load dashboard');
      }
    }
    void load();
    return () => {
      cancelled = true;
    };
  }, [user?.tenantId]);

  if (!user?.tenantId) {
    return (
      <div className="max-w-md mx-auto mt-16 p-6 bg-white rounded-lg shadow-sm border border-gray-200 text-center">
        <h2 className="text-lg font-medium text-gray-900">No organization</h2>
        <p className="mt-2 text-sm text-gray-500">
          You need to create or join an organization before you can use the dashboard.
        </p>
        <Link
          to="/onboarding"
          className="mt-4 inline-block px-4 py-2 text-sm font-medium text-on-action bg-action rounded-md"
        >
          Start onboarding
        </Link>
      </div>
    );
  }

  if (error) {
    return (
      <div role="alert" className="p-4 text-sm text-red-700 bg-red-50 rounded-md">
        {error}
      </div>
    );
  }

  return (
    <div className="space-y-6">
      <h1 className="text-2xl font-bold text-gray-900">Dashboard</h1>

      <section
        aria-label="Quick stats"
        className="grid gap-4 grid-cols-1 sm:grid-cols-2 lg:grid-cols-4"
      >
        <StatCard label="Total events" value={summary?.totalEvents.toLocaleString() ?? '—'} />
        <StatCard label="Total runs" value={stats?.totalRuns.toLocaleString() ?? '—'} />
        <StatCard
          label="Success rate"
          value={
            stats ? `${Math.round(stats.successRate * 100)}%` : '—'
          }
        />
        <StatCard
          label="Avg duration"
          value={stats ? duration(stats.avgDurationSeconds) : '—'}
        />
      </section>

      <section aria-label="Recent runs">
        <h2 className="text-lg font-medium text-gray-900 mb-2">Recent runs</h2>
        {runs === null ? (
          <p className="text-sm text-gray-500">Loading…</p>
        ) : runs.runs.length === 0 ? (
          <p className="text-sm text-gray-500">No runs yet.</p>
        ) : (
          <ul className="divide-y divide-gray-200 bg-white rounded-md border border-gray-200">
            {runs.runs.map((run) => (
              <li key={run.id} className="p-3 flex items-center justify-between">
                <div>
                  <div className="text-sm font-medium text-gray-900">{run.definitionName ? words(run.definitionName) : 'Workflow run'}</div>
                  <RunState status={run.status} />
                </div>
                <div className="text-xs text-gray-500">
                  <When at={run.createdAt} />
                </div>
              </li>
            ))}
          </ul>
        )}
      </section>
    </div>
  );
}

const RUN_STATES: Record<string, { sign: string; look: string }> = {
  completed: { sign: '✓', look: 'text-green-700' },
  failed: { sign: '✕', look: 'font-semibold text-red-700 bg-red-50 border border-red-300 rounded px-1.5' },
  cancelled: { sign: '–', look: 'text-gray-500' },
  pending: { sign: '○', look: 'text-gray-500' },
};

/** A sign and a word, so that a failed run stands out without colour too. */
function RunState({ status }: { status: string }): JSX.Element {
  const { sign, look } = RUN_STATES[status.toLowerCase()] ?? { sign: '●', look: 'text-blue-700' };
  return (
    <span data-testid="run-state" className={`mt-0.5 inline-block text-xs ${look}`}>
      <span aria-hidden="true">{sign}</span> {status.toLowerCase() === 'pending' ? 'Waiting to start' : words(status)}
    </span>
  );
}

/** 742 → "12 min 22 s". */
function duration(seconds: number): string {
  const s = Math.round(seconds);
  if (s < 60) return `${s} s`;
  const m = Math.floor(s / 60);
  return m < 60 ? `${m} min ${s % 60} s` : `${Math.floor(m / 60)} h ${m % 60} min`;
}

function StatCard({
  label,
  value,
}: {
  label: string;
  value: string | number;
}): JSX.Element {
  return (
    <div className="bg-white rounded-md border border-gray-200 p-4">
      <div className="text-xs text-gray-500">{label}</div>
      <div className="mt-1 text-2xl font-bold text-gray-900">{value}</div>
    </div>
  );
}
