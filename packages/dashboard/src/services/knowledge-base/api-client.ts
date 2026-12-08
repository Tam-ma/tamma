/**
 * Knowledge Base API Client
 *
 * Typed HTTP client for communicating with the Knowledge Base Management API.
 */

import type {
  IndexStatus,
  IndexHistoryEntry,
  IndexConfig,
  TriggerIndexRequest,
  CollectionInfo,
  CollectionStatsInfo,
  VectorSearchRequest,
  VectorSearchResult,
  StorageUsage,
  CreateCollectionRequest,
  RAGConfigInfo,
  RAGMetricsInfo,
  RAGTestRequest,
  RAGTestResult,
  MCPServerInfo,
  MCPServerLog,
  ContextTestRequest,
  ContextTestResult,
  ContextFeedbackRequest,
  UsageAnalytics,
  QualityAnalytics,
  CostAnalytics,
} from '@tamma/shared';

const API_BASE = import.meta.env.VITE_API_BASE_URL ?? '/api';

/*
 * The dashboard reads the intelligence-server sidecar through the C# /api/kb
 * proxy, which returns the sidecar's bodies verbatim (see
 * packages/intelligence-server/src/services/*Service.ts). The sidecar's field
 * names differ from the dashboard's view types, so every read goes through an
 * adapter below. When the sidecar is down the proxy answers 200 with
 * `{ degraded: true, results: [] }`; fetchJSON turns that into an error so a
 * read never shows zeros as healthy and a write never looks saved. Adapters
 * still treat a missing field as zero / empty instead of trusting the shape.
 */

export const KB_UNAVAILABLE = 'The Knowledge Base service is unavailable';

type Json = Record<string, unknown>;

async function fetchJSON<T>(url: string, options?: RequestInit): Promise<T> {
  const response = await fetch(`${API_BASE}${url}`, {
    ...options,
    headers: { 'Content-Type': 'application/json', ...options?.headers },
    credentials: 'include',
  });

  if (!response.ok) {
    const error = await response.json().catch(() => ({ error: response.statusText }));
    throw new Error((error as Record<string, string>).error ?? `HTTP ${response.status}`);
  }

  const body: unknown = await response.json();
  if (body !== null && typeof body === 'object' && (body as Json)['degraded'] === true) {
    throw new Error(KB_UNAVAILABLE);
  }
  return body as T;
}

function obj(value: unknown): Json {
  return value !== null && typeof value === 'object' && !Array.isArray(value) ? (value as Json) : {};
}

function num(value: unknown): number {
  return typeof value === 'number' && Number.isFinite(value) ? value : 0;
}

function str(value: unknown, fallback = ''): string {
  return typeof value === 'string' ? value : fallback;
}

function list(value: unknown): Json[] {
  return Array.isArray(value) ? value.map(obj) : [];
}

function unsupported(what: string): never {
  throw new Error(`${what} is not supported by the Knowledge Base service`);
}

function periodQuery(start?: string, end?: string): string {
  const params = new URLSearchParams();
  if (start) params.set('start', start);
  if (end) params.set('end', end);
  const q = params.toString();
  return q ? `?${q}` : '';
}

function resolvedPeriod(start?: string, end?: string): { start: string; end: string } {
  const now = new Date().toISOString();
  return { start: start ?? now, end: end ?? now };
}

// === Adapters (sidecar body → dashboard view type) ===

export function toIndexStatus(statusBody: unknown, statsBody: unknown): IndexStatus {
  const s = obj(statusBody);
  const stats = obj(statsBody);
  const raw = str(s['status'], 'idle');
  const status: IndexStatus['status'] = raw === 'indexing' || raw === 'error' ? raw : 'idle';
  const out: IndexStatus = {
    status,
    filesIndexed: num(s['indexed']) || num(stats['documents']),
    chunksCreated: num(stats['chunks']),
    lastRun: str(s['lastRun']) || str(stats['lastIndexed']) || null,
  };
  if (typeof s['progress'] === 'number') out.progress = s['progress'];
  if (typeof s['currentFile'] === 'string') out.currentFile = s['currentFile'];
  if (typeof s['error'] === 'string') out.error = s['error'];
  return out;
}

