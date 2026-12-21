/**
 * SourcePage — /sources/:kind/:id (issue #779)
 *
 * What a status answer in the chat read, as it is now. Open to every member;
 * the API decides per person what can be seen. All values are shown as text.
 */

import { useEffect, useState, type JSX } from 'react';
import { useParams } from 'react-router-dom';
import { getSource, type StatusSource } from '../../api/sources';

const NAMES: Record<string, string> = {
  event: 'Event',
  document: 'Document',
  run: 'Workflow run',
  'work-item': 'Work item',
};

type Loaded = { state: 'loading' | 'missing' | 'error' } | { state: 'ready'; source: StatusSource };

export function SourcePage(): JSX.Element {
  const { kind = '', id = '' } = useParams<{ kind: string; id: string }>();
  const [loaded, setLoaded] = useState<Loaded>({ state: 'loading' });

  useEffect(() => {
    let cancelled = false;
    const load = async (): Promise<void> => {
      setLoaded({ state: 'loading' });
      try {
        const source = await getSource(kind, id);
        if (!cancelled) setLoaded(source === null ? { state: 'missing' } : { state: 'ready', source });
      } catch {
        if (!cancelled) setLoaded({ state: 'error' });
      }
    };
    void load();
    return () => {
      cancelled = true;
    };
  }, [kind, id]);

  return (
    <div className="space-y-4 max-w-3xl">
      <div>
        <h1 className="text-2xl font-bold text-gray-900">{NAMES[kind] ?? 'Source'}</h1>
        <p className="mt-0.5 text-sm text-gray-500">A source of a status answer, read now.</p>
      </div>
      {loaded.state === 'loading' && <p className="text-sm text-gray-500">Loading…</p>}
      {loaded.state === 'missing' && (
        <p role="status" className="text-sm text-gray-600">
          This source does not exist, or you do not have access to it.
        </p>
      )}
      {loaded.state === 'error' && (
        <div role="alert" className="p-3 text-sm text-red-700 bg-red-50 rounded-md">
          The source could not be loaded. Reload the page to try again.
        </div>
      )}
      {loaded.state === 'ready' && <Details source={loaded.source} />}
    </div>
  );
}

function Details({ source }: { source: StatusSource }): JSX.Element {
  const rows: Array<[string, string | null]> = [
    ['State', source.state],
    ['Details', source.summary],
    ['Waiting on', source.waitingOn],
    ['Repository', source.repository],
    ['Issue', source.issueId],
    ['Pull request', source.pullRequestNumber === null ? null : `#${source.pullRequestNumber}`],
    ['As of', new Date(source.observedAt).toLocaleString()],
  ];
  return (
    <section className="bg-white border border-gray-200 rounded-md p-4">
      <h2 dir="auto" className="font-semibold text-gray-900 break-words">
        {source.title}
      </h2>
      <dl className="mt-3 grid grid-cols-[8rem_1fr] gap-x-4 gap-y-2 text-sm">
        {rows
          .filter(([, value]) => value !== null && value !== '')
          .map(([name, value]) => (
            <div key={name} className="contents">
              <dt className="text-gray-500">{name}</dt>
              <dd dir="auto" className="text-gray-900 break-words">
                {value}
              </dd>
            </div>
          ))}
      </dl>
    </section>
  );
}
