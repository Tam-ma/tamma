/**
 * Security & Access Audit page.
 *
 * Issue #439 — shows API-key rate-limit violation counts per key for the
 * active tenant over the selected time range. Key ids and short display
 * prefixes only; never a key value. Suspicious-activity detection is not
 * built yet (owner decision pending on #439).
 */

import { useCallback, useEffect, useRef, type JSX, type ReactNode } from 'react';
import { MonitoringLayout } from '../../components/monitoring/MonitoringLayout.js';
import { MetricGrid } from '../../components/monitoring/MetricGrid.js';
import { MetricCard } from '../../components/monitoring/MetricCard.js';
import { DataTable, type DataTableColumn } from '../../components/monitoring/DataTable.js';
import { EmptyState } from '../../components/monitoring/EmptyState.js';
import { ErrorBanner } from '../../components/monitoring/ErrorBanner.js';
import { useAutoRefresh } from '../../hooks/monitoring/useAutoRefresh.js';
import { useTimeRange } from '../../hooks/monitoring/useTimeRange.js';
import {
  useRateLimitViolations,
  type KeyViolationCount,
} from '../../hooks/monitoring/useRateLimitViolations.js';
import { getMonitoringNavItem } from './monitoring-nav.js';

const NAV = getMonitoringNavItem('/monitoring/security');

function formatTime(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString();
}

const KEY_COLUMNS: DataTableColumn<KeyViolationCount>[] = [
  {
    key: 'apiKeyPrefix',
    header: 'Key prefix',
    accessor: (r) => r.apiKeyPrefix ?? '',
    render: (r) => <code className="text-xs">{r.apiKeyPrefix ?? '—'}</code>,
    sortable: true,
  },
  {
    key: 'apiKeyId',
    header: 'Key id',
    accessor: (r) => r.apiKeyId,
    render: (r) => <code className="text-xs">{r.apiKeyId}</code>,
    sortable: true,
  },
  {
    key: 'count',
    header: 'Blocked requests',
    accessor: (r) => r.count,
    render: (r) => r.count.toLocaleString(),
    align: 'right',
    sortable: true,
  },
  {
    key: 'lastSeenAt',
    header: 'Last blocked',
    accessor: (r) => r.lastSeenAt,
    render: (r) => formatTime(r.lastSeenAt),
    sortable: true,
  },
];

function SectionHeading({ children }: { children: ReactNode }): JSX.Element {
  return (
    <h2 className="mb-2 text-sm font-semibold text-gray-700 dark:text-gray-200">{children}</h2>
  );
}

export function SecurityAuditPage(): JSX.Element {
  const { preset, range, setPreset } = useTimeRange('24h');
  const { state, loading, lastUpdated, load } = useRateLimitViolations();

  // Preset ranges slide to "now" on every load (refresh / auto-refresh), so
  // new violations show up; a custom range is used as given.
  const loadRef = useRef<() => void>(() => {});
  useEffect(() => {
    loadRef.current = () => {
      if (preset === 'custom') {
        void load({ start: range.start, end: range.end });
        return;
      }
      const end = new Date();
      const span = range.end.getTime() - range.start.getTime();
      void load({ start: new Date(end.getTime() - span), end });
    };
  }, [load, range, preset]);
  const trigger = useCallback(() => loadRef.current(), []);

  const autoRefresh = useAutoRefresh(trigger, {
    storageKey: NAV.storageKey,
    defaultInterval: null,
  });

  const rangeKey = `${range.start.getTime()}-${range.end.getTime()}`;
  useEffect(() => {
    trigger();
  }, [trigger, preset, rangeKey]);

  const data = state.kind === 'ok' ? state.data : null;

  return (
    <MonitoringLayout
      title={NAV.label}
      description="API-key requests blocked by the per-key rate limit, counted per key for this organization."
      loading={loading}
      lastUpdated={lastUpdated}
      onRefresh={trigger}
      autoRefreshInterval={autoRefresh.interval}
      onAutoRefreshChange={autoRefresh.setInterval}
      timeRange={preset}
      onTimeRangeChange={setPreset}
      showTimeRange
    >
      {state.kind === 'error' && (
        <div className="mb-4">
          <ErrorBanner message={state.message} onRetry={trigger} />
        </div>
      )}

      {data !== null && (
        <MetricGrid columns={2} className="mb-6">
          <MetricCard
            label="Rate-limit violations"
            value={data.total.toLocaleString()}
            hint={data.truncated ? 'Capped — narrow the time range' : 'Blocked requests in range'}
            tone={data.total > 0 ? 'yellow' : 'gray'}
          />
          <MetricCard
            label="Keys affected"
            value={data.keys.length.toLocaleString()}
            tone={data.keys.length > 0 ? 'yellow' : 'gray'}
          />
        </MetricGrid>
      )}

      <section aria-label="Rate-limit violations by key">
        <SectionHeading>Rate-limit violations by API key</SectionHeading>
        {state.kind === 'no-tenant' ? (
          <EmptyState
            title="No active organization"
            description="Rate-limit violations are shown per organization; none is active."
          />
        ) : state.kind === 'forbidden' ? (
          <EmptyState
            title="Restricted"
            description="Viewing rate-limit violations requires an organization admin role."
          />
        ) : data !== null && data.keys.length === 0 ? (
          <EmptyState
            title="No violations"
            description="No API-key requests were blocked by the rate limit in the selected time range."
          />
        ) : data !== null ? (
          <DataTable
            columns={KEY_COLUMNS}
            rows={data.keys}
            getRowId={(r) => r.apiKeyId}
            pageSize={15}
            filterPlaceholder="Filter keys…"
            initialSort={{ key: 'count', direction: 'desc' }}
            emptyTitle="No violations"
          />
        ) : null}
      </section>
    </MonitoringLayout>
  );
}
