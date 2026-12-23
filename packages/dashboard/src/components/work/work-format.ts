/**
 * Display helpers for tracker vocabulary values (Story 44-6).
 */

import type { StatusKind } from '../monitoring/StatusBadge.js';
import type {
  AssignableMemberResponse,
  AssignableResponse,
  BoardGroupBy,
  EstimateScale,
  ProjectAutomationMode,
  TriageIssueType,
  TriagePriority,
  WorkItemKind,
  WorkItemStatus,
} from '../../services/tracker/tracker-api-client.js';

export const WORK_ITEM_STATUSES: readonly WorkItemStatus[] = [
  'triage',
  'backlog',
  'ready',
  'in_progress',
  'in_review',
  'blocked',
  'done',
  'cancelled',
];

export const WORK_ITEM_KINDS: readonly WorkItemKind[] = ['epic', 'story', 'task', 'spike'];

export const TRIAGE_PRIORITIES: readonly TriagePriority[] = ['urgent', 'high', 'normal', 'low'];

export const TRIAGE_ISSUE_TYPES: readonly TriageIssueType[] = [
  'bug',
  'feature',
  'chore',
  'question',
  'security',
  'docs',
];

export const ESTIMATE_SCALES: readonly EstimateScale[] = [
  'not_used',
  'linear',
  'fibonacci',
  'exponential',
  't_shirt',
];

export const AUTOMATION_MODES: readonly ProjectAutomationMode[] = ['off', 'assist', 'auto'];

export const BOARD_GROUP_BY_OPTIONS: ReadonlyArray<{ value: BoardGroupBy; label: string }> = [
  { value: 'status', label: 'Status' },
  { value: 'assignee', label: 'Assignee' },
  { value: 'kind', label: 'Kind' },
  { value: 'priority', label: 'Priority' },
  { value: 'iteration', label: 'Iteration' },
];

const STATUS_LABELS: Record<WorkItemStatus, string> = {
  triage: 'Triage',
  backlog: 'Backlog',
  ready: 'Ready',
  in_progress: 'In progress',
  in_review: 'In review',
  blocked: 'Blocked',
  done: 'Done',
  cancelled: 'Cancelled',
};

const STATUS_TONES: Record<WorkItemStatus, StatusKind> = {
  triage: 'gray',
  backlog: 'gray',
  ready: 'blue',
  in_progress: 'blue',
  in_review: 'yellow',
  blocked: 'red',
  done: 'green',
  cancelled: 'gray',
};

const KIND_LABELS: Record<WorkItemKind, string> = {
  epic: 'Epic',
  story: 'Story',
  task: 'Task',
  spike: 'Spike',
};

const PRIORITY_LABELS: Record<TriagePriority, string> = {
  urgent: 'Urgent',
  high: 'High',
  normal: 'Normal',
  low: 'Low',
};

export function formatStatusLabel(status: string): string {
  return STATUS_LABELS[status as WorkItemStatus] ?? status;
}

export function statusTone(status: string): StatusKind {
  return STATUS_TONES[status as WorkItemStatus] ?? 'gray';
}

export function formatKindLabel(kind: string): string {
  return KIND_LABELS[kind as WorkItemKind] ?? kind;
}

export function formatPriorityLabel(priority: TriagePriority | null): string {
  if (!priority) return '—';
  return PRIORITY_LABELS[priority] ?? priority;
}

export function formatTimestamp(iso: string | null | undefined): string {
  if (!iso) return '—';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d.toLocaleString();
}

export function isTrackerEventType(eventType: string): boolean {
  return (
    eventType.startsWith('WORKITEM.') ||
    eventType.startsWith('PROJECT.') ||
    eventType.startsWith('ITERATION.')
  );
}

/** The name to show for a member. */
export function formatMemberName(member: AssignableMemberResponse): string {
  return member.name ?? 'Member without a name';
}

/** The name to show for an assignee id. The id itself is never shown. */
export function formatAssigneeName(
  userId: string | null,
  assignable: AssignableResponse | null,
  loading: boolean,
): string {
  if (!userId) return 'Unassigned';
  if (!assignable) return loading ? 'Loading name…' : 'Name not available';
  const member = assignable.members.find((m) => m.userId === userId);
  return member ? formatMemberName(member) : 'Not in the member list';
}

