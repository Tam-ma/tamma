// @vitest-environment jsdom
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { AssigneePicker } from '../AssigneePicker.js';
import {
  trackerApi,
  type AssignableMemberResponse,
} from '../../../services/tracker/tracker-api-client.js';

const ALICE = { userId: 'u-1', role: 'admin', name: 'Alice Example', canBeAssigned: true };
const SAM = { userId: 'u-2', role: 'member', name: 'Sam Example', canBeAssigned: false };

function renderPicker(value: string | null, members: AssignableMemberResponse[]) {
  const load = vi
    .spyOn(trackerApi, 'getAssignable')
    .mockResolvedValue({ source: 'audience-resolver', members });
  const view = render(<AssigneePicker workItemId="wi-1" value={value} onChange={vi.fn()} />);
  return { load, ...view };
}

describe('AssigneePicker', () => {
  afterEach(() => vi.restoreAllMocks());

  it('asks for the people this item can be given to, and offers only them', async () => {
    const { load } = renderPicker(null, [ALICE, { userId: 'u-3', role: 'member', name: null }]);

    expect(await screen.findByRole('option', { name: 'Alice Example (admin)' })).toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'Member without a name (member)' })).toBeInTheDocument();
    expect(screen.getByLabelText('Assignee').querySelectorAll('option')).toHaveLength(3);
    expect(screen.queryByTestId('assignee-note')).not.toBeInTheDocument();
    expect(load).toHaveBeenCalledWith('wi-1');
  });

  it('keeps a current assignee who lost access, until someone else is chosen', async () => {
    const { rerender } = renderPicker('u-2', [ALICE, SAM]);

    expect(await screen.findByRole('option', { name: 'Sam Example (member)' })).toBeInTheDocument();
    expect(screen.getByLabelText('Assignee')).toHaveDisplayValue('Sam Example (member)');
    expect(screen.getByTestId('assignee-note')).toHaveTextContent(
      'This person can no longer read the repository.',
    );

    rerender(<AssigneePicker workItemId="wi-1" value="u-1" onChange={vi.fn()} />);

    expect(screen.queryByRole('option', { name: /Sam Example/ })).not.toBeInTheDocument();
    expect(screen.queryByTestId('assignee-note')).not.toBeInTheDocument();
  });

  it('keeps an assignee who left the organization, without showing their id', async () => {
    const { container } = renderPicker('u-gone', [ALICE]);

    expect(await screen.findByRole('option', { name: 'Not in the member list' })).toBeInTheDocument();
    expect(screen.getByLabelText('Assignee')).toHaveDisplayValue('Not in the member list');
    expect(container).not.toHaveTextContent('u-gone');
  });

  it.each([
    [false, 'No one in this organization can be assigned to this item.'],
    [true, "No one can be assigned: this project's repository is not registered."],
  ])('explains an empty list and still allows unassigning', async (repositoryNotRegistered, note) => {
    vi.spyOn(trackerApi, 'getAssignable').mockResolvedValue({
      source: 'audience-resolver',
      members: [SAM],
      repositoryNotRegistered,
    });
    const onChange = vi.fn();
    render(<AssigneePicker workItemId="wi-1" value="u-2" onChange={onChange} />);

    expect(await screen.findByText(note)).toBeInTheDocument();
    await userEvent.selectOptions(screen.getByLabelText('Assignee'), 'Unassigned');
    expect(onChange).toHaveBeenCalledWith(null);
  });

  it('says when the list could not be loaded', async () => {
    vi.spyOn(trackerApi, 'getAssignable').mockRejectedValue(new Error('down'));
    render(<AssigneePicker workItemId="wi-1" value="u-1" onChange={vi.fn()} />);

    expect(await screen.findByTestId('assignee-note')).toHaveTextContent(
      'The list of people could not be loaded.',
    );
    expect(screen.getByLabelText('Assignee')).toHaveDisplayValue('Name not available');
  });
});