export function toIndexConfig(body: unknown): IndexConfig | null {
  const c = obj(body);
  if (!Array.isArray(c['includePatterns'])) return null;
  return {
    includePatterns: c['includePatterns'] as string[],
    excludePatterns: Array.isArray(c['excludePatterns']) ? (c['excludePatterns'] as string[]) : [],
    chunkingConfig: obj(c['chunkingConfig']) as unknown as IndexConfig['chunkingConfig'],
    embeddingConfig: obj(c['embeddingConfig']) as unknown as IndexConfig['embeddingConfig'],
    triggerConfig: obj(c['triggerConfig']) as unknown as IndexConfig['triggerConfig'],
  };
}

export function toCollections(body: unknown): CollectionInfo[] {
  return list(body).map((c) => ({
    name: str(c['name']),
    vectorCount: num(c['vectorCount']),
    dimensions: num(c['dimensions']),
    storageBytes: num(c['storageBytes']),
    createdAt: str(c['createdAt']),
    lastModified: str(c['lastModified']),
  }));
}

export function toRagConfig(body: unknown): RAGConfigInfo | null {
  const c = obj(body);
  if (!c['sources'] || !c['ranking'] || !c['assembly'] || !c['caching']) return null;
  return {
    sources: obj(c['sources']) as unknown as RAGConfigInfo['sources'],
    ranking: obj(c['ranking']) as unknown as RAGConfigInfo['ranking'],
    assembly: obj(c['assembly']) as unknown as RAGConfigInfo['assembly'],
    caching: obj(c['caching']) as unknown as RAGConfigInfo['caching'],
  };
}

export function toRagMetrics(body: unknown): RAGMetricsInfo {
  const m = obj(body);
  return {
    totalQueries: num(m['queries']),
    avgLatencyMs: num(m['avgLatencyMs']),
    cacheHitRate: num(m['cacheHitRate']),
    avgTokensRetrieved: num(m['avgTokensRetrieved']),
    sourceBreakdown: {},
  };
}

export function toRagTestResult(body: unknown, startedAt: number): RAGTestResult {
  const r = obj(body);
  const sources = list(r['sources']);
  const chunks = sources.map((c, i) => ({
    id: `${str(r['queryId'], 'q')}-${i}`,
    content: str(c['content']),
    source: str(c['source']),
    score: num(c['score']),
    metadata: obj(c['metadata']) as RAGTestResult['chunks'][number]['metadata'],
  }));
  // The sidecar reports no token counts; estimate ~4 characters per token so the
  // per-source bars have a real share (and never divide by zero).
  const bySource = new Map<string, { count: number; total: number; tokens: number }>();
  for (const c of chunks) {
    const agg = bySource.get(c.source) ?? { count: 0, total: 0, tokens: 0 };
    bySource.set(c.source, {
      count: agg.count + 1,
      total: agg.total + c.score,
      tokens: agg.tokens + estimateTokens(c.content),
    });
  }
  const attributions = [...bySource].map(([source, agg]) => ({
    source,
    count: agg.count,
    avgScore: agg.count > 0 ? agg.total / agg.count : 0,
    tokensUsed: agg.tokens,
  }));
  return {
    queryId: str(r['queryId']),
    chunks,
    assembledContext: str(r['answer']),
    tokenCount: Math.max(1, attributions.reduce((sum, a) => sum + a.tokensUsed, 0)),
    latencyMs: num(r['latencyMs']) || Date.now() - startedAt,
    sources: attributions,
  };
}

function estimateTokens(text: string): number {
  return Math.max(1, Math.ceil(text.length / 4));
}

export function toMcpServers(body: unknown): MCPServerInfo[] {
  return list(body).map(toMcpServer);
}

function toMcpServer(s: Json): MCPServerInfo {
  const transport: MCPServerInfo['transport'] = s['transport'] === 'stdio' ? 'stdio' : 'sse';
  const rawStatus = str(s['status'], 'disconnected');
  const status: MCPServerInfo['status'] =
    rawStatus === 'connected' || rawStatus === 'error' || rawStatus === 'starting' ? rawStatus : 'disconnected';
  const name = str(s['name']);
  const config: MCPServerInfo['config'] = { name, transport, enabled: true };
  if (typeof s['url'] === 'string') config.url = s['url'];
  const out: MCPServerInfo = {
    name,
    status,
    transport,
    toolCount: num(s['toolCount']),
    resourceCount: num(s['resourceCount']),
    config,
  };
  if (typeof s['error'] === 'string') out.error = s['error'];
  return out;
}

