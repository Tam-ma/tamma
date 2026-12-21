/**
 * TaskGraphPage — /task-graph (Story 2-15, #138)
 *
 * Shows the dependency graph of an issue's accepted task list: tasks laid out
 * in columns by level (a column can run in parallel), arrows from each
 * prerequisite to the task that waits on it, and the critical path
 * highlighted. Tenant scoping is enforced server-side (MemberAccess +
 * tenant-filtered document read). `?repository=owner/repo&issue=N` preloads.
 */

import { useEffect, useMemo, useState, type FormEvent, type JSX } from 'react';
import { useSearchParams } from 'react-router-dom';
import { ApiError } from '../../api/client';
import { getTaskGraph, type TaskGraph } from '../../api/taskGraph';

const COL_W = 220;
const ROW_H = 72;
const NODE_W = 170;
const NODE_H = 44;
const PAD = 16;

function errorText(err: unknown): string {
  if (err instanceof ApiError) {
    const body = err.body as { error?: string; message?: string } | null;
    if (err.status === 404 && body?.error === 'task_list_not_found')
      return 'This issue has no accepted task list yet.';
    if (err.status === 422 && body?.message) return `The task list cannot be ordered: ${body.message}`;
    if (err.status === 400) return 'Enter a repository (owner/repo) and an issue number.';
  }
  return 'Could not load the task graph.';
}

export function TaskGraphPage(): JSX.Element {
  const [params, setParams] = useSearchParams();
  const [repository, setRepository] = useState(params.get('repository') ?? '');
  const [issue, setIssue] = useState(params.get('issue') ?? '');
  const [graph, setGraph] = useState<TaskGraph | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  // Bumped on submit so "Show graph" re-fetches even when the URL did not change (retry).
  const [reloadTick, setReloadTick] = useState(0);

  const paramRepo = params.get('repository') ?? '';
  const paramIssue = params.get('issue') ?? '';

  useEffect(() => {
    // Keep the inputs in step with the URL (back/forward navigation).
    setRepository(paramRepo);
    setIssue(paramIssue);
    const n = Number(paramIssue);
    if (paramRepo === '' || !Number.isInteger(n) || n <= 0) return undefined;

    let current = true; // a newer request makes this one stale
    setLoading(true);
    setError(null);
    setGraph(null);
    const run = async (): Promise<void> => {
      try {
        const res = await getTaskGraph(paramRepo, n);
        if (current) setGraph(res.graph);
      } catch (err) {
        if (current) setError(errorText(err));
      } finally {
        if (current) setLoading(false);
      }
    };
    void run();
    return () => {
      current = false;
    };
  }, [paramRepo, paramIssue, reloadTick]);

  const onSubmit = (e: FormEvent): void => {
    e.preventDefault();
    const n = Number(issue);
    if (repository.trim() === '' || !Number.isInteger(n) || n <= 0) {
      setError('Enter a repository (owner/repo) and an issue number.');
      return;
    }
    setParams({ repository: repository.trim(), issue: String(n) });
    setReloadTick((t) => t + 1);
  };

  return (
    <div className="space-y-4">
      <h1 className="text-2xl font-bold text-gray-900">Task dependencies</h1>
      <form onSubmit={onSubmit} className="flex flex-wrap gap-2 items-end">
        <label className="flex flex-col text-sm">
          Repository
          <input
            className="border border-gray-300 rounded px-2 py-1"
            placeholder="owner/repo"
            value={repository}
            onChange={(e) => setRepository(e.target.value)}
          />
        </label>
        <label className="flex flex-col text-sm">
          Issue
          <input
            className="border border-gray-300 rounded px-2 py-1 w-24"
            inputMode="numeric"
            value={issue}
            onChange={(e) => setIssue(e.target.value)}
          />
        </label>
        <button type="submit" className="px-3 py-1.5 rounded bg-action text-on-action text-sm">
          Show graph
        </button>
      </form>

      {loading && <p className="text-sm text-gray-500">Loading…</p>}
      {error && (
        <p role="alert" className="text-sm text-red-700">
          {error}
        </p>
      )}
      {graph && <GraphView graph={graph} />}
    </div>
  );
}

