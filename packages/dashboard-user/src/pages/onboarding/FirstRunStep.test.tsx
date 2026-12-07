/**
 * FirstRunStep tests (Story 18-4 AC6): repo list from onboarding status,
 * start via the tenant workflow-start endpoint, onboarding marked complete.
 */

import { describe, it, expect, vi, afterEach, type MockInstance } from 'vitest';
import { render, screen, cleanup, fireEvent, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { ApiClient, ApiError } from '../../api/client';
import type { OnboardingStatus } from '../../api/onboarding';
import { FirstRunStep } from './FirstRunStep';

const STATUS: OnboardingStatus = {
  emailVerified: true,
  hasOrg: true,
  tenantId: 't-1',
  hasInstallation: true,
  installationCount: 2,
  installations: [
    {
      installationId: 1,
      accountLogin: 'acme',
      accountType: 'Organization',
      suspended: false,
      repoCount: 2,
      repos: [
        { repoId: 11, fullName: 'acme/web' },
        { repoId: 10, fullName: 'acme/api' },
      ],
    },
    {
      installationId: 2,
      accountLogin: 'old',
      accountType: 'User',
      suspended: true,
      repoCount: 1,
      repos: [{ repoId: 20, fullName: 'old/thing' }],
    },
  ],
};

function setup(status: OnboardingStatus = STATUS): { post: MockInstance<ApiClient['post']> } {
  const client = new ApiClient({ baseUrl: '' });
  vi.spyOn(client, 'get').mockResolvedValue(status);
  const post = vi.spyOn(client, 'post');
  render(
    <MemoryRouter>
      <FirstRunStep client={client} />
    </MemoryRouter>
  );
  return { post };
}

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe('FirstRunStep', () => {
  it('lists active repos from non-suspended installations, sorted', async () => {
    setup();
    const select = await screen.findByRole('combobox', { name: /repository/i });
    const options = Array.from((select as HTMLSelectElement).options).map((o) => o.value);
    expect(options).toEqual(['acme/api', 'acme/web']);
    expect(screen.getByRole('button', { name: /start first run/i })).toBeDisabled();
  });

  it('starts single-issue-cycle on the chosen issue and completes onboarding', async () => {
    const { post } = setup();
    post.mockResolvedValueOnce({ instanceId: 'wf-123' }).mockResolvedValueOnce({ completed: true });

    await screen.findByRole('combobox', { name: /repository/i });
    fireEvent.change(screen.getByRole('combobox', { name: /repository/i }), {
      target: { value: 'acme/web' },
    });
    fireEvent.change(screen.getByRole('spinbutton', { name: /issue number/i }), {
      target: { value: '42' },
    });
    fireEvent.click(screen.getByRole('button', { name: /start first run/i }));

    expect(await screen.findByText(/first run started/i)).toBeInTheDocument();
    expect(screen.getByText('wf-123')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: /follow it in tasks/i })).toHaveAttribute(
      'href',
      '/tasks'
    );
    expect(post).toHaveBeenNthCalledWith(1, '/api/workflows/definitions/single-issue-cycle/start', {
      input: { repository: 'acme/web', issueNumber: 42 },
    });
    expect(post).toHaveBeenNthCalledWith(2, '/api/v1/onboarding/complete');
  });

  it('shows a permission message on 403 and does not complete onboarding', async () => {
    const { post } = setup();
    post.mockRejectedValue(new ApiError(403, 'Forbidden', { error: 'repository_not_authorized' }));

    await screen.findByRole('combobox', { name: /repository/i });
    fireEvent.change(screen.getByRole('spinbutton', { name: /issue number/i }), {
      target: { value: '7' },
    });
    fireEvent.click(screen.getByRole('button', { name: /start first run/i }));

    expect(await screen.findByRole('alert')).toHaveTextContent(/permission/i);
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('tells the user to activate a repo when none are active', async () => {
    setup({ ...STATUS, installations: [] });
    await waitFor(() => expect(screen.getByText(/no active repositories/i)).toBeInTheDocument());
    expect(screen.queryByRole('button', { name: /start first run/i })).not.toBeInTheDocument();
  });
});