export function toUsageAnalytics(body: unknown, start?: string, end?: string): UsageAnalytics {
  const daily = list(obj(body)['daily']);
  return {
    period: resolvedPeriod(start, end),
    totalQueries: daily.reduce((sum, d) => sum + num(d['queries']), 0),
    totalTokensRetrieved: daily.reduce((sum, d) => sum + num(d['tokens']), 0),
    avgLatencyMs: 0,
    sourceBreakdown: {},
  };
}

export function toCostAnalytics(body: unknown, start?: string, end?: string): CostAnalytics {
  const c = obj(body);
  const period = obj(c['period']);
  return {
    period: {
      start: str(period['start']) || resolvedPeriod(start, end).start,
      end: str(period['end']) || resolvedPeriod(start, end).end,
    },
    totalCostUsd: num(c['totalCost']),
    embeddingCostUsd: 0,
    indexingCostUsd: 0,
    breakdown: list(c['breakdown']).map((b) => ({
      category: str(b['category']),
      costUsd: num(b['costUsd']),
      units: 0,
      unitCostUsd: 0,
    })),
  };
}

// === Index Management ===

export const indexApi = {
  getStatus: async (): Promise<IndexStatus> => {
    const [status, stats] = await Promise.all([
      fetchJSON<unknown>('/kb/index/status'),
      fetchJSON<unknown>('/kb/index/stats').catch(() => null),
    ]);
    return toIndexStatus(status, stats);
  },

  triggerIndex: (request?: TriggerIndexRequest) =>
    fetchJSON<{ message: string }>('/kb/index/trigger', {
      method: 'POST',
      body: JSON.stringify(request ?? {}),
    }),

  /** The sidecar has no cancel; clearing stops the indexer and resets its status. */
  cancelIndex: () =>
    fetchJSON<{ message: string }>('/kb/index', {
      method: 'DELETE',
    }),

  /** The sidecar keeps no run history. */
  getHistory: async (_limit = 20): Promise<IndexHistoryEntry[]> => [],

  getConfig: async (): Promise<IndexConfig | null> => toIndexConfig(await fetchJSON<unknown>('/kb/index/config')),

  updateConfig: async (config: Partial<IndexConfig>): Promise<IndexConfig | null> =>
    toIndexConfig(
      await fetchJSON<unknown>('/kb/index/config', {
        method: 'PUT',
        body: JSON.stringify(config),
      }),
    ),
};

// === Vector Database ===

export const vectorDBApi = {
  listCollections: async (): Promise<CollectionInfo[]> =>
    toCollections(await fetchJSON<unknown>('/kb/vector-db/collections')),

  createCollection: async (_request: CreateCollectionRequest): Promise<{ message: string }> =>
    unsupported('Creating a collection'),

  /** Built from the collection list; the sidecar has no per-collection stats route. */
  getCollectionStats: async (name: string): Promise<CollectionStatsInfo> => {
    const found = (await vectorDBApi.listCollections()).find((c) => c.name === name);
    return {
      name,
      vectorCount: found?.vectorCount ?? 0,
      dimensions: found?.dimensions ?? 0,
      storageBytes: found?.storageBytes ?? 0,
      queryMetrics: { totalQueries: 0, avgLatencyMs: 0, p95LatencyMs: 0, p99LatencyMs: 0, queriesPerMinute: 0 },
    };
  },

  /** The proxy does not forward collection deletes (tenant purge is internal). */
  deleteCollection: async (_name: string): Promise<{ message: string }> => unsupported('Deleting a collection'),

  /** The proxy scopes the search to the caller's tenant collection. */
  search: async (request: VectorSearchRequest): Promise<VectorSearchResult[]> => {
    const body = obj(
      await fetchJSON<unknown>('/kb/vector-db/search', {
        method: 'POST',
        body: JSON.stringify(request),
      }),
    );
    return list(body['results']).map((r) => ({
      id: str(r['id']),
      score: num(r['score']),
      content: str(r['content']),
      metadata: obj(r['metadata']),
    }));
  },

  getStorageUsage: async (): Promise<StorageUsage> => {
    const collections = await vectorDBApi.listCollections();
    return {
      totalBytes: collections.reduce((sum, c) => sum + c.storageBytes, 0),
      byCollection: Object.fromEntries(collections.map((c) => [c.name, c.storageBytes])),
    };
  },
};

