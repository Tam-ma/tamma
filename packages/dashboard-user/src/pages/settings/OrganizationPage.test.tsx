import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { OrganizationPage } from './OrganizationPage';
import { ApiError } from '../../api/client';

const { mockAuth, mockApi } = vi.hoisted(() => ({
  mockAuth: vi.fn(),
  mockApi: { getOrg: vi.fn(), renameOrg: vi.fn() },
}));

vi.mock('../../hooks/useAuth', () => ({ useAuth: () => mockAuth() }));
vi.mock('../../api/account', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../../api/account')>();
  return { ...actual, getOrg: mockApi.getOrg, renameOrg: mockApi.renameOrg };
});

const ORG = {
  id: 't1',
  name: 'Acme',
  slug: 'acme',
  type: 'team',
  plan: 'free',
  ownerId: 'u1',
  createdAt: '2026-01-02T00:00:00.000Z',
};


function asRole(role: string, tenantId: string | null = 't1'): void {
  mockAuth.mockReturnValue({
    user: { id: 'u1', email: 'a@acme.dev', displayName: 'A', tenantId, role },
  });
}

beforeEach(() => {
  vi.clearAllMocks();
  mockApi.getOrg.mockResolvedValue(ORG);
});

describe('OrganizationPage', () => {
  it('loads the active organization by the session tenant id', async () => {
    asRole('owner');
    render(<OrganizationPage />);
    expect(await screen.findByLabelText('Name')).toHaveValue('Acme');
    expect(mockApi.getOrg).toHaveBeenCalledWith('t1');
    expect(screen.getByText('acme')).toBeInTheDocument();
  });

  it('lets an admin rename the organization', async () => {
    asRole('admin');
    mockApi.renameOrg.mockResolvedValue({ ...ORG, name: 'Acme Labs' });
    render(<OrganizationPage />);
    fireEvent.change(await screen.findByLabelText('Name'), { target: { value: ' Acme Labs ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(screen.getByText('Saved.')).toBeInTheDocument());
    expect(mockApi.renameOrg).toHaveBeenCalledWith('t1', 'Acme Labs');
  });

  it('shows a member a read-only view with no form', async () => {
    asRole('member');
    render(<OrganizationPage />);
    expect(await screen.findByText('Acme')).toBeInTheDocument();
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument();
  });

  it('shows the server error when a rename is refused', async () => {
    asRole('admin');
    mockApi.renameOrg.mockRejectedValue(new ApiError(403, 'forbidden', { error: 'Requires admin role or higher' }));
    render(<OrganizationPage />);
    fireEvent.change(await screen.findByLabelText('Name'), { target: { value: 'Other' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Requires admin role or higher');
  });

  it('clears a load error when the active organization changes', async () => {
    asRole('owner', 't-bad');
    mockApi.getOrg.mockRejectedValueOnce(new ApiError(404, 'nf', { error: 'Organization not found' }));
    const { rerender } = render(<OrganizationPage />);
    expect(await screen.findByRole('alert')).toHaveTextContent('Organization not found');
    asRole('owner', 't1');
    rerender(<OrganizationPage />);
    expect(await screen.findByLabelText('Name')).toHaveValue('Acme');
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('says so when the user has no organization', () => {
    asRole('member', null);
    render(<OrganizationPage />);
    expect(screen.getByText('You are not in an organization.')).toBeInTheDocument();
    expect(mockApi.getOrg).not.toHaveBeenCalled();
  });
});
