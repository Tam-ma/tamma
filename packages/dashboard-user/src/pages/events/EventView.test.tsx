import { describe, it, expect, vi, afterEach } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { EventView } from './EventView';

function renderAt(path: string): void {
  render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        <Route path="/events/:sequence" element={<EventView />} />
      </Routes>
    </MemoryRouter>,
  );
}

function stubEvents(events: Array<Record<string, unknown>>): ReturnType<typeof vi.fn> {
  const fn = vi.fn(
    async () =>
      new Response(JSON.stringify({ events, total: null, limit: 1, nextCursor: null, hasMore: false }), {
        status: 200,
        headers: { 'content-type': 'application/json' },
      }),
  );
  globalThis.fetch = fn as unknown as typeof fetch;
  return fn;
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe('EventView', () => {
  it('asks for the event just below sequence+1 and shows the matching event', async () => {
    const fetchFn = stubEvents([
      { id: 'e', type: 'CI.BUILD_STATUS_READ.SUCCESS', tags: { a: 1 }, data: { status: 'ok' }, createdAt: '2026-12-01T00:00:00Z', issueNumber: null, sequenceNumber: 42 },
    ]);
    renderAt('/events/42');
    await waitFor(() => expect(screen.getByTestId('event-type').textContent).toBe('CI.BUILD_STATUS_READ.SUCCESS'));
    const url = String((fetchFn.mock.calls[0] as unknown[])[0]);
    expect(url).toContain('/api/engine/events/query?cursor=43&limit=1');
  });

  it('says not found when the newest older row is a different event', async () => {
    stubEvents([
      { id: 'e', type: 'X.Y.Z', tags: {}, data: {}, createdAt: '2026-12-01T00:00:00Z', issueNumber: null, sequenceNumber: 10 },
    ]);
    renderAt('/events/42');
    await waitFor(() => expect(screen.getByRole('status').textContent).toMatch(/no event/i));
  });

  it('does not call the API for a non-numeric sequence', async () => {
    const fetchFn = stubEvents([]);
    renderAt('/events/abc');
    await waitFor(() => expect(screen.getByRole('status').textContent).toMatch(/no event/i));
    expect(fetchFn).not.toHaveBeenCalled();
  });

  it('renders event data as text, never as markup', async () => {
    stubEvents([
      { id: 'e', type: 'A.B.C', tags: {}, data: { note: '<img src=x onerror=alert(1)>' }, createdAt: 't', issueNumber: null, sequenceNumber: 5 },
    ]);
    renderAt('/events/5');
    await waitFor(() => screen.getByTestId('event-type'));
    expect(document.querySelector('img')).toBeNull();
  });
});
