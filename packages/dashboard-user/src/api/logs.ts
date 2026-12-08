/**
 * Issue #284 — in-app log explorer client:
 *   GET /api/v1/logs?q=&level=&from=&to=&correlationId=&before=&size=
 * The server returns only the caller's organization's log lines, secrets redacted.
 */

import { apiClient, type ApiClient } from './client';

export interface LogEntry {
  timestamp: string;
  level: string;
  message: string;
  source: string | null;
  requestPath: string | null;
  requestId: string | null;
  correlationId: string | null;
  workflowInstanceId: string | null;
  exceptionType: string | null;
  exceptionMessage: string | null;
}

export interface LogSearchResult {
  entries: LogEntry[];
  nextBefore: number | null;
}

export interface LogSearchParams {
  q?: string | undefined;
  levels?: string[];
  from?: string;
  to?: string;
  correlationId?: string | undefined;
  before?: number | null;
  size?: number;
}

export async function searchLogs(params: LogSearchParams, client: ApiClient = apiClient): Promise<LogSearchResult> {
  const qs = new URLSearchParams();
  if (params.q) qs.set('q', params.q);
  if (params.levels && params.levels.length > 0) qs.set('level', params.levels.join(','));
  if (params.from) qs.set('from', params.from);
  if (params.to) qs.set('to', params.to);
  if (params.correlationId) qs.set('correlationId', params.correlationId);
  if (params.before != null) qs.set('before', String(params.before));
  if (params.size) qs.set('size', String(params.size));
  const query = qs.toString();
  return client.get<LogSearchResult>(`/api/v1/logs${query ? `?${query}` : ''}`);
}
