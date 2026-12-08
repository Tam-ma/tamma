import { describe, it, expect, vi } from 'vitest';
import { ApiClient } from './client';
import { completeOnboarding, getOnboardingStatus, startFirstRun } from './onboarding';

describe('api/onboarding', () => {
  it('reads status from GET /api/v1/onboarding/status', async () => {
    const client = new ApiClient({ baseUrl: '' });
    const spy = vi.spyOn(client, 'get').mockResolvedValue({ installations: [] });
    await getOnboardingStatus(client);
    expect(spy).toHaveBeenCalledWith('/api/v1/onboarding/status');
  });

  it('starts the first run and records completion', async () => {
    const client = new ApiClient({ baseUrl: '' });
    const spy = vi.spyOn(client, 'post').mockResolvedValue({ instanceId: 'x' });
    const res = await startFirstRun('o/r', 3, client);
    expect(res.instanceId).toBe('x');
    expect(spy).toHaveBeenCalledWith('/api/workflows/definitions/single-issue-cycle/start', {
      input: { repository: 'o/r', issueNumber: 3 },
    });
    await completeOnboarding(client);
    expect(spy).toHaveBeenLastCalledWith('/api/v1/onboarding/complete');
  });
});
