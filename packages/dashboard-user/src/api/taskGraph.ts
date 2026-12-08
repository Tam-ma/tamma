/**
 * Story 2-15 (#138) — task dependency graph client:
 *   GET  /api/v1/task-graph?repository=&issueNumber=
 *   POST /api/v1/task-graph/analyze
 */

import { apiClient, type ApiClient } from './client';

export interface TaskGraphNode {
  id: string;
  description: string | null;
  kind: string | null;
  weight: number;
  dependsOn: string[];
  dependents: string[];
  downstream: string[];
  level: number;
  earliestStart: number;
  earliestFinish: number;
  slack: number;
  critical: boolean;
}

export interface TaskGraph {
  isValid: boolean;
  violations: { code: string; message: string }[];
  nodes: TaskGraphNode[];
  edges: { from: string; to: string }[];
  order: string[];
  levels: string[][];
  criticalPath: string[];
  criticalPathLength: number;
}

export interface TaskGraphResponse {
  documentId: string | null;
  graph: TaskGraph;
}

export async function getTaskGraph(
  repository: string,
  issueNumber: number,
  client: ApiClient = apiClient,
): Promise<TaskGraphResponse> {
  const qs = `?repository=${encodeURIComponent(repository)}&issueNumber=${issueNumber}`;
  return client.get<TaskGraphResponse>(`/api/v1/task-graph${qs}`);
}

export async function analyzeTaskGraph(
  tasks: unknown,
  client: ApiClient = apiClient,
): Promise<TaskGraphResponse> {
  return client.post<TaskGraphResponse>('/api/v1/task-graph/analyze', tasks);
}
