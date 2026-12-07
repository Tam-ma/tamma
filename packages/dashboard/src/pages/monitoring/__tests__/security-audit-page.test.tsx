// @vitest-environment jsdom
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { SecurityAuditPage } from '../SecurityAuditPage.js';

function okResponse(body: unknown): Response {
  return { ok: true, status: 200, json: async () => body } as unknown as Response;
}

function errResponse(status: number, error = 'nope'): Response {
  return { ok: false, status, json: async () => ({ error }) } as unknown as Response;
}

const me = { user: { id: 'u1', tenantId: 't1', role: 'owner' } };

const violations = {
  tenantId: 't1',
  from: '2026-12-06T12:00:00.000Z',
  to: '2026-12-07T12:00:00.000Z',
  total: 7,
  truncated: false,
  keys: [
    {
      apiKeyId: '11111111-1111-1111-1111-111111111111',
      apiKeyPrefix: 'tamma_sk_u_a',
      count: 5,
      lastSeenAt: '2026-12-07T11:00:00.000Z',
    },
    {
      apiKeyId: '22222222-2222-2222-2222-222222222222',
      apiKeyPrefix: 'tamma_sk_t_b',
      count: 2,
      lastSeenAt: '2026-12-07T10:00:00.000Z',
    },
  ],
};

const fetchMock = vi.fn();

function routeFetch(opts: { me?: unknown; status?: number; body?: unknown } = {}): void {
  fetchMock.mockImplementation((url: string) => {
    const u = String(url);
    if (u.includes('/api/auth/me')) return Promise.resolve(okResponse(opts.me ?? me));
    if (u.includes('/audit/rate-limit-violations')) {
      if (opts.status) return Promise.resolve(errResponse(opts.status, 'bad window'));
      return Promise.resolve(okResponse(opts.body ?? violations));
    }
    return Promise.resolve(okResponse({}));
  });
}

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal('fetch', fetchMock);
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

function renderPage(): void {
  render(
    <MemoryRouter initialEntries={['/monitoring/security']}>
      <SecurityAuditPage />
    </MemoryRouter>
  );
}

describe('SecurityAuditPage', () => {
  it('shows rate-limit violation totals and per-key counts for the active tenant', async () => {
    routeFetch();
    renderPage();

    expect(await screen.findByText('tamma_sk_u_a')).toBeInTheDocument();
    expect(screen.getByText('tamma_sk_t_b')).toBeInTheDocument();
    expect(screen.getByText('Rate-limit violations')).toBeInTheDocument();
    expect(screen.getByText('7')).toBeInTheDocument();
    expect(screen.getByText('Keys affected')).toBeInTheDocument();

    await waitFor(() => {
      const urls = fetchMock.mock.calls.map((c) => String(c[0]));
      const call = urls.find((u) => u.includes('/api/v1/orgs/t1/audit/rate-limit-violations'));
      expect(call).toBeDefined();
      expect(call).toContain('from=');
      expect(call).toContain('to=');
    });
  });

  it('shows an empty state when there are no violations', async () => {
    routeFetch({ body: { ...violations, total: 0, keys: [] } });
    renderPage();
    expect(await screen.findByText('No violations')).toBeInTheDocument();
  });

  it('shows a restricted state on 403', async () => {
    routeFetch({ status: 403 });
    renderPage();
    expect(await screen.findByText('Restricted')).toBeInTheDocument();
  });

  it('skips the read when there is no active tenant', async () => {
    routeFetch({ me: { user: { id: 'u1', tenantId: null } } });
    renderPage();
    expect(await screen.findByText('No active organization')).toBeInTheDocument();
    const urls = fetchMock.mock.calls.map((c) => String(c[0]));
    expect(urls.some((u) => u.includes('rate-limit-violations'))).toBe(false);
  });

  it('shows an error, not "no organization", when /api/auth/me fails', async () => {
    fetchMock.mockImplementation((url: string) =>
      Promise.resolve(
        String(url).includes('/api/auth/me')
          ? errResponse(401, 'Session expired')
          : okResponse(violations)
      )
    );
    renderPage();
    expect(await screen.findByText(/Session expired/)).toBeInTheDocument();
    expect(screen.queryByText('No active organization')).not.toBeInTheDocument();
  });

  it('moves the window to now on refresh', async () => {
    routeFetch();
    renderPage();
    await screen.findByText('tamma_sk_u_a');
    const firstCall = fetchMock.mock.calls
      .map((c) => String(c[0]))
      .find((u) => u.includes('rate-limit-violations'))!;
    const firstTo = new URL(firstCall, 'http://x').searchParams.get('to')!;

    await new Promise((r) => setTimeout(r, 5));
    await userEvent.click(screen.getByRole('button', { name: /refresh/i }));

    await waitFor(() => {
      const calls = fetchMock.mock.calls
        .map((c) => String(c[0]))
        .filter((u) => u.includes('rate-limit-violations'));
      expect(calls.length).toBeGreaterThan(1);
      const lastTo = new URL(calls[calls.length - 1]!, 'http://x').searchParams.get('to')!;
      expect(new Date(lastTo).getTime()).toBeGreaterThan(new Date(firstTo).getTime());
    });
  });

  it('shows the server error on other failures', async () => {
    routeFetch({ status: 400 });
    renderPage();
    expect(await screen.findByText(/bad window/)).toBeInTheDocument();
  });
});
