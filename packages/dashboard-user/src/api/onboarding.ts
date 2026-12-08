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

/**
 * Story 18-4 AC5 — GitHub App installation settings.
 *
 *   GET /api/v1/onboarding/installations/{installationId}/settings — any member
 *   PUT /api/v1/onboarding/installations/{installationId}/settings — owner/admin
 */
export interface InstallationSettings {
  installationId: number;
  accountLogin: string;
  /** Branch runs start from and open pull requests against; null means `main`. */
  defaultBranch: string | null;
  /** Off: the loop picks up no issues on its own; only runs a person starts. */
  autoRun: boolean;
  /** Labels that mark an issue for Tamma; empty means `tamma:auto`. */
  triggerLabels: string[];
}

export interface InstallationSettingsInput {
  defaultBranch: string | null;
  autoRun: boolean;
  triggerLabels: string[];
}

/** GET /api/v1/onboarding/installations/settings — every installation of the active org. */
export async function listInstallationSettings(
  client: ApiClient = apiClient
): Promise<InstallationSettings[]> {
  const res = await client.get<{ items: InstallationSettings[] }>(
    '/api/v1/onboarding/installations/settings'
  );
  return res.items;
}

export async function getInstallationSettings(
  installationId: number,
  client: ApiClient = apiClient
): Promise<InstallationSettings> {
  return client.get<InstallationSettings>(
    `/api/v1/onboarding/installations/${installationId}/settings`
  );
}

export async function saveInstallationSettings(
  installationId: number,
  input: InstallationSettingsInput,
  client: ApiClient = apiClient
): Promise<InstallationSettings> {
  return client.put<InstallationSettings>(
    `/api/v1/onboarding/installations/${installationId}/settings`,
    input
  );
}

/** "a, b ,,c" → ["a", "b", "c"] */
export function parseLabels(text: string): string[] {
  return text
    .split(',')
    .map((l) => l.trim())
    .filter((l) => l.length > 0);
}
