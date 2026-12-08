import { describe, it, expect, vi, afterEach } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { TaskGraphPage } from './TaskGraphPage';

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
}

const node = (id: string, deps: string[], critical: boolean, level: number) => ({
  id,
  description: `do ${id}`,
  kind: 'code',
  weight: 1,
  dependsOn: deps,
  dependents: [],
  downstream: [],
  level,
  earliestStart: level,
  earliestFinish: level + 1,
  slack: critical ? 0 : 1,
  critical,
});

const GRAPH = {
  documentId: 'd1',
  graph: {
    isValid: true,
    violations: [],
    nodes: [node('A', [], true, 0), node('B', ['A'], true, 1), node('C', [], false, 0)],
    edges: [{ from: 'A', to: 'B' }],
    order: ['A', 'C', 'B'],
    levels: [['A', 'C'], ['B']],
    criticalPath: ['A', 'B'],
    criticalPathLength: 2,
  },
};

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function renderAt(url: string) {
  return render(
    <MemoryRouter initialEntries={[url]}>
      <TaskGraphPage />
    </MemoryRouter>,
  );
}

describe('TaskGraphPage', () => {
  it('loads the graph from the query string and highlights the critical path', async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL) => json(GRAPH));
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    renderAt('/task-graph?repository=acme%2Fweb&issue=7');

    await waitFor(() => expect(screen.getByTestId('critical-path')).toHaveTextContent('A → B'));
    expect(String(fetchMock.mock.calls[0]?.[0])).toContain('/api/v1/task-graph?repository=acme%2Fweb&issueNumber=7');
    expect(screen.getByTestId('node-A')).toHaveAttribute('data-critical', 'true');
    expect(screen.getByTestId('node-C')).toHaveAttribute('data-critical', 'false');
  });

  it('shows the cycle message when the list cannot be ordered', async () => {
    globalThis.fetch = vi.fn(async () =>
      json({ error: 'invalid_task_graph', message: 'Cyclic dependsOn: A -> B -> A', violations: [] }, 422),
    ) as unknown as typeof fetch;

    renderAt('/task-graph');
    const user = userEvent.setup();
    await user.type(screen.getByPlaceholderText('owner/repo'), 'acme/web');
    await user.type(screen.getByLabelText('Issue'), '7');
    await user.click(screen.getByRole('button', { name: 'Show graph' }));

    await waitFor(() =>
      expect(screen.getByRole('alert')).toHaveTextContent('cannot be ordered: Cyclic dependsOn: A -> B -> A'),
    );
  });

  it('says when no task list exists', async () => {
    globalThis.fetch = vi.fn(async () => json({ error: 'task_list_not_found' }, 404)) as unknown as typeof fetch;
    renderAt('/task-graph?repository=acme%2Fweb&issue=8');
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('no accepted task list'));
  });
});

describe('TaskGraphPage retry', () => {
  it('re-fetches when Show graph is pressed for the same issue', async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(json({ error: 'task_list_not_found' }, 404))
      .mockResolvedValueOnce(json(GRAPH));
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    renderAt('/task-graph?repository=acme%2Fweb&issue=7');
    await waitFor(() => expect(screen.getByRole('alert')).toBeInTheDocument());
    expect(screen.getByPlaceholderText('owner/repo')).toHaveValue('acme/web');

    await userEvent.setup().click(screen.getByRole('button', { name: 'Show graph' }));
    await waitFor(() => expect(screen.getByTestId('critical-path')).toHaveTextContent('A → B'));
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });
});
