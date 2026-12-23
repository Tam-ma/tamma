// @vitest-environment jsdom
import { render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { WorkItemTimeline } from '../WorkItemTimeline.js';
import { formatEventTitle } from '../work-format.js';
import type { WorkItemTimelineEventResponse } from '../../../services/tracker/tracker-api-client.js';

const EVENTS: WorkItemTimelineEventResponse[] = [
  {
    id: 'evt-1',
    sequenceNumber: 10,
    type: 'WORKITEM.STATUS_CHANGED.SUCCESS',
    createdAt: '2026-11-26T10:00:00Z',
    tags: { issueId: 'TAM-42' },
    metadata: {},
    data: { from: 'ready', to: 'in_progress', actor: 'loop' },
  },
  {
    id: 'evt-2',
    sequenceNumber: 11,
    type: 'DOCUMENT.ACCEPTED',
    createdAt: '2026-11-26T10:05:00Z',
    tags: { issueId: 'TAM-42' },
    metadata: { workflowInstanceId: 'wf-run-99' },
    data: { documentType: 'ImplementationPlan' },
  },
];

describe('WorkItemTimeline (Story 44-6 Test 14 / AC5 / D9)', () => {
  it('shows_the_orchestrators_reason_instead_of_its_code', () => {
    render(
      <MemoryRouter>
        <WorkItemTimeline
          events={[{ ...EVENTS[1]!, id: 'evt-3', type: 'APPROVAL.PROVIDED', data: { reason: 'model-decision', transcript: 'd-1' },
            orchestratorReason: 'The plan covers every requirement.' }]}
        />
      </MemoryRouter>,
    );

    const row = screen.getByTestId('timeline-event-evt-3');
    expect(within(row).getByText('Decided by the Orchestrator')).toBeInTheDocument();
    expect(within(row).getByText('The plan covers every requirement.')).toBeInTheDocument();
    expect(within(row).getAllByText(/model-decision/)).toHaveLength(1); // Only in the folded raw data.
  });

  it('foreign_families_are_labelled_and_read_only', () => {
    render(
      <MemoryRouter>
        <WorkItemTimeline events={EVENTS} />
      </MemoryRouter>,
    );

    const trackerRow = screen.getByTestId('timeline-event-evt-1');
    expect(trackerRow).toHaveAttribute('data-event-family', 'tracker');
    expect(trackerRow).toHaveTextContent('Ready → In progress (by Tamma)');
    expect(within(trackerRow).getByRole('heading')).toHaveTextContent('Status changed');
    expect(screen.getByTestId('work-item-timeline')).not.toHaveTextContent('Join key');
    expect(within(trackerRow).queryByText(/Workflow activity/i)).not.toBeInTheDocument();

    const foreignRow = screen.getByTestId('timeline-event-evt-2');
    expect(foreignRow).toHaveAttribute('data-event-family', 'workflow');
    expect(within(foreignRow).getByTestId('workflow-activity-badge-evt-2')).toHaveTextContent(
      'Workflow activity',
    );
    expect(within(foreignRow).getByRole('heading')).toHaveTextContent('Document accepted');
    expect(foreignRow).toHaveTextContent('Document: Implementation plan');
    // The raw name stays reachable for support, folded away.
    expect(within(foreignRow).getByText('DOCUMENT.ACCEPTED').closest('details')).not.toHaveAttribute('open');
    // Read-only: zero buttons / mutation affordances inside foreign event rows
    expect(within(foreignRow).queryAllByRole('button')).toHaveLength(0);
    // Deep link to workflow run when workflowInstanceId is present
    expect(within(foreignRow).getByRole('link', { name: /View workflow run/i })).toHaveAttribute(
      'href',
      '/runs/wf-run-99',
    );
  });

  it.each([
    ['APPROVAL.PROVIDED', { decisionKind: 'accept' }, 'Approved'],
    ['APPROVAL.PROVIDED', { decisionKind: 'request-revision' }, 'Changes requested'],
    ['APPROVAL.PROVIDED', { decisionKind: 'reject' }, 'Rejected'],
    ['APPROVAL.PROVIDED', { decisionKind: 'escalate' }, 'Escalated'],
    ['APPROVAL.PROVIDED', {}, 'Decision made'],
    ['APPROVAL.PROVIDED', { decisionKind: 'constructor' }, 'Decision made'],
    ['ORCHESTRATOR.DECISION.MADE', { decisionKind: 'accept' }, 'Orchestrator: Approved'],
    ['ORCHESTRATOR.DECISION.MADE', { decisionKind: 'overridden' }, 'Orchestrator: Escalation overridden'],
    ['ORCHESTRATOR.DECISION.MADE', { routing: 'assign-to-role' }, 'Given to a person'],
    ['ESCALATION.RESOLVED', { disposition: 'abandoned' }, 'Escalation closed without a decision'],
    ['WORKITEM.ASSIGNED.SUCCESS', { toAssignee: null }, 'Unassigned'],
    ['CI.RUN_QUEUED.SUCCESS', {}, 'CI run queued'],
    ['WORKITEM.ORDERING_APPLIED.FAILED', {}, 'Work item ordering applied failed'],
    ['', {}, 'Event'],
  ])('names_%s_%j_in_plain_words', (type, data, title) => {
    expect(formatEventTitle(type, data)).toBe(title);
  });

  it('shows_a_persons_words_and_never_raw_data_as_the_summary', () => {
    const row = (id: string, data: Record<string, unknown>): WorkItemTimelineEventResponse => ({
      ...EVENTS[1]!, id, type: 'APPROVAL.PROVIDED', data,
    });
    render(
      <MemoryRouter>
        <WorkItemTimeline
          events={[
            row('a', { decisionKind: 'accept', feedback: 'Checked with finance.' }),
            row('b', { reason: 'human-required' }),
            row('c', { version: 3 }),
          ]}
        />
      </MemoryRouter>,
    );

    expect(screen.getByTestId('timeline-event-a')).toHaveTextContent('Checked with finance.');
    expect(screen.getByText('Human required')).toBeInTheDocument();
    expect(within(screen.getByTestId('timeline-event-c')).getByText(/"version": 3/).closest('details')).not.toBeNull();
  });
});
