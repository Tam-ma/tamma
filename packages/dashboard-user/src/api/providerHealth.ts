/**
 * Provider health for the top bar's provider-health control (port of
 * tamma-desktop #630). Server contract: GET /api/providers/health/providers
 * (apps/tamma-elsa/src/Tamma.Api/Endpoints/ProviderEndpoints.cs,
 * ListProviderHealth) returns one row per tracked provider with its breaker
 * state and, when the Orchestrator told a problem that has not ended, that
 * problem.
 */

import { apiClient } from './client';

export type ProviderProblemKind =
  | 'out_of_usage'
  | 'needs_key'
  | 'not_responding'
  | 'payment_due'
  | 'subscription_unusable';

const PROBLEM_KINDS: readonly string[] = [
  'out_of_usage',
  'needs_key',
  'not_responding',
  'payment_due',
  'subscription_unusable',
];

export interface ProviderHealthRow {
  providerKey: string;
  state: 'Closed' | 'Open' | 'HalfOpen';
  failureCount: number;
  lastSuccess: string | null;
  lastFailure: string | null;
  circuitOpenUntil: string | null;
  problem: {
    kind: ProviderProblemKind | string;
    fallback: string | null;
    until: string | null;
    since: string;
  } | null;
}

/** What the list shows for one provider. */
export type ProviderStatus = ProviderProblemKind | 'recovering' | 'ready';

export function providerStatus(row: ProviderHealthRow): ProviderStatus {
  const kind = row.problem?.kind;
  // A breaker past its cooldown is being tried again, whatever problem was told.
  if (row.state === 'HalfOpen') return 'recovering';
  if (kind && PROBLEM_KINDS.includes(kind)) return kind as ProviderProblemKind;
  if (row.state === 'Open') return 'not_responding';
  return 'ready';
}

/** A provider that can't take work now (counted on the control). */
export function isIssue(status: ProviderStatus): boolean {
  return status !== 'ready' && status !== 'recovering';
}

export function fetchProviderHealth(): Promise<ProviderHealthRow[]> {
  return apiClient.get<ProviderHealthRow[]>('/api/providers/health/providers');
}
