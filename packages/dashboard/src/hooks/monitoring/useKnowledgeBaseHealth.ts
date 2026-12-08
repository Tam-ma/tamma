/**
 * Story 23-9 — Knowledge Base monitor data. Reads the C# `/api/kb/*` proxy
 * over the intelligence sidecar. The proxy answers a sidecar failure with
 * HTTP 200 and `{ "degraded": true, ... }`, so every source is checked for
 * that envelope and for its real shape before it is used.
 */

import { useCallback, useState } from 'react';

const API_BASE = import.meta.env.VITE_API_BASE_URL ?? '';

export interface KbIndexHealth {
  status: 'idle' | 'indexing' | 'error';
  filesIndexed: number;
  chunks: number;
  lastIndexed: string | null;
  progress?: number;
  error?: string;
}

export interface KbVectorHealth {
  status: 'ready' | 'not_configured';
  collections: number;
  totalVectors: number;
  totalBytes: number;
  dimensions: number;
}

export interface KbRagHealth {
  queries: number;
  avgLatencyMs: number;
  cacheHitRate: number;
}

export interface KbMcpServer {
  name: string;
  status: string;
  transport: string;
  toolCount: number;
}

export interface KbHealthSummary {
  /** Sources that answered degraded, failed or returned an unexpected shape. */
  unavailable: string[];
  index: KbIndexHealth | null;
  vector: KbVectorHealth | null;
  rag: KbRagHealth | null;
  mcpServers: KbMcpServer[] | null;
}

type Json = Record<string, unknown>;

function isObject(v: unknown): v is Json {
  return typeof v === 'object' && v !== null && !Array.isArray(v);
}

function num(v: unknown): number {
  return typeof v === 'number' && Number.isFinite(v) ? v : 0;
}

function str(v: unknown): string | undefined {
  return typeof v === 'string' ? v : undefined;
}

function isDegraded(v: unknown): boolean {
  return isObject(v) && v['degraded'] === true;
}

async function fetchSource(path: string): Promise<unknown> {
  const res = await fetch(`${API_BASE}/api/kb${path}`, {
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  const body: unknown = await res.json();
  if (isDegraded(body)) throw new Error('degraded');
  return body;
}

/** Pure merge of the six sources; exported for tests. */
export function buildKbHealth(results: {
  indexStatus: unknown;
  indexStats: unknown;
  vectorStatus: unknown;
  vectorStats: unknown;
  ragMetrics: unknown;
  mcpServers: unknown;
}): KbHealthSummary {
  const unavailable: string[] = [];
  const { indexStatus, indexStats, vectorStatus, vectorStats, ragMetrics, mcpServers } = results;

  let index: KbIndexHealth | null = null;
  if (isObject(indexStatus) && typeof indexStatus['status'] === 'string') {
    const s = indexStatus['status'];
    const stats = isObject(indexStats) ? indexStats : {};
    index = {
      status: s === 'indexing' || s === 'error' ? s : 'idle',
      filesIndexed: num(stats['documents'] ?? indexStatus['indexed']),
      chunks: num(stats['chunks']),
      lastIndexed: str(stats['lastIndexed']) ?? str(indexStatus['lastRun']) ?? null,
      ...(typeof indexStatus['progress'] === 'number' ? { progress: indexStatus['progress'] } : {}),
      ...(typeof indexStatus['error'] === 'string' ? { error: indexStatus['error'] } : {}),
    };
  } else {
    unavailable.push('index');
  }

  let vector: KbVectorHealth | null = null;
  if (isObject(vectorStatus) && typeof vectorStatus['status'] === 'string') {
    const stats = isObject(vectorStats) ? vectorStats : {};
    vector = {
      status: vectorStatus['status'] === 'ready' ? 'ready' : 'not_configured',
      collections: num(vectorStatus['collections']),
      totalVectors: num(stats['totalVectors']),
      totalBytes: num(stats['totalBytes']),
      dimensions: num(stats['dimensions']),
    };
  } else {
    unavailable.push('vector store');
  }

  let rag: KbRagHealth | null = null;
  if (isObject(ragMetrics) && 'avgLatencyMs' in ragMetrics) {
    rag = {
      queries: num(ragMetrics['queries']),
      avgLatencyMs: num(ragMetrics['avgLatencyMs']),
      cacheHitRate: num(ragMetrics['cacheHitRate']),
    };
  } else {
    unavailable.push('RAG');
  }

  let servers: KbMcpServer[] | null = null;
  if (Array.isArray(mcpServers)) {
    servers = mcpServers.filter(isObject).map((s) => ({
      name: str(s['name']) ?? '(unnamed)',
      status: str(s['status']) ?? 'unknown',
      transport: str(s['transport']) ?? '',
      toolCount: num(s['toolCount']),
    }));
  } else {
    unavailable.push('MCP');
  }

  return { unavailable, index, vector, rag, mcpServers: servers };
}

export interface UseKnowledgeBaseHealthResult {
  summary: KbHealthSummary | null;
  loading: boolean;
  lastUpdated: Date | null;
  load: () => Promise<void>;
}

export function useKnowledgeBaseHealth(): UseKnowledgeBaseHealthResult {
  const [summary, setSummary] = useState<KbHealthSummary | null>(null);
  const [loading, setLoading] = useState(false);
  const [lastUpdated, setLastUpdated] = useState<Date | null>(null);

  const load = useCallback(async () => {
    setLoading(true);
    const paths = [
      '/index/status',
      '/index/stats',
      '/vector-db/status',
      '/vector-db/stats',
      '/rag/metrics',
      '/mcp/servers',
    ] as const;
    const settled = await Promise.allSettled(paths.map((p) => fetchSource(p)));
    const value = (i: number): unknown => {
      const r = settled[i]!;
      return r.status === 'fulfilled' ? r.value : undefined;
    };
    setSummary(
      buildKbHealth({
        indexStatus: value(0),
        indexStats: value(1),
        vectorStatus: value(2),
        vectorStats: value(3),
        ragMetrics: value(4),
        mcpServers: value(5),
      }),
    );
    setLastUpdated(new Date());
    setLoading(false);
  }, []);

  return { summary, loading, lastUpdated, load };
}
