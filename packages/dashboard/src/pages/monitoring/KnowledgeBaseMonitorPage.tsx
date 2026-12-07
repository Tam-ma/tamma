/**
 * Knowledge Base Monitor (Story 23-9). Read-only health view over the
 * existing `/api/kb/*` endpoints: index freshness, vector counts, storage,
 * RAG pipeline metrics and MCP connections. Management (re-index, collection
 * changes, RAG config) stays on the Knowledge Base dashboard.
 */

import { useCallback, useEffect, type JSX } from 'react';
import { Link } from 'react-router-dom';
import { MonitoringLayout } from '../../components/monitoring/MonitoringLayout.js';
import { ErrorBanner } from '../../components/monitoring/ErrorBanner.js';
import { QuickStatusPanel } from '../../components/knowledge-base/dashboard/QuickStatusPanel.js';
import { StorageMetrics } from '../../components/knowledge-base/vector-db/StorageMetrics.js';
import { useIndexStatus } from '../../hooks/knowledge-base/useIndexStatus.js';
import { useVectorDB } from '../../hooks/knowledge-base/useVectorDB.js';
import { useRAGConfig } from '../../hooks/knowledge-base/useRAGConfig.js';
import { useMCPServers } from '../../hooks/knowledge-base/useMCPServers.js';
import { getMonitoringNavItem } from './monitoring-nav.js';

const NAV = getMonitoringNavItem('/monitoring/knowledge-base');

export function KnowledgeBaseMonitorPage(): JSX.Element {
  const index = useIndexStatus();
  const vectorDB = useVectorDB();
  const rag = useRAGConfig();
  const mcp = useMCPServers();

  const refresh = useCallback(() => {
    void vectorDB.loadCollections();
    void vectorDB.loadStorageUsage();
    void rag.loadMetrics();
    void mcp.loadServers();
  }, [vectorDB, rag, mcp]);

  useEffect(() => {
    refresh();
  }, []); // eslint-disable-line react-hooks/exhaustive-deps

  const error = index.error ?? vectorDB.error ?? rag.error ?? mcp.error;
  const vectorCount = vectorDB.collections.reduce((sum, c) => sum + c.vectorCount, 0);

  return (
    <MonitoringLayout
      title={NAV.label}
      description={NAV.description}
      loading={vectorDB.loading || mcp.loading}
      onRefresh={refresh}
      showTimeRange={false}
      actions={<Link to="/dashboard">Manage knowledge base</Link>}
    >
      {error && <ErrorBanner title="Knowledge base unavailable" message={error} onRetry={refresh} />}
      <QuickStatusPanel
        indexStatus={index.status}
        vectorCount={vectorCount}
        ragMetrics={rag.metrics}
        mcpServers={mcp.servers}
      />
      <p data-testid="kb-index-freshness">
        Last indexed: {index.status?.lastRun ? new Date(index.status.lastRun).toLocaleString() : 'never'}
      </p>
      {vectorDB.storageUsage && <StorageMetrics usage={vectorDB.storageUsage} />}
    </MonitoringLayout>
  );
}
