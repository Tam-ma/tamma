/**
 * EventView — /events/:sequence (D15-26 status-answer source links)
 *
 * Shows one recorded event of the caller's tenant: type, time, tags and data.
 * Read-only, member-accessible (the backing endpoint is policy WorkflowsView).
 * Every value is rendered as text by React, never as HTML.
 */

import { useEffect, useState, type JSX } from 'react';
import { useParams } from 'react-router-dom';
import { getEventBySequence, type RecordedEvent } from '../../api/events';

export function EventView(): JSX.Element {
  const { sequence } = useParams<{ sequence: string }>();
  const parsed = /^[0-9]{1,15}$/.test(sequence ?? '') ? Number(sequence) : NaN;
  const [event, setEvent] = useState<RecordedEvent | null>(null);
  const [state, setState] = useState<'loading' | 'ready' | 'missing' | 'error'>(
    Number.isNaN(parsed) ? 'missing' : 'loading',
  );

  useEffect(() => {
    if (Number.isNaN(parsed)) {
      setState('missing');
      return;
    }
    let cancelled = false;
    setState('loading');
    getEventBySequence(parsed)
      .then((e) => {
        if (cancelled) return;
        setEvent(e);
        setState(e === null ? 'missing' : 'ready');
      })
      .catch(() => {
        if (!cancelled) setState('error');
      });
    return () => {
      cancelled = true;
    };
  }, [parsed]);

  return (
    <div className="space-y-4">
      <div>
        <h1 className="text-2xl font-bold text-gray-900">Event {Number.isNaN(parsed) ? '' : `#${parsed}`}</h1>
        <p className="mt-1 text-sm text-gray-500">A recorded event in your workspace.</p>
      </div>

      {state === 'loading' && <p className="text-sm text-gray-500">Loading event…</p>}
      {state === 'missing' && (
        <p role="status" className="text-sm text-gray-600">
          No event with that number in your workspace.
        </p>
      )}
      {state === 'error' && (
        <div role="alert" className="p-3 text-sm text-red-700 bg-red-50 rounded-md">
          Could not load the event.
        </div>
      )}
      {state === 'ready' && event !== null && (
        <dl className="bg-white border border-gray-200 rounded-md p-4 text-sm space-y-3">
          <div>
            <dt className="text-xs uppercase text-gray-500">Type</dt>
            <dd data-testid="event-type" className="font-mono text-gray-900">{event.type}</dd>
          </div>
          <div>
            <dt className="text-xs uppercase text-gray-500">Recorded at</dt>
            <dd className="text-gray-900">{event.createdAt}</dd>
          </div>
          <div>
            <dt className="text-xs uppercase text-gray-500">Tags</dt>
            <dd>
              <pre className="whitespace-pre-wrap break-all text-xs text-gray-800">
                {JSON.stringify(event.tags, null, 2)}
              </pre>
            </dd>
          </div>
          <div>
            <dt className="text-xs uppercase text-gray-500">Data</dt>
            <dd>
              <pre className="whitespace-pre-wrap break-all text-xs text-gray-800">
                {JSON.stringify(event.data, null, 2)}
              </pre>
            </dd>
          </div>
        </dl>
      )}
    </div>
  );
}
