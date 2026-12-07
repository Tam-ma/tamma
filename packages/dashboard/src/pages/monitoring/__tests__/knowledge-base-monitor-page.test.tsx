// @vitest-environment jsdom
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { KnowledgeBaseMonitorPage } from '../KnowledgeBaseMonitorPage.js';
import { buildKbHealth } from '../../../hooks/monitoring/useKnowledgeBaseHealth.js';

function json(body: unknown, status = 200): Response {
  return { ok: status < 400, status, json: async () => body } as unknown as Response;
}

// Shapes returned by packages/intelligence-server via the C# /api/kb proxy.
const HEALTHY: Record<string, unknown> = {
  '/api/kb/index/status': { status: 'idle', indexed: 12, pending: 0, lastRun: '2026-12-01T10:00:00.000Z' },
  '/api/kb/index/stats': { documents: 12, chunks: 340, lastIndexed: '2026-12-01T10:00:00.000Z' },
  '/api/kb/vector-db/status': { status: 'ready', collections: 2 },
  '/api/kb/vector-db/stats': { totalVectors: 340, dimensions: 768, totalBytes: 2048 },
  '/api/kb/rag/metrics': { queries: 10, avgLatencyMs: 42.4, cacheHitRate: 0.5, avgTokensRetrieved: 0 },
  '/api/kb/mcp/servers': [{ name: 'fs', status: 'connected', transport: 'stdio', toolCount: 3, resourceCount: 0 }],
};

// What the C# proxy returns (HTTP 200) when the sidecar is down.
const DEGRADED = { degraded: true, results: [] };

function stubFetch(routes: (url: string) => Response) {
  const fn = vi.fn((url: string) => Promise.resolve(routes(url)));
  vi.stubGlobal('fetch', fn);
  return fn;
}

function renderPage() {
  return render(
    <MemoryRouter initialEntries={['/monitoring/knowledge-base']}>
      <KnowledgeBaseMonitorPage />
    </MemoryRouter>,
  );
}

describe('KnowledgeBaseMonitorPage', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('shows index freshness, vectors, RAG and MCP health from the real shapes', async () => {
    stubFetch((url) => {
      const body = HEALTHY[url];
      if (body === undefined) throw new Error(`unexpected URL ${url}`);
      return json(body);
    });
    renderPage();

    expect(await screen.findByText(/12 files, 340 chunks/)).toBeInTheDocument();
    expect(screen.getByText('340')).toBeInTheDocument();
    expect(screen.getByText(/2 collections · 2.0 KB/)).toBeInTheDocument();
    expect(screen.getByText(/10 queries · 50% cache hits/)).toBeInTheDocument();
    expect(screen.getByRole('list', { name: 'MCP servers' })).toHaveTextContent('fs');
    expect(screen.getByRole('link', { name: 'Manage knowledge base' })).toHaveAttribute('href', '/dashboard');
    expect(screen.queryByText(/partly unavailable/)).not.toBeInTheDocument();
  });

  it('shows a banner, not a crash, when the proxy answers with the degraded envelope', async () => {
    stubFetch(() => json(DEGRADED));
    renderPage();

    expect(await screen.findByText(/Knowledge base partly unavailable/)).toBeInTheDocument();
    expect(screen.getByText(/index, vector store, RAG, MCP/)).toBeInTheDocument();
  });

  it('clears the banner when a retry succeeds', async () => {
    let down = true;
    stubFetch((url) => (down ? json(DEGRADED) : json(HEALTHY[url])));
    renderPage();

    expect(await screen.findByText(/partly unavailable/)).toBeInTheDocument();
    down = false;
    fireEvent.click(screen.getByRole('button', { name: /retry/i }));
    await waitFor(() => expect(screen.queryByText(/partly unavailable/)).not.toBeInTheDocument());
    expect(screen.getByText(/12 files, 340 chunks/)).toBeInTheDocument();
  });
});

describe('buildKbHealth', () => {
  it('reports only the sources that failed', () => {
    const s = buildKbHealth({
      indexStatus: HEALTHY['/api/kb/index/status'],
      indexStats: undefined,
      vectorStatus: { status: 'not_configured' },
      vectorStats: undefined,
      ragMetrics: undefined,
      mcpServers: [],
    });
    expect(s.unavailable).toEqual(['RAG']);
    expect(s.index?.filesIndexed).toBe(12);
    expect(s.vector?.status).toBe('not_configured');
    expect(s.mcpServers).toEqual([]);
  });
});
