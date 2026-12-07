// @vitest-environment jsdom
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { AuthorizationsPanel } from '../AuthorizationsPanel.js';
import type { ActionAuthorization } from '../../../../services/admin/actions-policy-api-client.js';

const mockListAuthorizations = vi.fn();
const mockDecideAuthorization = vi.fn();
const mockListApprovalMemory = vi.fn();
const mockRemoveApprovalMemory = vi.fn();

vi.mock('../../../../services/admin/actions-policy-api-client.js', () => ({
  actionsPolicyApi: {
    listAuthorizations: (...args: unknown[]) => mockListAuthorizations(...args),
    decideAuthorization: (...args: unknown[]) => mockDecideAuthorization(...args),
    listApprovalMemory: (...args: unknown[]) => mockListApprovalMemory(...args),
    removeApprovalMemory: (...args: unknown[]) => mockRemoveApprovalMemory(...args),
  },
}));

function makeRow(overrides?: Partial<ActionAuthorization>): ActionAuthorization {
  return {
    id: 'aaaaaaaa-0000-0000-0000-000000000001',
    correlationId: 'run-42',
    targetKind: 'action',
    targetKey: 'effect:deploy.production',
    state: 'pending',
    requestedAtUtc: '2026-08-21T09:00:00Z',
    decidedAtUtc: null,
    decidedByUserId: null,
    expiresAtUtc: '2026-08-22T09:00:00Z',
    consumedAtUtc: null,
    autonomyLevelAtRequest: 70,
    reason: 'production deploy below the dial',
    expired: false,
    ...overrides,
  };
}

function setup(rows: ActionAuthorization[]) {
  mockListAuthorizations.mockResolvedValue({
    state: 'pending',
    count: rows.length,
    authorizations: rows,
  });
  mockDecideAuthorization.mockResolvedValue({
    id: rows[0]?.id ?? 'x',
    state: 'granted',
    correlationId: 'run-42',
    targetKind: 'action',
    targetKey: 'effect:deploy.production',
    decidedAtUtc: '2026-08-21T10:00:00Z',
    decidedByUserId: 'u-1',
    expiresAtUtc: null,
    reason: null,
  });
  mockListApprovalMemory.mockResolvedValue({ count: 0, entries: [] });
  mockRemoveApprovalMemory.mockResolvedValue({ id: 'm-1', removed: true });
}

const memoryEntry = {
  id: 'm-1',
  shape: 'npm test · tail -n <1 arg>',
  actionKey: 'tool:shell_execute',
  decision: 'allow' as const,
  decidedByUserId: 'u-1',
  fromAuthorizationId: 'aaaaaaaa-0000-0000-0000-000000000001',
  createdAtUtc: '2026-08-21T10:00:00Z',
};

