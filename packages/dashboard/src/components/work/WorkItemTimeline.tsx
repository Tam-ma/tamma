/**
 * WorkItemTimeline — chronological DCB event stream for one work item
 * (Story 44-6 AC5 / D9).
 *
 * Interleaves tracker events (WORKITEM.*, PROJECT.*, ITERATION.*) with foreign
 * workflow families (DOCUMENT.*, APPROVAL.*, ESCALATION.*) sharing the same
 * `issueId`. Foreign families are rendered read-only and visibly labelled as
 * "Workflow activity". Each event reads in plain words; its raw name and data are
 * under "Details", for support.
 */

import type { JSX } from 'react';
import { Link } from 'react-router-dom';
import type { WorkItemTimelineEventResponse } from '../../services/tracker/tracker-api-client.js';
import {
  formatEventTitle,
  formatStatusLabel,
  formatTimestamp,
  humanizeCode,
  isTrackerEventType,
} from './work-format.js';

export interface WorkItemTimelineProps {
  events: WorkItemTimelineEventResponse[];
  hasMore?: boolean;
  loadingMore?: boolean;
  onLoadMore?: () => void;
}

function extractRunId(evt: WorkItemTimelineEventResponse): string | null {
  const fromMeta = evt.metadata?.workflowInstanceId ?? evt.metadata?.runId;
  if (typeof fromMeta === 'string' && fromMeta.length > 0) return fromMeta;
  const fromData = evt.data?.workflowInstanceId ?? evt.data?.runId;
  if (typeof fromData === 'string' && fromData.length > 0) return fromData;
  return null;
}

function text(value: unknown): string | null {
  return typeof value === 'string' && value.trim().length > 0 ? value : null;
}

/** What the event says beyond its title, in words. The rest of its data is under "Details". */
function summarizePayload(evt: WorkItemTimelineEventResponse): string | null {
  const data = evt.data ?? {};
  const [from, to] = [text(data.from), text(data.to)];
  if (from && to) {
    const actor = text(data.actor);
    const by = actor ? ` (by ${actor === 'loop' ? 'Tamma' : actor})` : '';
    return `${formatStatusLabel(from)} → ${formatStatusLabel(to)}${by}`;
  }
  // A person's own words with their decision.
  const said = text(data.title) ?? text(data.feedback) ?? text(data.note);
  if (said) return said;
  const reason = text(data.reason);
  // `model-decision` only says that the model decided, which the Orchestrator's label says already.
  if (reason && reason !== 'model-decision') {
    return /^[a-z0-9]+([_-][a-z0-9]+)*$/.test(reason) ? humanizeCode(reason) : reason;
  }
  const documentType = text(data.documentType) ?? text(evt.tags?.documentType);
  return documentType ? `Document: ${humanizeCode(documentType)}` : null;
}

export function WorkItemTimeline({
  events,
  hasMore = false,
  loadingMore = false,
  onLoadMore,
}: WorkItemTimelineProps): JSX.Element {
  return (
    <section aria-label="Work item timeline" data-testid="work-item-timeline">
      <h2 className="mb-3 text-base font-semibold text-gray-900 dark:text-gray-100">Timeline</h2>

      {events.length === 0 ? (
        <p className="rounded-md border border-dashed border-gray-200 p-4 text-sm text-gray-500 dark:border-gray-700 dark:text-gray-400">
          No timeline events recorded yet.
        </p>
      ) : (
        <ol className="space-y-2.5">
          {events.map((evt) => {
            const isTracker = isTrackerEventType(evt.type);
            // The Orchestrator's decision has its reason in words; the event itself only has a code.
            const summary = evt.orchestratorReason ? null : summarizePayload(evt);
            const runId = !isTracker ? extractRunId(evt) : null;

            return (
              <li
                key={evt.id}
                data-testid={`timeline-event-${evt.id}`}
                data-event-family={isTracker ? 'tracker' : 'workflow'}
                className={
                  isTracker
                    ? 'rounded-md border border-gray-200 bg-white p-3 dark:border-gray-700 dark:bg-gray-900'
                    : 'rounded-md border border-indigo-200 bg-indigo-50/50 p-3 dark:border-indigo-800/60 dark:bg-indigo-950/30'
                }
              >
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex items-center gap-2">
                    <h3 className="text-sm font-semibold text-gray-900 dark:text-gray-100">
                      {formatEventTitle(evt.type, evt.data ?? {})}
                    </h3>
                    {!isTracker && (
                      <span
                        data-testid={`workflow-activity-badge-${evt.id}`}
                        className="inline-flex items-center rounded-full bg-indigo-100 px-2 py-0.5 text-[11px] font-medium text-indigo-800 dark:bg-indigo-900/60 dark:text-indigo-200"
                      >
                        Workflow activity
                      </span>
                    )}
                  </div>
                  <time
                    dateTime={evt.createdAt}
                    className="text-xs text-gray-500 dark:text-gray-400"
                  >
                    {formatTimestamp(evt.createdAt)}
                  </time>
                </div>

                {summary && (
                  <p className="mt-1.5 text-sm text-gray-700 dark:text-gray-300">{summary}</p>
                )}

                {evt.orchestratorReason && (
                  <div className="mt-1.5 text-sm text-gray-700 dark:text-gray-300">
                    <p className="text-xs font-medium text-gray-500 dark:text-gray-400">Decided by the Orchestrator</p>
                    <p className="whitespace-pre-line break-words" dir="auto">{evt.orchestratorReason}</p>
                  </div>
                )}

                {runId && (
                  <div className="mt-1.5">
                    <Link
                      to={`/runs/${encodeURIComponent(runId)}`}
                      className="text-xs font-medium text-indigo-700 hover:underline dark:text-indigo-300"
                    >
                      View workflow run →
                    </Link>
                  </div>
                )}

                <details className="mt-1.5 text-xs text-gray-500 dark:text-gray-400">
                  <summary className="w-fit cursor-pointer hover:text-gray-700 dark:hover:text-gray-200">
                    Details
                  </summary>
                  <p className="mt-1">
                    Event <code className="break-all font-mono">{evt.type}</code>, number {evt.sequenceNumber}
                  </p>
                  {Object.keys(evt.data ?? {}).length > 0 && (
                    <pre className="mt-1 max-h-48 overflow-auto whitespace-pre-wrap break-words font-mono">
                      {JSON.stringify(evt.data, null, 2)}
                    </pre>
                  )}
                </details>
              </li>
            );
          })}
        </ol>
      )}

      {hasMore && onLoadMore && (
        <div className="mt-3">
          <button
            type="button"
            disabled={loadingMore}
            onClick={onLoadMore}
            className="rounded-md border border-gray-300 px-3 py-1.5 text-xs font-medium text-gray-700 hover:bg-gray-50 disabled:opacity-50 dark:border-gray-600 dark:text-gray-200 dark:hover:bg-gray-800"
          >
            {loadingMore ? 'Loading more events…' : 'Load more events'}
          </button>
        </div>
      )}
    </section>
  );
}
