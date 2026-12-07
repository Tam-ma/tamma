/**
 * Knowledge Base Monitor (Story 23-9). Read-only health view over the
 * `/api/kb/*` proxy: index freshness, vector store, RAG pipeline and MCP
 * connections. Management (re-index, collections, RAG config) stays on the
 * Knowledge Base dashboard.
 */

import { useCallback, useEffect, type JSX } from 'react';
import { Link } from 'react-router-dom';
import { MonitoringLayout } from '../../components/monitoring/MonitoringLayout.js';
import { MetricGrid } from '../../components/monitoring/MetricGrid.js';
import { MetricCard } from '../../components/monitoring/MetricCard.js';
import { StatusBadge, type StatusKind } from '../../components/monitoring/StatusBadge.js';
import { ErrorBanner } from '../../components/monitoring/ErrorBanner.js';
import { useAutoRefresh } from '../../hooks/monitoring/useAutoRefresh.js';
import { useKnowledgeBaseHealth } from '../../hooks/monitoring/useKnowledgeBaseHealth.js';
import { getMonitoringNavItem } from './monitoring-nav.js';

const NAV = getMonitoringNavItem('/monitoring/knowledge-base');

function formatBytes(bytes: number): string {
  if (bytes >= 1073741824) return `${(bytes / 1073741824).toFixed(1)} GB`;
  if (bytes >= 1048576) return `${(bytes / 1048576).toFixed(1)} MB`;
  if (bytes >= 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${bytes} B`;
}

function mcpStatusKind(status: string): StatusKind {
  if (status === 'connected') return 'healthy';
  if (status === 'starting') return 'info';
  if (status === 'error') return 'down';
  return 'unknown';
}

export function KnowledgeBaseMonitorPage(): JSX.Element {
  const { summary, loading, lastUpdated, load } = useKnowledgeBaseHealth();
  const trigger = useCallback(() => {
    void load();
  }, [load]);
  const autoRefresh = useAutoRefresh(trigger, { storageKey: NAV.storageKey, defaultInterval: null });

  useEffect(() => {
    trigger();
  }, [trigger]);

  const index = summary?.index ?? null;
  const vector = summary?.vector ?? null;
  const rag = summary?.rag ?? null;
  const servers = summary?.mcpServers ?? null;
  const unavailable = summary?.unavailable ?? [];

  return (
    <MonitoringLayout
      title={NAV.label}
      description={NAV.description}
      loading={loading}
      lastUpdated={lastUpdated}
      onRefresh={trigger}
      autoRefreshInterval={autoRefresh.interval}
      onAutoRefreshChange={autoRefresh.setInterval}
      showTimeRange={false}
      actions={<Link to="/dashboard">Manage knowledge base</Link>}
    >
      {unavailable.length > 0 && (
        <ErrorBanner
          title="Knowledge base partly unavailable"
          message={`No answer from: ${unavailable.join(', ')}.`}
          onRetry={trigger}
        />
      )}
      <MetricGrid columns={4}>
        <MetricCard
          label="Index"
          value={index ? index.status : '—'}
          tone={index?.status === 'error' ? 'red' : index ? 'green' : 'gray'}
          hint={
            index
              ? `${index.filesIndexed} files, ${index.chunks} chunks · last indexed ${
                  index.lastIndexed ? new Date(index.lastIndexed).toLocaleString() : 'never'
                }`
              : ''
          }
        />
        <MetricCard
          label="Vectors"
          value={vector ? vector.totalVectors : '—'}
          tone={vector?.status === 'ready' ? 'green' : vector ? 'yellow' : 'gray'}
          hint={
            vector
              ? vector.status === 'ready'
                ? `${vector.collections} collections · ${formatBytes(vector.totalBytes)}`
                : 'Vector store not configured'
              : ''
          }
        />
        <MetricCard
          label="RAG avg latency"
          value={rag ? Math.round(rag.avgLatencyMs) : '—'}
          unit={rag ? 'ms' : ''}
          hint={rag ? `${rag.queries} queries · ${Math.round(rag.cacheHitRate * 100)}% cache hits` : ''}
        />
        <MetricCard
          label="MCP servers"
          value={servers ? servers.filter((s) => s.status === 'connected').length : '—'}
          hint={servers ? `connected of ${servers.length}` : ''}
        />
      </MetricGrid>
      {index?.error && <p role="alert">Index error: {index.error}</p>}
      {servers && servers.length > 0 && (
        <ul aria-label="MCP servers">
          {servers.map((s) => (
            <li key={s.name}>
              <StatusBadge status={mcpStatusKind(s.status)} label={s.status} /> {s.name} ({s.transport},{' '}
              {s.toolCount} tools)
            </li>
          ))}
        </ul>
      )}
    </MonitoringLayout>
  );
}