// === RAG Pipeline ===

export const ragApi = {
  getConfig: async (): Promise<RAGConfigInfo | null> => toRagConfig(await fetchJSON<unknown>('/kb/rag/config')),

  updateConfig: async (config: Partial<RAGConfigInfo>): Promise<RAGConfigInfo | null> =>
    toRagConfig(
      await fetchJSON<unknown>('/kb/rag/config', {
        method: 'PUT',
        body: JSON.stringify(config),
      }),
    ),

  getMetrics: async (): Promise<RAGMetricsInfo> => toRagMetrics(await fetchJSON<unknown>('/kb/rag/metrics')),

  testQuery: async (request: RAGTestRequest): Promise<RAGTestResult> => {
    const startedAt = Date.now();
    const body = await fetchJSON<unknown>('/kb/rag/query', {
      method: 'POST',
      body: JSON.stringify(request),
    });
    return toRagTestResult(body, startedAt);
  },
};

// === MCP Servers ===

export const mcpApi = {
  listServers: async (): Promise<MCPServerInfo[]> => toMcpServers(await fetchJSON<unknown>('/kb/mcp/servers')),

  getServerStatus: async (name: string): Promise<MCPServerInfo> =>
    toMcpServer(obj(await fetchJSON<unknown>(`/kb/mcp/servers/${encodeURIComponent(name)}`))),

  startServer: (name: string) =>
    fetchJSON<{ message: string }>(`/kb/mcp/servers/${encodeURIComponent(name)}/start`, {
      method: 'POST',
    }),

  stopServer: (name: string) =>
    fetchJSON<{ message: string }>(`/kb/mcp/servers/${encodeURIComponent(name)}/stop`, {
      method: 'POST',
    }),

  /** The sidecar has no restart; stop then start. */
  restartServer: async (name: string): Promise<{ message: string }> => {
    await mcpApi.stopServer(name);
    return mcpApi.startServer(name);
  },

  /** The sidecar does not expose server logs. */
  getServerLogs: async (_name: string, _limit = 100): Promise<MCPServerLog[]> => [],
};

// === Context Testing ===

export const contextApi = {
  testContext: async (_request: ContextTestRequest): Promise<ContextTestResult> => unsupported('Context testing'),

  /** The sidecar takes one helpful/not-helpful verdict per request. */
  submitFeedback: (feedback: ContextFeedbackRequest) => {
    const notes = feedback.feedback
      .map((f) => f.comment)
      .filter((c): c is string => typeof c === 'string' && c.length > 0)
      .join('\n');
    return fetchJSON<{ message: string }>('/kb/context/feedback', {
      method: 'POST',
      body: JSON.stringify({
        requestId: feedback.requestId,
        helpful: feedback.feedback.every((f) => f.rating !== 'irrelevant'),
        ...(notes ? { notes } : {}),
      }),
    });
  },

  /** The sidecar's history rows carry no context body, so there is nothing to show. */
  getHistory: async (_limit = 10): Promise<ContextTestResult[]> => [],
};

// === Analytics ===

export const analyticsApi = {
  getUsageAnalytics: async (start?: string, end?: string): Promise<UsageAnalytics> =>
    toUsageAnalytics(await fetchJSON<unknown>(`/kb/analytics/usage${periodQuery(start, end)}`), start, end),

  /** The sidecar records no relevance feedback analytics. */
  getQualityAnalytics: async (_start?: string, _end?: string): Promise<QualityAnalytics | null> => null,

  getCostAnalytics: async (start?: string, end?: string): Promise<CostAnalytics> =>
    toCostAnalytics(await fetchJSON<unknown>(`/kb/analytics/costs${periodQuery(start, end)}`), start, end),
};
