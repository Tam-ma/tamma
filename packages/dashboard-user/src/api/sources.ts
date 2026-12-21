/**
 * One source a status answer links to (`/sources/{kind}/{id}`), read again now
 * with the caller's own access: GET /api/chat/sources/{kind}/{id}. The API
 * answers 404 both for a source that does not exist and for one the person may
 * not see.
 */

import { ApiError, apiClient, type ApiClient } from './client';

export interface StatusSource {
  kind: string;
  title: string;
  state: string;
  summary: string;
  observedAt: string;
  waitingOn: string | null;
  repository: string | null;
  issueId: string | null;
  pullRequestNumber: number | null;
}

/** The source, or null when there is none this person can see. */
export async function getSource(kind: string, id: string, client: ApiClient = apiClient): Promise<StatusSource | null> {
  try {
    return await client.get<StatusSource>(`/api/chat/sources/${encodeURIComponent(kind)}/${encodeURIComponent(id)}`);
  } catch (err) {
    if (err instanceof ApiError && err.status === 404) return null;
    throw err;
  }
}
