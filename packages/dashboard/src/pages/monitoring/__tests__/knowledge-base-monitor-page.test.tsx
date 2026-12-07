// @vitest-environment jsdom
import { render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { KnowledgeBaseMonitorPage } from '../KnowledgeBaseMonitorPage.js';

function json(body: unknown, status = 200): Response {
  return {
    ok: status < 400,
    status,
    statusText: status < 400 ? 'OK' : 'Service Unavailable',
    json: async () => body,
  } as unknown as Response;
}

const ROUTES: Record<string, unknown> = {
  '/api/kb/index/status': {
    status: 'idle',
    lastRun: '2026-12-01T10:00:00.000Z',
    filesIndexed: 12,
    chunksCreated: 340,
  },
  '/api/kb/vector-db/collections': [
    { name: 'codebase', vectorCount: 300, dimensions: 768 },
    { name: 'docs', vectorCount: 40, dimensions: 768 },
  ],
  '/api/kb/vector-db/storage': { totalBytes: 2048, byCollection: { codebase: 2000, docs: 48 } },
  '/api/kb/rag/metrics': {
    totalQueries: 10,
    avgLatencyMs: 42,
    cacheHitRate: 0.5,
    avgTokensRetrieved: 900,
    sourceBreakdown: {},
  },
  '/api/kb/mcp/servers': [],
};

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

  it('shows index freshness, storage and a link to manage the knowledge base', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => Promise.resolve(json(ROUTES[url.split('?')[0]!] ?? {}))),
    );
    renderPage();

    await waitFor(() => expect(screen.getByTestId('storage-metrics')).toBeInTheDocument());
    expect(screen.getByTestId('kb-index-freshness')).not.toHaveTextContent('never');
    expect(screen.getByRole('link', { name: 'Manage knowledge base' })).toHaveAttribute('href', '/dashboard');
    expect(screen.queryByText(/Knowledge base unavailable/)).not.toBeInTheDocument();
  });

  it('shows an error banner when the KB sidecar is down', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json({ error: 'sidecar unreachable' }, 503))),
    );
    renderPage();

    expect(await screen.findByText(/Knowledge base unavailable/)).toBeInTheDocument();
    expect(screen.getByTestId('kb-index-freshness')).toHaveTextContent('never');
  });
});
