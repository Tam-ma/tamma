import { describe, it, expect, vi, afterEach } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { SourcePage } from './SourcePage';

const CONVERSATION = '11111111-1111-4111-8111-111111111111';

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
    const fetchFn = open(`/sources/run/wf%201%2Fa?conversation=${CONVERSATION}`, 200, {
      kind: 'run',
      title: '<img src=x onerror=alert(1)>',
      state: 'suspended',
      stateText: 'Paused, waiting on the reviewer',
      summary: 'at Wait for review',
      changedAt: null,
      waitingOn: 'reviewer',
      repository: null,
      issueId: null,
      pullRequestNumber: 42,
      sections: [{ heading: 'Notes', text: 'line one\nline two' }],
      steps: [{ at: new Date(Date.now() - 3_600_000).toISOString(), text: 'Code generated' }],
      links: [
        { label: 'Open pull request #42', url: 'https://github.com/acme/shop/pull/42' },
        { label: 'Open TAM-42', url: `${window.location.origin}/sources/work-item/1` },
        { label: 'Bad', url: 'javascript:alert(1)' },
      ],
    });
    expect(await screen.findByText('Paused, waiting on the reviewer')).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Workflow run' })).toBeInTheDocument();
    expect(screen.getByText('#42')).toBeInTheDocument();
    expect(screen.queryByText('Repository')).toBeNull();
    expect(screen.queryByText('Last change')).toBeNull(); // not known
    expect(screen.queryByText(/suspended/)).toBeNull();
    expect(screen.getByText(/line one/).textContent).toBe('line one\nline two');
    expect(screen.getByText(/1 hour ago/)).toBeInTheDocument();
    const links = screen.getAllByRole('link').map((a) => a.getAttribute('href'));
    expect(links).toEqual([
      `/chat?conversation=${CONVERSATION}`,
      'https://github.com/acme/shop/pull/42',
      `/sources/work-item/1?conversation=${CONVERSATION}`,
    ]);
    expect(document.querySelector('img')).toBeNull();
    expect(String((fetchFn.mock.calls[0] as unknown[])[0])).toContain('/api/chat/sources/run/wf%201%2Fa');
  });

  it('says when the thing itself last changed', async () => {
    const changedAt = new Date(Date.now() - 21 * 86_400_000).toISOString();
    open('/sources/work-item/1', 200, {
      kind: 'work-item', title: 'TAM-42', state: 'ready', stateText: 'Ready to start', summary: '', changedAt,
      waitingOn: null, repository: null, issueId: null, pullRequestNumber: null, sections: [], steps: [], links: [],
    });
    expect(await screen.findByText('Last change')).toBeInTheDocument();
    expect(screen.getByText('(3 weeks ago)')).toBeInTheDocument();
  });

  it('says the same for a missing source and one the person may not see', async () => {
    open('/sources/event/x', 404, { error: 'source_not_found' });
    expect(await screen.findByRole('status')).toHaveTextContent(/does not exist, or you do not have access/);
    expect(screen.getByRole('link', { name: /Go to the chat/ })).toHaveAttribute('href', '/chat');
  });

  it('says when the source could not be loaded', async () => {
    open('/sources/event/x', 500, {});
    expect(await screen.findByRole('alert')).toHaveTextContent(/could not be loaded/);
  });
});
