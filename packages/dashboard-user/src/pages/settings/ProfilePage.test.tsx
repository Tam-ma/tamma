import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { ProfilePage } from './ProfilePage';
import { ApiError } from '../../api/client';

const { mockAuth, mockApi } = vi.hoisted(() => ({
  mockAuth: vi.fn(),
  mockApi: { updateProfile: vi.fn() },
}));

vi.mock('../../hooks/useAuth', () => ({ useAuth: () => mockAuth() }));
vi.mock('../../api/account', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../api/account')>();
  return { ...actual, updateProfile: mockApi.updateProfile };
});

const updateUser = vi.fn();

beforeEach(() => {
  vi.clearAllMocks();
  mockAuth.mockReturnValue({
    user: { id: 'u1', email: 'm@acme.dev', displayName: 'Old Name', tenantId: 't1', role: 'member' },
    updateUser,
  });
});

describe('ProfilePage', () => {
  it('shows the email read-only and the current display name', () => {
    render(<ProfilePage />);
    expect(screen.getByText('m@acme.dev')).toBeInTheDocument();
    expect(screen.getByLabelText('Display name')).toHaveValue('Old Name');
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
  });

  it('saves a trimmed name and refreshes the session', async () => {
    mockApi.updateProfile.mockResolvedValue({ id: 'u1', email: 'm@acme.dev', displayName: 'New' });
    render(<ProfilePage />);
    fireEvent.change(screen.getByLabelText('Display name'), { target: { value: '  New  ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(screen.getByText('Saved.')).toBeInTheDocument());
    expect(mockApi.updateProfile).toHaveBeenCalledWith('New');
    // Updates the in-memory user in place — no /api/auth/me reload, which
    // would flip `loading` and make AuthGuard unmount the page.
    expect(updateUser).toHaveBeenCalledWith({ displayName: 'New' });
  });

  it('does not allow saving a blank name', () => {
    render(<ProfilePage />);
    fireEvent.change(screen.getByLabelText('Display name'), { target: { value: '   ' } });
    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
  });

  it('shows the server error when saving fails', async () => {
    mockApi.updateProfile.mockRejectedValue(new ApiError(400, 'bad', { error: 'Display name too long' }));
    render(<ProfilePage />);
    fireEvent.change(screen.getByLabelText('Display name'), { target: { value: 'X' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Display name too long');
  });
});