describe('AuthorizationsPanel', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('shows an error banner with retry when the list fails', async () => {
    mockListAuthorizations.mockRejectedValue(new Error('boom'));
    mockListApprovalMemory.mockResolvedValue({ count: 0, entries: [] });
    render(<AuthorizationsPanel />);
    expect(
      await screen.findByText('Failed to load pending authorizations'),
    ).toBeInTheDocument();
    expect(screen.getByText('boom')).toBeInTheDocument();
    expect(screen.getByText('Retry')).toBeInTheDocument();
  });

  it('explains what the list is for when it is empty', async () => {
    setup([]);
    render(<AuthorizationsPanel />);
    const empty = await screen.findByTestId('authorizations-empty');
    expect(empty).toHaveTextContent('Nothing is waiting on a person.');
    expect(empty).toHaveTextContent('production deploy below the autonomy dial');
  });

  it('lists pending rows with the action, run and dial-at-request', async () => {
    setup([makeRow()]);
    render(<AuthorizationsPanel />);

    const row = await screen.findByTestId(
      'authorization-row-aaaaaaaa-0000-0000-0000-000000000001',
    );
    expect(row).toHaveTextContent('effect:deploy.production');
    expect(row).toHaveTextContent('run run-42');
    expect(row).toHaveTextContent('70');
    expect(row).toHaveTextContent('production deploy below the dial');
  });

  it('approves through POST …/decide with granted and reloads', async () => {
    setup([makeRow()]);
    render(<AuthorizationsPanel />);

    await userEvent.click(await screen.findByLabelText('Approve effect:deploy.production'));

    await waitFor(() =>
      expect(mockDecideAuthorization).toHaveBeenCalledWith(
        'aaaaaaaa-0000-0000-0000-000000000001',
        'granted',
      ),
    );
    // One load on mount + one reload after the decision.
    await waitFor(() => expect(mockListAuthorizations).toHaveBeenCalledTimes(2));
  });

  it('denies through POST …/decide with denied', async () => {
    setup([makeRow()]);
    render(<AuthorizationsPanel />);

    await userEvent.click(await screen.findByLabelText('Deny effect:deploy.production'));

    await waitFor(() =>
      expect(mockDecideAuthorization).toHaveBeenCalledWith(
        'aaaaaaaa-0000-0000-0000-000000000001',
        'denied',
      ),
    );
  });

  it('hides the decision buttons on an expired row', async () => {
    setup([makeRow({ expired: true })]);
    render(<AuthorizationsPanel />);

    await screen.findByTestId('authorization-row-aaaaaaaa-0000-0000-0000-000000000001');
    expect(screen.queryByLabelText('Approve effect:deploy.production')).not.toBeInTheDocument();
    expect(
      screen.getByTestId('authorization-expired-aaaaaaaa-0000-0000-0000-000000000001'),
    ).toHaveTextContent('Expired');
  });

  it('surfaces a failed decision (e.g. already decided → 409) as an alert', async () => {
    setup([makeRow()]);
    mockDecideAuthorization.mockRejectedValue(
      new Error('no pending, unexpired authorization with that id could be decided'),
    );
    render(<AuthorizationsPanel />);

    await userEvent.click(await screen.findByLabelText('Approve effect:deploy.production'));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'no pending, unexpired authorization',
    );
  });
  it('offers always-approve only on rows with a shape, and sends remember: true', async () => {
    setup([makeRow({ shape: 'npm test · tail -n <1 arg>' })]);
    render(<AuthorizationsPanel />);

    await userEvent.click(await screen.findByLabelText('Always approve npm test · tail -n <1 arg>'));

    await waitFor(() =>
      expect(mockDecideAuthorization).toHaveBeenCalledWith(
        'aaaaaaaa-0000-0000-0000-000000000001',
        'granted',
        undefined,
        true,
      ),
    );
    // Memory reloads after an always answer.
    await waitFor(() => expect(mockListApprovalMemory).toHaveBeenCalledTimes(2));
  });

  it('shows no always buttons on a row that cannot be remembered', async () => {
    setup([makeRow()]);
    render(<AuthorizationsPanel />);

    await screen.findByLabelText('Approve effect:deploy.production');
    expect(screen.queryByText('Always approve')).not.toBeInTheDocument();
  });

  it('says when an always answer could not be remembered', async () => {
    setup([makeRow({ shape: 'npm test' })]);
    mockDecideAuthorization.mockResolvedValue({
      id: 'aaaaaaaa-0000-0000-0000-000000000001',
      state: 'denied',
      rememberError: 'This request cannot be remembered, so only this one answer was recorded.',
    });
    render(<AuthorizationsPanel />);

    await userEvent.click(await screen.findByLabelText('Always deny npm test'));

    expect(await screen.findByRole('status')).toHaveTextContent('cannot be remembered');
  });

  it('lists remembered answers even when nothing is pending, and removes one', async () => {
    setup([]);
    mockListApprovalMemory.mockResolvedValue({ count: 1, entries: [memoryEntry] });
    render(<AuthorizationsPanel />);

    const row = await screen.findByTestId('approval-memory-row-m-1');
    expect(row).toHaveTextContent('npm test · tail -n <1 arg>');
    expect(row).toHaveTextContent('Always approve');

    await userEvent.click(screen.getByLabelText('Remove remembered answer npm test · tail -n <1 arg>'));

    await waitFor(() => expect(mockRemoveApprovalMemory).toHaveBeenCalledWith('m-1'));
    await waitFor(() => expect(mockListApprovalMemory).toHaveBeenCalledTimes(2));
  });

  it('keeps pending rows visible when remembered answers fail to load', async () => {
    setup([makeRow()]);
    mockListApprovalMemory.mockRejectedValue(new Error('memory down'));
    render(<AuthorizationsPanel />);

    await screen.findByTestId('authorization-row-aaaaaaaa-0000-0000-0000-000000000001');
    expect(await screen.findByText('memory down')).toBeInTheDocument();
  });
  it('shows a failed remove even when nothing is pending', async () => {
    setup([]);
    mockListApprovalMemory.mockResolvedValue({ count: 1, entries: [memoryEntry] });
    mockRemoveApprovalMemory.mockRejectedValue(new Error('forbidden'));
    render(<AuthorizationsPanel />);

    await userEvent.click(await screen.findByLabelText('Remove remembered answer npm test · tail -n <1 arg>'));

    expect(await screen.findByRole('alert')).toHaveTextContent('forbidden');
  });
});