/** Upper-case parts of event names and codes that people know in that form. */
const ACRONYMS: ReadonlySet<string> = new Set(['ai', 'api', 'ci', 'id', 'llm', 'pr', 'ui', 'url']);

/** `human-required`, `implementation_plan` or `ImplementationPlan` as words: "Human required". */
export function humanizeCode(code: string): string {
  const words = code
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .toLowerCase()
    .split(/[\s._-]+/)
    .filter((w) => w.length > 0)
    .map((w) => (w === 'workitem' ? 'work item' : ACRONYMS.has(w) ? w.toUpperCase() : w))
    .join(' ');
  return words.charAt(0).toUpperCase() + words.slice(1);
}

const EVENT_TITLES: Readonly<Record<string, string>> = {
  'WORKITEM.CREATED.SUCCESS': 'Created',
  'WORKITEM.UPDATED.SUCCESS': 'Details changed',
  'WORKITEM.STATUS_CHANGED.SUCCESS': 'Status changed',
  'WORKITEM.REPARENTED.SUCCESS': 'Parent changed',
  'WORKITEM.MOVED.SUCCESS': 'Order changed',
  'WORKITEM.COMMITTED.SUCCESS': 'Added to an iteration',
  'WORKITEM.UNCOMMITTED.SUCCESS': 'Removed from its iteration',
  'WORKITEM.LINKED.SUCCESS': 'Linked to an outside issue',
  'WORKITEM.DELETED.SUCCESS': 'Deleted',
  'APPROVAL.REQUESTED': 'Decision requested',
  'APPROVAL.REQUEST.FAILED': 'Decision request failed',
  'APPROVAL.DECISION.EXPIRED': 'Decision time ran out',
  'DOCUMENT.PRODUCED.SUCCESS': 'Document written',
  'DOCUMENT.PRODUCED.FAILED': 'Document could not be written',
  'DOCUMENT.VALIDATED.SUCCESS': 'Document checked',
  'DOCUMENT.VALIDATED.FAILED': 'Document check failed',
  'DOCUMENT.REENTERED': 'Work on the document resumed',
  'DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED': 'A person must decide',
  'ESCALATION.TRIGGERED': 'Escalated',
  'TASK.ASSIGNED.SUCCESS': 'Task assigned',
  'TASK.COMPLETED.SUCCESS': 'Task completed',
};

/** What a decision came to. Only `accept` may read as an approval. */
const DECISION_TITLES: Readonly<Record<string, string>> = {
  accept: 'Approved',
  'request-revision': 'Changes requested',
  reject: 'Rejected',
  escalate: 'Escalated',
};

const DISPOSITION_TITLES: Readonly<Record<string, string>> = {
  resolved: 'Escalation resolved',
  overridden: 'Escalation overridden',
  abandoned: 'Escalation closed without a decision',
};

function lookUp(map: Readonly<Record<string, string>>, key: unknown): string | undefined {
  return typeof key === 'string' && Object.hasOwn(map, key) ? map[key] : undefined;
}

/** An event's name in plain words. An unknown type is read from its name: `FOO.BAR_DONE.SUCCESS` is "Foo bar done". */
export function formatEventTitle(type: string, data: Record<string, unknown> = {}): string {
  switch (type) {
    case 'APPROVAL.PROVIDED':
      return lookUp(DECISION_TITLES, data.decisionKind) ?? 'Decision made';
    case 'ESCALATION.RESOLVED':
      return lookUp(DISPOSITION_TITLES, data.disposition) ?? 'Escalation closed';
    case 'ORCHESTRATOR.DECISION.MADE': {
      if (data.routing === 'assign-to-role') return 'Given to a person';
      const decided =
        lookUp(DECISION_TITLES, data.decisionKind) ?? lookUp(DISPOSITION_TITLES, data.decisionKind);
      return decided ? `Orchestrator: ${decided}` : 'Orchestrator decision';
    }
    case 'WORKITEM.ASSIGNED.SUCCESS':
      return data.toAssignee ? 'Assigned' : 'Unassigned';
    default:
      return lookUp(EVENT_TITLES, type) ?? (humanizeCode(type.replace(/\.SUCCESS$/, '')) || 'Event');
  }
}
