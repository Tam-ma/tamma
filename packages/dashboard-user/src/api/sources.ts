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
  /** The raw code. People read `stateText`. */
  state: string;
  /** The state and who it waits on, in words. */
  stateText: string;
  summary: string;
  /** When the thing itself last changed; null when that is not known. */
  changedAt: string | null;
  waitingOn: string | null;
  repository: string | null;
  issueId: string | null;
  pullRequestNumber: number | null;
  /** The text of the document, event or work item. */
  sections: Array<{ heading: string; text: string }>;
  /** What happened in a run, newest first. */
  steps: Array<{ at: string; text: string }>;
  /** The real issue, pull request, work item or run. */
  links: StatusSourceLink[];
}

export interface StatusSourceLink {
  label: string;
  url: string;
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
