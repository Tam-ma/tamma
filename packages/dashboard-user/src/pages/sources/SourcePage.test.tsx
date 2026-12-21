import { describe, it, expect, vi, afterEach } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { SourcePage } from './SourcePage';

function open(path: string, status: number, body: unknown): ReturnType<typeof vi.fn> {
  const fetchFn = vi.fn(
    async () => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } }),
  );
  globalThis.fetch = fetchFn as unknown as typeof fetch;
  render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route path="/sources/:kind/:id" element={<SourcePage />} />
      </Routes>
    </MemoryRouter>,
  );
  return fetchFn;
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe('SourcePage', () => {
  it('reads the source again and shows it as text', async () => {
    const fetchFn = open('/sources/run/wf%201%2Fa', 200, {
      kind: 'run',
      title: '<img src=x onerror=alert(1)>',
      state: 'suspended',
      summary: 'at Wait for review',
      observedAt: '2026-12-01T00:00:00Z',
      waitingOn: 'reviewer',
      repository: null,
      issueId: null,
      pullRequestNumber: 42,
    });
    expect(await screen.findByText('suspended')).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Workflow run' })).toBeInTheDocument();
    expect(screen.getByText('#42')).toBeInTheDocument();
    expect(screen.queryByText('Repository')).toBeNull();
    expect(document.querySelector('img')).toBeNull();
    expect(String((fetchFn.mock.calls[0] as unknown[])[0])).toContain('/api/chat/sources/run/wf%201%2Fa');
  });

  it('says the same for a missing source and one the person may not see', async () => {
    open('/sources/event/x', 404, { error: 'source_not_found' });
    expect(await screen.findByRole('status')).toHaveTextContent(/does not exist, or you do not have access/);
  });

  it('says when the source could not be loaded', async () => {
    open('/sources/event/x', 500, {});
    expect(await screen.findByRole('alert')).toHaveTextContent(/could not be loaded/);
  });
});
