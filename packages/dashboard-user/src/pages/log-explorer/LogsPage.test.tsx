import { describe, it, expect, vi, afterEach } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { LogsPage } from './LogsPage';

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
}

const entry = (message: string, level = 'Error') => ({
  timestamp: '2026-12-07T11:59:00.000Z',
  level,
  message,
  source: 'Tamma.Api.X',
  requestPath: null,
  requestId: 'r1',
  correlationId: 'c1',
  workflowInstanceId: null,
  exceptionType: null,
  exceptionMessage: null,
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function renderPage() {
  return render(
    <MemoryRouter>
      <LogsPage />
    </MemoryRouter>,
  );
}

describe('LogsPage', () => {
  it('sends the filters and pages older lines', async () => {
    const fetchMock = vi
      .fn(async (_input: RequestInfo | URL) => json({ entries: [entry('first')], nextAfter: "100:4" }))
      .mockImplementationOnce(async () => json({ entries: [entry('first')], nextAfter: "100:4" }))
      .mockImplementationOnce(async () => json({ entries: [entry('older', 'Warning')], nextAfter: null }));
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    renderPage();
    const user = userEvent.setup();
    await user.type(screen.getByPlaceholderText('words in the message'), 'boom');
    await user.click(screen.getByLabelText('Error'));
    await user.click(screen.getByRole('button', { name: 'Search' }));

    await waitFor(() => expect(screen.getAllByTestId('log-row')).toHaveLength(1));
    const first = String(fetchMock.mock.calls[0]?.[0]);
    expect(first).toContain('/api/v1/logs?');
    expect(first).toContain('q=boom');
    expect(first).toContain('level=Error');
    expect(first).not.toContain('tenant');

    await user.click(screen.getByRole('button', { name: 'Load older' }));
    await waitFor(() => expect(screen.getAllByTestId('log-row')).toHaveLength(2));
    expect(String(fetchMock.mock.calls[1]?.[0])).toContain('after=100%3A4');
    expect(screen.queryByRole('button', { name: 'Load older' })).toBeNull();
  });

  it('drops the old "Load older" when a new search fails', async () => {
    globalThis.fetch = vi
      .fn()
      .mockImplementationOnce(async () => json({ entries: [entry('first')], nextAfter: '100:4' }))
      .mockImplementationOnce(async () => json({ error: 'bad' }, 400)) as unknown as typeof fetch;

    renderPage();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Load older' })).toBeInTheDocument());
    await user.click(screen.getByRole('button', { name: 'Search' }));

    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('Check the filters'));
    expect(screen.queryByRole('button', { name: 'Load older' })).toBeNull();
  });

  it('says when log search is unavailable', async () => {
    globalThis.fetch = vi.fn(async () => json({ error: 'log_search_unavailable' }, 503)) as unknown as typeof fetch;

    renderPage();
    await userEvent.setup().click(screen.getByRole('button', { name: 'Search' }));

    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('not available'));
  });
});
