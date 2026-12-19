/**
 * D15-26 — REST client for ONE recorded event, the target of the status-answer
 * job's event links (`/events/{sequence}`):
 *   GET /api/engine/events/query?cursor={sequence+1}&limit=1
 * The engine group is member-readable (policy WorkflowsView = member/admin/owner),
 * tenant-scoped, newest-first with a `SequenceNumber < cursor` keyset, so the first
 * row is the event itself when it exists.
 */

import { apiClient, type ApiClient } from './client';

export interface RecordedEvent {
  id: string;
  type: string;
  tags: unknown;
  data: unknown;
  createdAt: string;
  issueNumber: number | null;
  sequenceNumber: number;
}

interface EventQueryResponse {
  events: RecordedEvent[];
}

/** Returns the event with exactly this sequence number, or null when there is none for the caller's tenant. */
export async function getEventBySequence(
  sequence: number,
  client: ApiClient = apiClient,
): Promise<RecordedEvent | null> {
  if (!Number.isSafeInteger(sequence) || sequence < 1) return null;
  const resp = await client.get<EventQueryResponse>(
    `/api/engine/events/query?cursor=${sequence + 1}&limit=1`,
  );
  const first = resp?.events?.[0];
  return first && first.sequenceNumber === sequence ? first : null;
}
