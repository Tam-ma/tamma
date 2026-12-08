// @vitest-environment jsdom
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { KnowledgeBaseDashboard } from '../KnowledgeBaseDashboard.js';
import { KB_UNAVAILABLE, toRagTestResult } from '../../../services/knowledge-base/api-client.js';

function json(body: unknown, status = 200): Response {
  return { ok: status < 400, status, statusText: 'x', json: async () => body } as unknown as Response;
}

// Response shapes sent by packages/intelligence-server (services/*Service.ts),
// passed through verbatim by the C# /api/kb proxy.
const SIDECAR: Record<string, unknown> = {
  'GET /api/kb/index/status': { status: 'idle', indexed: 12, pending: 0, lastRun: '2026-12-01T10:00:00.000Z' },
  'GET /api/kb/index/stats': { documents: 12, chunks: 340, lastIndexed: '2026-12-01T10:00:00.000Z' },
  'GET /api/kb/index/config': {
    configured: true,
    includePatterns: ['**/*.ts'],
    excludePatterns: ['**/node_modules/**'],
    chunkingConfig: { maxTokens: 500, overlapTokens: 50, preserveImports: true, groupRelatedCode: true },
    embeddingConfig: { provider: 'ollama', model: 'nomic-embed-text', batchSize: 100 },
    triggerConfig: { gitHooks: false, watchMode: false, schedule: null },
  },
  'GET /api/kb/vector-db/collections': [
    { name: 'tenant_a', vectorCount: 300, dimensions: 768, storageBytes: 2048 },
    { name: 'tenant_b', vectorCount: 40, dimensions: 768, storageBytes: 512 },
  ],
  'GET /api/kb/vector-db/stats': { totalVectors: 340, dimensions: 768, totalBytes: 2560 },
  'GET /api/kb/rag/config': {
    enabled: true,
    sources: {
      vectorDb: { enabled: true, weight: 1, topK: 10 },
      keyword: { enabled: false, weight: 0, topK: 0 },
      docs: { enabled: false, weight: 0, topK: 0 },
      issues: { enabled: false, weight: 0, topK: 0 },
    },
    ranking: { fusionMethod: 'rrf', mmrLambda: 0.7, recencyBoost: 0.1 },
    assembly: { maxTokens: 4000, format: 'xml', includeScores: false },
    caching: { enabled: true, ttlSeconds: 300, maxEntries: 1000 },
  },
  'GET /api/kb/rag/metrics': { queries: 17, avgLatencyMs: 42.4, cacheHitRate: 0.5, avgTokensRetrieved: 120 },
  'GET /api/kb/mcp/servers': [
    { name: 'fs', status: 'connected', transport: 'stdio', toolCount: 3, resourceCount: 0 },
  ],
  'GET /api/kb/analytics/usage': { daily: [{ date: '2026-12-01', queries: 9, tokens: 4500, costUsd: 0.12 }] },
  'GET /api/kb/analytics/costs': {
    totalCost: 0.12,
    breakdown: [{ category: 'nomic-embed-text', costUsd: 0.12, percent: 100 }],
  },
  'GET /api/kb/analytics': { queries: 9, indexedDocs: 0, hitRate: 0, totalTokens: 4500 },
};

function stubSidecar(overrides: Record<string, unknown> = {}) {
  const routes = { ...SIDECAR, ...overrides };
  const fn = vi.fn((url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    const path = url.split('?')[0]!;
    const key = `${method} ${path}`;
    if (key in routes) return Promise.resolve(json(routes[key]));
    return Promise.resolve(json({ error: 'Not Found' }, 404));
  });
  vi.stubGlobal('fetch', fn);
  return fn;
}

