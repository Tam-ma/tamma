/**
 * LogsPage — /logs (#284)
 *
 * Search and filter this organization's own logs. The server scopes every search to the
 * caller's organization and redacts secrets; this page only sends filters.
 */

import { useRef, useState, type FormEvent, type JSX } from 'react';
import { ApiError } from '../../api/client';
import { searchLogs, type LogEntry, type LogSearchParams } from '../../api/logs';
import { When } from '../../lib/When';

const LEVELS = ['Fatal', 'Error', 'Warning', 'Information', 'Debug', 'Verbose'] as const;
const RANGES: { label: string; hours: number }[] = [
  { label: 'Last hour', hours: 1 },
  { label: 'Last 24 hours', hours: 24 },
  { label: 'Last 7 days', hours: 24 * 7 },
  { label: 'Last 30 days', hours: 24 * 30 },
];
const PAGE = 50;

function errorText(err: unknown): string {
  if (err instanceof ApiError) {
    if (err.status === 503) return 'Log search is not available right now.';
    if (err.status === 403) return 'You do not have access to the logs.';
    if (err.status === 400) return 'Check the filters and try again.';
  }
  return 'Could not load the logs.';
}

const levelClass: Record<string, string> = {
  Error: 'text-red-700',
  Fatal: 'text-red-800 font-semibold',
  Warning: 'text-amber-700',
};

export function LogsPage(): JSX.Element {
  const [text, setText] = useState('');
  const [levels, setLevels] = useState<string[]>([]);
  const [hours, setHours] = useState(24);
  const [correlationId, setCorrelationId] = useState('');
  const [entries, setEntries] = useState<LogEntry[] | null>(null);
  const [nextAfter, setNextAfter] = useState<string | null>(null);
  // Only the newest request may update the page; an older, slower answer is dropped.
  const latest = useRef(0);
  const [query, setQuery] = useState<LogSearchParams | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);

  const run = async (params: LogSearchParams, append: boolean): Promise<void> => {
    const id = ++latest.current;
    setLoading(true);
    setError(null);
    if (!append) setNextAfter(null);
    try {
      const res = await searchLogs(params);
      if (id !== latest.current) return;
      setEntries((prev) => (append && prev ? [...prev, ...res.entries] : res.entries));
      setNextAfter(res.nextAfter);
    } catch (err) {
      if (id !== latest.current) return;
      setError(errorText(err));
      if (!append) setEntries(null);
    } finally {
      if (id === latest.current) setLoading(false);
    }
  };

  const onSubmit = (e: FormEvent): void => {
    e.preventDefault();
    const to = new Date();
    const from = new Date(to.getTime() - hours * 3600_000);
    const params: LogSearchParams = {
      q: text.trim() || undefined,
      levels,
      from: from.toISOString(),
      to: to.toISOString(),
      correlationId: correlationId.trim() || undefined,
      size: PAGE,
    };
    setQuery(params);
    void run(params, false);
  };

  const loadOlder = (): void => {
    if (query && nextAfter) void run({ ...query, after: nextAfter }, true);
  };

  const toggleLevel = (level: string): void =>
    setLevels((prev) => (prev.includes(level) ? prev.filter((l) => l !== level) : [...prev, level]));

  return (
    <div className="space-y-4">
      <h1 className="text-2xl font-bold text-gray-900">Logs</h1>
      <p className="text-sm text-gray-600">Your organization&apos;s logs only. Secrets are hidden.</p>
      <form onSubmit={onSubmit} className="flex flex-wrap gap-3 items-end">
        <label className="flex flex-col text-sm">
          Search
          <input
            className="border border-gray-300 rounded px-2 py-1 w-64"
            placeholder="words in the message"
            value={text}
            maxLength={200}
            onChange={(e) => setText(e.target.value)}
          />
        </label>
        <label className="flex flex-col text-sm">
          Time
          <select className="border border-gray-300 rounded px-2 py-1" value={hours} onChange={(e) => setHours(Number(e.target.value))}>
            {RANGES.map((r) => (
              <option key={r.hours} value={r.hours}>
                {r.label}
              </option>
            ))}
          </select>
        </label>
        <label className="flex flex-col text-sm">
          Request or run id
          <input
            className="border border-gray-300 rounded px-2 py-1 w-56"
            value={correlationId}
            onChange={(e) => setCorrelationId(e.target.value)}
          />
        </label>
        <fieldset className="flex gap-2 text-sm items-center">
          <legend className="sr-only">Levels</legend>
          {LEVELS.map((l) => (
            <label key={l} className="flex items-center gap-1">
              <input type="checkbox" checked={levels.includes(l)} onChange={() => toggleLevel(l)} />
              {l}
            </label>
          ))}
        </fieldset>
        <button type="submit" className="px-3 py-1.5 rounded bg-action text-on-action text-sm">
          Search
        </button>
      </form>

      {error && (
        <p role="alert" className="text-sm text-red-700">
          {error}
        </p>
      )}
      {loading && <p className="text-sm text-gray-500">Loading…</p>}
      {entries && entries.length === 0 && !loading && <p className="text-sm text-gray-500">No log lines match.</p>}
      {entries && entries.length > 0 && (
        <div className="overflow-x-auto bg-white border rounded">
          <table className="text-sm w-full">
            <thead className="text-left text-gray-600">
              <tr>
                <th className="px-2 py-1 whitespace-nowrap">Time</th>
                <th className="px-2 py-1">Level</th>
                <th className="px-2 py-1">Message</th>
                <th className="px-2 py-1">Source</th>
                <th className="px-2 py-1">Ids</th>
              </tr>
            </thead>
            <tbody>
              {entries.map((e, i) => (
                <tr key={`${e.timestamp}-${i}`} className="border-t align-top" data-testid="log-row">
                  <td className="px-2 py-1 whitespace-nowrap text-xs"><When at={e.timestamp} seconds /></td>
                  <td className={`px-2 py-1 ${levelClass[e.level] ?? 'text-gray-700'}`}>{e.level}</td>
                  <td className="px-2 py-1 break-words">
                    <div className="whitespace-pre-wrap">{e.message}</div>
                    {(e.exceptionType || e.exceptionMessage) && (
                      <div className="text-xs text-red-700 mt-1">
                        {[e.exceptionType, e.exceptionMessage].filter(Boolean).join(': ')}
                      </div>
                    )}
                    {e.requestPath && <div className="text-xs text-gray-500">{e.requestPath}</div>}
                  </td>
                  <td className="px-2 py-1 text-xs text-gray-600 break-all">{e.source}</td>
                  <td className="px-2 py-1 text-xs text-gray-600 break-all">
                    {[e.correlationId, e.workflowInstanceId, e.requestId].filter(Boolean).join(' · ')}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {nextAfter && (
        <button type="button" className="px-3 py-1.5 rounded border text-sm" onClick={loadOlder} disabled={loading}>
          Load older
        </button>
      )}
    </div>
  );
}
