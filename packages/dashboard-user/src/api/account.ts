/**
 * Account settings API (issue #438) — profile, organization and personal
 * API keys for the signed-in user.
 *
 * Server contracts (apps/tamma-elsa/src/Tamma.Api):
 *
 *   PATCH  /api/auth/me                 { displayName } → { id, email, displayName }
 *   GET    /api/auth/me/keys            → { apiKeys: ApiKeyEntry[] }
 *   POST   /api/auth/me/keys            { label } → { id, key, prefix, label, createdAt }
 *   DELETE /api/auth/me/keys/{keyId}    → { ok: true }
 *     Owner and organization come from the session, never the path, so any
 *     member can use these and none can reach another user's keys.
 *
 *   GET    /api/v1/orgs/{tenantId}            → OrgInfo (any member)
 *   PUT    /api/v1/orgs/{tenantId}/settings   { name } → OrgInfo (admin/owner)
 */

import { apiClient } from './client';

export interface ProfileUpdateResponse {
  id: string;
  email: string;
  displayName: string | null;
}

export interface ApiKeyEntry {
  id: string;
  keyPrefix: string;
  label: string | null;
  ownerId: string;
  lastUsedAt: string | null;
  createdAt: string;
  revokedAt: string | null;
}

export interface CreatedApiKey {
  id: string;
  /** The raw key — returned once, never stored by the client. */
  key: string;
  prefix: string;
  label: string | null;
  createdAt: string;
}

export interface OrgInfo {
  id: string;
  name: string;
  slug: string;
  type: string;
  plan: string;
  ownerId: string | null;
  createdAt: string;
}

export async function updateProfile(displayName: string): Promise<ProfileUpdateResponse> {
  return apiClient.patch<ProfileUpdateResponse>('/api/auth/me', { displayName });
}

export async function listMyApiKeys(): Promise<ApiKeyEntry[]> {
  const res = await apiClient.get<{ apiKeys: ApiKeyEntry[] }>('/api/auth/me/keys');
  return res.apiKeys ?? [];
}

export async function createMyApiKey(label: string): Promise<CreatedApiKey> {
  return apiClient.post<CreatedApiKey>('/api/auth/me/keys', { label });
}

export async function revokeMyApiKey(keyId: string): Promise<void> {
  await apiClient.delete(`/api/auth/me/keys/${encodeURIComponent(keyId)}`);
}

export async function getOrg(tenantId: string): Promise<OrgInfo> {
  return apiClient.get<OrgInfo>(`/api/v1/orgs/${encodeURIComponent(tenantId)}`);
}

export async function renameOrg(tenantId: string, name: string): Promise<OrgInfo> {
  return apiClient.put<OrgInfo>(`/api/v1/orgs/${encodeURIComponent(tenantId)}/settings`, { name });
}

/** Pulls the server's `{ error }` message out of an ApiError body, if any. */
export function errorMessage(err: unknown, fallback: string): string {
  const body: unknown = (err as { body?: unknown } | null)?.body;
  if (typeof body === 'object' && body !== null) {
    const message: unknown = (body as { error?: unknown }).error;
    if (typeof message === 'string' && message.length > 0) return message;
  }
  return fallback;
}
