/**
 * SourcePage — /sources/:kind/:id (issue #779)
 *
 * What a status answer in the chat was based on, as it is now: its state in
 * words, its text, what happened in a run, and links to the real issue, pull
 * request or run. Open to every member; the API decides per person what can be
 * seen. All values are shown as text.
 *
 * `?conversation={uuid}` names the chat the person came from.
 */

import { useEffect, useState, type JSX } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { getSource, type StatusSource, type StatusSourceLink } from '../../api/sources';
import { UUID_RE } from '../../lib/chatText';
import { When } from '../../lib/When';

const NAMES: Record<string, string> = {
  event: 'Event',
  document: 'Document',
  run: 'Workflow run',
  'work-item': 'Work item',
};

type Loaded = { state: 'loading' | 'missing' | 'error' } | { state: 'ready'; source: StatusSource };

export function SourcePage(): JSX.Element {
  const { kind = '', id = '' } = useParams<{ kind: string; id: string }>();
  const [search] = useSearchParams();
  const from = search.get('conversation');
  const conversation = from !== null && UUID_RE.test(from) ? from : null;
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
      <Link
        to={conversation === null ? '/chat' : `/chat?conversation=${conversation}`}
        className="inline-block text-sm text-indigo-700 hover:underline"
      >
        ← {conversation === null ? 'Go to the chat' : 'Back to the conversation'}
      </Link>
      <div>
        <h1 className="text-2xl font-bold text-gray-900">{NAMES[kind] ?? 'Source'}</h1>
        <p className="mt-0.5 text-sm text-gray-500">What Tamma&apos;s answer was based on. Checked just now.</p>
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
      {loaded.state === 'ready' && <Details source={loaded.source} conversation={conversation} />}
    </div>
  );
}

const CARD = 'bg-white border border-gray-200 rounded-md p-4';

function Details({ source, conversation }: { source: StatusSource; conversation: string | null }): JSX.Element {
  const rows: Array<[string, string | null]> = [
    ['Status', source.stateText],
    ['Details', source.summary],
    ['Repository', source.repository],
    ['Issue', source.issueId],
    ['Pull request', source.pullRequestNumber === null ? null : `#${source.pullRequestNumber}`],
  ];
  return (
    <>
      <section className={CARD}>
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
          {source.changedAt !== null && (
            <>
              <dt className="text-gray-500">Last change</dt>
              <dd className="text-gray-900">
                <When at={source.changedAt} />
              </dd>
            </>
          )}
        </dl>
        {source.links.length > 0 && (
          <div className="mt-4 flex flex-wrap gap-2">
            {source.links.map((link) => (
              <SourceLink key={link.url} link={link} conversation={conversation} />
            ))}
          </div>
        )}
      </section>

      {source.sections.map((section) => (
        <section key={section.heading} className={CARD}>
          <h2 className="text-sm font-semibold text-gray-900">{section.heading}</h2>
          <p dir="auto" className="mt-2 text-sm text-gray-800 whitespace-pre-wrap break-words">
            {section.text}
          </p>
        </section>
      ))}

      {source.steps.length > 0 && (
        <section className={CARD}>
          <h2 className="text-sm font-semibold text-gray-900">What happened, newest first</h2>
          <ol className="mt-2 divide-y divide-gray-100 text-sm">
            {source.steps.map((step, i) => (
              <li key={i} className="py-2">
                <div dir="auto" className="text-gray-900 break-words">
                  {step.text}
                </div>
                <div className="text-xs text-gray-500">
                  <When at={step.at} />
                </div>
              </li>
            ))}
          </ol>
        </section>
      )}
    </>
  );
}

const BUTTON = 'px-3 py-1.5 text-sm border border-gray-300 rounded text-gray-900 hover:bg-gray-100';

/** The issue or pull request opens in a new tab; another page of this dashboard opens here. */
function SourceLink({ link, conversation }: { link: StatusSourceLink; conversation: string | null }): JSX.Element | null {
  let url: URL;
  try {
    url = new URL(link.url);
  } catch {
    return null;
  }
  if (url.protocol !== 'https:' && url.protocol !== 'http:') return null;
  if (url.origin === window.location.origin) {
    return (
      <Link to={`${url.pathname}${conversation === null ? '' : `?conversation=${conversation}`}`} className={BUTTON}>
        {link.label}
      </Link>
    );
  }
  return (
    <a href={url.href} target="_blank" rel="noopener noreferrer" title={url.href} className={BUTTON}>
      {link.label} on {url.host} ↗
    </a>
  );
}
