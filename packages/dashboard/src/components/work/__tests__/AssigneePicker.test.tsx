// @vitest-environment jsdom
import { render, screen } from '@testing-library/react';
import { AssigneePicker } from '../AssigneePicker.js';
import type { AssignableResponse } from '../../../services/tracker/tracker-api-client.js';

describe('AssigneePicker (Story 44-6 Tests 11 & 12 / AC7 / D10)', () => {
  it('membership_fallback_is_labelled_and_non_empty (Test 11)', () => {
    const assignable: AssignableResponse = {
      source: 'tenant-membership',
      members: [
        { userId: 'u-1', role: 'admin', name: 'Alice Example' },
        { userId: 'u-2', role: 'member', name: null },
      ],
    };

    render(<AssigneePicker value={null} onChange={vi.fn()} assignable={assignable} />);

    // Picker is populated with all tenant members plus Unassigned
    const select = screen.getByLabelText('Assignee');
    expect(select.querySelectorAll('option')).toHaveLength(3);
    expect(screen.getByRole('option', { name: 'Alice Example (admin)' })).toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'Member without a name (member)' })).toBeInTheDocument();

    // Degradation note says in plain words that the list is not narrowed
    const note = screen.getByTestId('assignee-source-note');
    expect(note).toHaveTextContent(/everyone in your organization, including people who may not have access to this repository/i);
  });

  it('resolver_source_shows_no_note (Test 12)', () => {
    const assignable: AssignableResponse = {
      source: 'audience-resolver',
      members: [{ userId: 'u-1', role: 'admin', name: 'Alice Example' }],
    };

    render(<AssigneePicker value="u-1" onChange={vi.fn()} assignable={assignable} />);

    expect(screen.getByRole('option', { name: 'Alice Example (admin)' })).toBeInTheDocument();
    expect(screen.queryByTestId('assignee-source-note')).not.toBeInTheDocument();
  });

  it('keeps an assignee who left the organization, without showing their id', () => {
    const assignable: AssignableResponse = {
      source: 'audience-resolver',
      members: [{ userId: 'u-1', role: 'admin', name: 'Alice Example' }],
    };

    const { container } = render(
      <AssigneePicker value="u-gone" onChange={vi.fn()} assignable={assignable} />,
    );

    expect(screen.getByLabelText('Assignee')).toHaveDisplayValue('Not in the member list');
    expect(container).not.toHaveTextContent('u-gone');
  });
});
