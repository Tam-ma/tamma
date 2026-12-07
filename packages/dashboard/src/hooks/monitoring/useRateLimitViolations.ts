/**
 * Issue #439 — API-key rate-limit violation counts for the active tenant.
 *
 * Reads `GET /api/v1/orgs/{tenantId}/audit/rate-limit-violations` (tenant admin
 * or higher). The response carries key ids and short display prefixes only,
 * never key values. With no active tenant the read is skipped (fail-closed —
 * never cross-tenant).
 */

import { useCallback, useRef, useState } from 'react';

export interface KeyViolationCount {
  apiKeyId: string;
  apiKeyPrefix: string | null;
  count: number;
  lastSeenAt: string;
}

export interface RateLimitViolations {
  total: number;
  truncated: boolean;
  keys: KeyViolationCount[];
}

export type RateLimitViolationsState =
  | { kind: 'idle' }
  | { kind: 'ok'; data: RateLimitViolations }
  | { kind: 'no-tenant' }
  | { kind: 'forbidden' }
  | { kind: 'error'; message: string };

export interface UseRateLimitViolationsResult {
  state: RateLimitViolationsState;
  loading: boolean;
  lastUpdated: Date | null;
  load: (range: { start: Date; end: Date }) => Promise<void>;
}

interface MeResponse {
  user?: { tenantId?: string | null } | null;
}

const API_BASE = import.meta.env.VITE_API_BASE_URL ?? '';

async function getJson(url: string): Promise<{ status: number; body: unknown }> {
  const res = await fetch(url, {
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
  });
  let body: unknown;
  try {
    body = await res.json();
  } catch {
    body = null;
  }
  return { status: res.ok ? 200 : res.status, body };
}

export function useRateLimitViolations(): UseRateLimitViolationsResult {
  const [state, setState] = useState<RateLimitViolationsState>({ kind: 'idle' });
  const [loading, setLoading] = useState(false);
  const [lastUpdated, setLastUpdated] = useState<Date | null>(null);
  // Only the newest load may update state, so a slow older response never
  // overwrites a newer one.
  const latest = useRef(0);

  const load = useCallback(async (range: { start: Date; end: Date }): Promise<void> => {
    const seq = ++latest.current;
    const isCurrent = (): boolean => seq === latest.current;
    setLoading(true);
    try {
      const me = await getJson(`${API_BASE}/api/auth/me`);
      if (!isCurrent()) return;
      if (me.status !== 200) {
        const message = (me.body as { error?: string } | null)?.error ?? `HTTP ${me.status}`;
        setState({ kind: 'error', message });
        return;
      }
      const tenantId = (me.body as MeResponse | null)?.user?.tenantId ?? null;
      if (tenantId === null || tenantId === '') {
        setState({ kind: 'no-tenant' });
        return;
      }
      const params = new URLSearchParams({
        from: range.start.toISOString(),
        to: range.end.toISOString(),
      });
      const res = await getJson(
        `${API_BASE}/api/v1/orgs/${encodeURIComponent(tenantId)}/audit/rate-limit-violations?${params.toString()}`
      );
      if (!isCurrent()) return;
      if (res.status === 403) {
        setState({ kind: 'forbidden' });
      } else if (res.status !== 200) {
        const message = (res.body as { error?: string } | null)?.error ?? `HTTP ${res.status}`;
        setState({ kind: 'error', message });
      } else {
        const body = res.body as Partial<RateLimitViolations> | null;
        setState({
          kind: 'ok',
          data: {
            total: body?.total ?? 0,
            truncated: body?.truncated ?? false,
            keys: body?.keys ?? [],
          },
        });
      }
      setLastUpdated(new Date());
    } catch (err) {
      if (isCurrent()) {
        setState({ kind: 'error', message: err instanceof Error ? err.message : 'Request failed' });
      }
    } finally {
      if (isCurrent()) setLoading(false);
    }
  }, []);

  return { state, loading, lastUpdated, load };
}