describe('KnowledgeBaseDashboard against the intelligence-server response shapes', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('overview shows the indexed file count, vector total, RAG latency and MCP tools', async () => {
    stubSidecar();
    render(<KnowledgeBaseDashboard />);

    // Index chunks (from /index/stats) and the vector total are both 340, not 0.
    await waitFor(() => expect(screen.getAllByText('340')).toHaveLength(2));
    await waitFor(() => expect(screen.getByText('avg: 42ms')).toBeInTheDocument());
    expect(screen.queryByText(/HTTP 404|Not Found/)).not.toBeInTheDocument();
  });

  it('index section shows files indexed from `indexed` and loads without errors', async () => {
    stubSidecar();
    render(<KnowledgeBaseDashboard />);
    fireEvent.click(screen.getByTestId('nav-index'));

    expect(await screen.findByText('Files Indexed')).toBeInTheDocument();
    await waitFor(() => expect(screen.getByText('12')).toBeInTheDocument());
    expect(screen.queryByText(/HTTP 404|Not Found/)).not.toBeInTheDocument();
  });

  it('RAG section renders the metrics without crashing', async () => {
    stubSidecar();
    render(<KnowledgeBaseDashboard />);
    fireEvent.click(screen.getByTestId('nav-rag'));

    expect(await screen.findByText('17')).toBeInTheDocument();
  });

  it('vector DB section loads collections and storage without errors', async () => {
    stubSidecar();
    render(<KnowledgeBaseDashboard />);
    fireEvent.click(screen.getByTestId('nav-vector-db'));

    expect(await screen.findAllByText('tenant_a')).not.toHaveLength(0);
    await waitFor(() => expect(screen.queryByText(/HTTP 404|Not Found/)).not.toBeInTheDocument());
  });

  it('analytics section renders usage and costs without crashing', async () => {
    stubSidecar();
    render(<KnowledgeBaseDashboard />);
    fireEvent.click(screen.getByTestId('nav-analytics'));

    expect((await screen.findAllByText('$0.12')).length).toBeGreaterThan(0);
    expect(screen.getAllByText('9').length).toBeGreaterThan(0);
    expect(screen.queryByText(/HTTP 404|Not Found/)).not.toBeInTheDocument();
  });

  it('sends the session cookie with every request', async () => {
    const fetchFn = stubSidecar();
    render(<KnowledgeBaseDashboard />);
    await waitFor(() => expect(fetchFn).toHaveBeenCalled());
    for (const call of fetchFn.mock.calls) {
      expect((call[1] as RequestInit | undefined)?.credentials).toBe('include');
    }
  });

  it('reports the degraded proxy body as unavailable instead of healthy zeros', async () => {
    const degraded = { degraded: true, results: [] };
    stubSidecar(Object.fromEntries(Object.keys(SIDECAR).map((k) => [k, degraded])));
    render(<KnowledgeBaseDashboard />);

    expect(await screen.findByText(KB_UNAVAILABLE)).toBeInTheDocument();
    expect(screen.queryByText('avg: 0ms')).not.toBeInTheDocument();
    fireEvent.click(screen.getByTestId('nav-rag'));
    expect(await screen.findByRole('heading', { name: 'RAG Pipeline' })).toBeInTheDocument();
    fireEvent.click(screen.getByTestId('nav-analytics'));
    expect(await screen.findByRole('heading', { name: 'Analytics & Reporting' })).toBeInTheDocument();
  });

  it('a config save during an outage shows the error instead of looking saved', async () => {
    stubSidecar({ 'PUT /api/kb/rag/config': { degraded: true, results: [] } });
    render(<KnowledgeBaseDashboard />);
    fireEvent.click(screen.getByTestId('nav-rag'));
    fireEvent.click(await screen.findByRole('button', { name: /save/i }));

    expect(await screen.findByText(KB_UNAVAILABLE)).toBeInTheDocument();
  });
});

describe('toRagTestResult', () => {
  it('gives each source a token share so the bars are real numbers', () => {
    const result = toRagTestResult(
      {
        answer: 'aaaa\n\nbbbbbbbb',
        queryId: 'q1',
        latencyMs: 5,
        sources: [
          { content: 'aaaa', source: 'vector_db', score: 0.9, metadata: {} },
          { content: 'bbbbbbbb', source: 'docs', score: 0.5, metadata: {} },
        ],
      },
      Date.now(),
    );

    expect(result.tokenCount).toBe(3);
    expect(result.sources.map((s) => s.tokensUsed)).toEqual([1, 2]);
    for (const s of result.sources) expect(Number.isFinite(s.tokensUsed / result.tokenCount)).toBe(true);
  });

  it('an empty answer still has a non-zero token count', () => {
    expect(toRagTestResult({ answer: '', sources: [] }, Date.now()).tokenCount).toBe(1);
  });
});