function GraphView({ graph }: { graph: TaskGraph }): JSX.Element {
  const layout = useMemo(() => {
    const pos = new Map<string, { x: number; y: number }>();
    graph.levels.forEach((ids, col) =>
      ids.forEach((id, row) => pos.set(id, { x: PAD + col * COL_W, y: PAD + row * ROW_H })),
    );
    const rows = Math.max(1, ...graph.levels.map((l) => l.length));
    return {
      pos,
      width: PAD * 2 + Math.max(1, graph.levels.length) * COL_W,
      height: PAD * 2 + rows * ROW_H,
    };
  }, [graph]);

  if (graph.nodes.length === 0) return <p className="text-sm text-gray-500">The task list is empty.</p>;

  const critical = new Set(graph.criticalPath);
  const criticalEdge = (from: string, to: string) => {
    const i = graph.criticalPath.indexOf(from);
    return i >= 0 && graph.criticalPath[i + 1] === to;
  };

  return (
    <div className="space-y-4">
      <p className="text-sm text-gray-700">
        {graph.nodes.length} tasks in {graph.levels.length} levels. Critical path ({graph.criticalPathLength}):{' '}
        <span data-testid="critical-path" className="font-medium">
          {graph.criticalPath.join(' → ')}
        </span>
      </p>
      <div className="overflow-x-auto bg-white border rounded">
        <svg
          width={layout.width}
          height={layout.height}
          role="img"
          aria-label="Task dependency graph"
        >
          <defs>
            <marker id="arrow" viewBox="0 0 10 10" refX="10" refY="5" markerWidth="6" markerHeight="6" orient="auto">
              <path d="M0,0 L10,5 L0,10 z" className="fill-gray-500" />
            </marker>
          </defs>
          {graph.edges.map((e) => {
            const a = layout.pos.get(e.from);
            const b = layout.pos.get(e.to);
            if (!a || !b) return null;
            const hot = criticalEdge(e.from, e.to);
            return (
              <line
                key={`${e.from}->${e.to}`}
                x1={a.x + NODE_W}
                y1={a.y + NODE_H / 2}
                x2={b.x}
                y2={b.y + NODE_H / 2}
                className={hot ? 'stroke-red-700' : 'stroke-gray-400'}
                strokeWidth={hot ? 2.5 : 1.5}
                markerEnd="url(#arrow)"
              />
            );
          })}
          {graph.nodes.map((n) => {
            const p = layout.pos.get(n.id);
            if (!p) return null;
            return (
              <g key={n.id} data-testid={`node-${n.id}`} data-critical={critical.has(n.id)}>
                <title>{n.description ?? n.id}</title>
                <rect
                  x={p.x}
                  y={p.y}
                  width={NODE_W}
                  height={NODE_H}
                  rx={6}
                  className={critical.has(n.id) ? 'fill-red-50 stroke-red-700' : 'fill-gray-50 stroke-gray-300'}
                />
                <text x={p.x + 8} y={p.y + 18} fontSize="12" fontWeight="600" className="fill-gray-900">
                  {n.id}
                </text>
                <text x={p.x + 8} y={p.y + 34} fontSize="11" className="fill-gray-600">
                  {(n.description ?? '').slice(0, 26)}
                </text>
              </g>
            );
          })}
        </svg>
      </div>
      <table className="text-sm w-full bg-white border rounded">
        <thead className="text-left text-gray-600">
          <tr>
            <th className="px-2 py-1">#</th>
            <th className="px-2 py-1">Task</th>
            <th className="px-2 py-1">Waits on</th>
            <th className="px-2 py-1">Slack</th>
            <th className="px-2 py-1">Blocks (all downstream)</th>
          </tr>
        </thead>
        <tbody>
          {graph.order.map((id, i) => {
            const n = graph.nodes.find((x) => x.id === id);
            if (!n) return null;
            return (
              <tr key={id} className="border-t">
                <td className="px-2 py-1">{i + 1}</td>
                <td className="px-2 py-1">
                  <span className="font-medium">{n.id}</span> {n.description}
                </td>
                <td className="px-2 py-1">{n.dependsOn.join(', ') || '—'}</td>
                <td className="px-2 py-1">{n.slack}</td>
                <td className="px-2 py-1">{n.downstream.join(', ') || '—'}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}
