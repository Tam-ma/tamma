import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { ApiKeysPage } from './ApiKeysPage';
import { ApiError } from '../../api/client';

const { mockApi } = vi.hoisted(() => ({
  mockApi: { listMyApiKeys: vi.fn(), createMyApiKey: vi.fn(), revokeMyApiKey: vi.fn() },
}));

vi.mock('../../api/account', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../api/account')>();
  return { ...actual, ...mockApi };
});

const ACTIVE = {
  id: 'k1',
  keyPrefix: 'tamma_sk_us_aaaa',
  label: 'CI pipeline',
  ownerId: 'u1',
  lastUsedAt: null,
  createdAt: '2026-01-02T00:00:00.000Z',
  revokedAt: null,
};
const REVOKED = { ...ACTIVE, id: 'k2', label: 'Old key', revokedAt: '2026-02-01T00:00:00.000Z' };

beforeEach(() => {
  vi.clearAllMocks();
  mockApi.listMyApiKeys.mockResolvedValue([ACTIVE, REVOKED]);
});

describe('ApiKeysPage', () => {
  it('lists active keys and hides revoked ones', async () => {
    render(<ApiKeysPage />);
    expect(await screen.findByText('CI pipeline')).toBeInTheDocument();
    expect(screen.queryByText('Old key')).not.toBeInTheDocument();
    expect(screen.getByText('Never')).toBeInTheDocument();
  });

  it('shows an empty state', async () => {
    mockApi.listMyApiKeys.mockResolvedValue([]);
    render(<ApiKeysPage />);
    expect(await screen.findByText('No API keys yet.')).toBeInTheDocument();
  });

  it('creates a key and shows the raw key once', async () => {
    mockApi.createMyApiKey.mockResolvedValue({
      id: 'k3',
      key: 'tamma_sk_us_secretvalue',
      prefix: 'tamma_sk_us_secr',
      label: 'deploy',
      createdAt: '2026-03-01T00:00:00.000Z',
    });
    render(<ApiKeysPage />);
    await screen.findByText('CI pipeline');
    fireEvent.change(screen.getByLabelText('New key label'), { target: { value: ' deploy ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create key' }));
    expect(await screen.findByText('tamma_sk_us_secretvalue')).toBeInTheDocument();
    expect(mockApi.createMyApiKey).toHaveBeenCalledWith('deploy');
    expect(screen.getByLabelText('New key label')).toHaveValue('');

    fireEvent.click(screen.getByRole('button', { name: 'Dismiss' }));
    expect(screen.queryByText('tamma_sk_us_secretvalue')).not.toBeInTheDocument();
  });

  it('revokes a key after confirmation and reloads', async () => {
    vi.spyOn(globalThis, 'confirm').mockReturnValue(true);
    mockApi.revokeMyApiKey.mockResolvedValue(undefined);
    render(<ApiKeysPage />);
    await screen.findByText('CI pipeline');
    mockApi.listMyApiKeys.mockResolvedValue([]);
    fireEvent.click(screen.getByRole('button', { name: 'Revoke' }));
    await waitFor(() => expect(mockApi.revokeMyApiKey).toHaveBeenCalledWith('k1'));
    expect(await screen.findByText('No API keys yet.')).toBeInTheDocument();
  });

  it('does not revoke when the user cancels', async () => {
    vi.spyOn(globalThis, 'confirm').mockReturnValue(false);
    render(<ApiKeysPage />);
    await screen.findByText('CI pipeline');
    fireEvent.click(screen.getByRole('button', { name: 'Revoke' }));
    expect(mockApi.revokeMyApiKey).not.toHaveBeenCalled();
  });

  it('shows the server error when loading fails', async () => {
    mockApi.listMyApiKeys.mockRejectedValue(new ApiError(400, 'bad', { error: 'no_active_organization' }));
    render(<ApiKeysPage />);
    expect(await screen.findByRole('alert')).toHaveTextContent('no_active_organization');
  });
});
