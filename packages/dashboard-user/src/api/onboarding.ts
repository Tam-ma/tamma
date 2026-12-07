/**
 * Story 18-4 — onboarding API client for the guided first run.
 *
 *   GET  /api/v1/onboarding/status                         — active repos per installation
 *   POST /api/workflows/definitions/single-issue-cycle/start — start the first run
 *   POST /api/v1/onboarding/complete                        — record ONBOARDING.COMPLETED.SUCCESS
 */

import { apiClient, type ApiClient } from './client';

export interface OnboardingRepo {
  repoId: number;
  fullName: string;
}

export interface OnboardingInstallation {
  installationId: number;
  accountLogin: string;
  accountType: string;
  suspended: boolean;
  repoCount: number;
  repos: OnboardingRepo[];
}

export interface OnboardingStatus {
  emailVerified: boolean;
  hasOrg: boolean;
  tenantId: string | null;
  hasInstallation: boolean;
  installationCount: number;
  installations: OnboardingInstallation[];
  /** True once a first run has started (ONBOARDING.COMPLETED.SUCCESS recorded). */
  hasFirstRun: boolean;
}

export interface StartRunResponse {
  instanceId: string;
}

/** The workflow the first run starts: Tamma's normal one-issue cycle. */
export const FIRST_RUN_WORKFLOW = 'single-issue-cycle';

/** GET /api/v1/onboarding/status */
export async function getOnboardingStatus(
  client: ApiClient = apiClient
): Promise<OnboardingStatus> {
  return client.get<OnboardingStatus>('/api/v1/onboarding/status');
}

/** Active repos on non-suspended installations, sorted by name. */
export function activeRepos(status: OnboardingStatus): string[] {
  const names = status.installations
    .filter((i) => !i.suspended)
    .flatMap((i) => i.repos.map((r) => r.fullName));
  return [...new Set(names)].sort();
}

/** POST /api/workflows/definitions/single-issue-cycle/start */
export async function startFirstRun(
  repository: string,
  issueNumber: number,
  client: ApiClient = apiClient
): Promise<StartRunResponse> {
  return client.post<StartRunResponse>(`/api/workflows/definitions/${FIRST_RUN_WORKFLOW}/start`, {
    input: { repository, issueNumber },
  });
}

/** POST /api/v1/onboarding/complete (idempotent) */
export async function completeOnboarding(client: ApiClient = apiClient): Promise<void> {
  await client.post<unknown>('/api/v1/onboarding/complete');
}
