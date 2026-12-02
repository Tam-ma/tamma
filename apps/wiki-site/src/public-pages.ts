// Only reviewed wiki sources belong here. Names are relative to wiki/.
export const publicPages = [
  'Home',
  'Roadmap',
  'Architecture',
  'Epics',
  'GitHub-Integration',
  'Multi-Git-Platform',
  'Security',
  'Document-Lifecycle',
  'Contributing',
  'Testing',
  'Epics/Epic-4-Event-Sourcing',
  'Epics/Epic-9-Agent-Management',
  'Workflow-ADL-Orchestrator',
  'Workflow-Ambiguity-Scoring',
  'Workflow-Assessment',
  'Workflow-Blocker-Diagnosis',
  'Workflow-Branch-Creation',
  'Workflow-Branch-Sync',
  'Workflow-CI-With-Debug-Retry',
  'Workflow-Clarifying-Questions',
  'Workflow-Code-Review',
  'Workflow-Code-Review-Panel',
  'Workflow-Context-Gathering',
  'Workflow-Debug-Diagnosis',
  'Workflow-Debugging',
  'Workflow-Deployment-Pipeline',
  'Workflow-Design-Proposal',
  'Workflow-Desktop-Issue-Cycle',
  'Workflow-Document-Lifecycle',
  'Workflow-Issue-Decomposition',
  'Workflow-LLM-Call',
  'Workflow-Mentorship',
  'Workflow-Merge-Approval',
  'Workflow-Merge',
  'Workflow-Plan-Generation',
  'Workflow-Plan-Review',
  'Workflow-Pull-Request',
  'Workflow-Research',
  'Workflow-Review-Fix',
  'Workflow-Security-Scan',
  'Workflow-Single-Issue-Cycle',
  'Workflow-TDD-Cycle',
  'Workflow-TDD-With-Debug-Retry',
  'Workflow-Task-Creation',
  'Workflow-Task-Review',
  'Workflow-Test-Case-Creation',
  'Workflow-Testing',
  'Workflow-Triage-Context-Gathering',
  'Workflow-Triage-Item-Cycle',
  'Workflow-Triage-PO-Decision',
  'Workflow-Triage',
  'Workflow-Update-Issue-Status',
] as const;

export function pageRoute(name: string): string {
  if (name === 'Home') return '/';
  return '/' + name.replace(/^Epics\/Epic-/, 'epics/').replace(/^Workflow-/, 'workflows/').toLowerCase();
}

export function headingId(text: string): string {
  return text.toLowerCase().replace(/[^\w\s-]/g, '').trim().replace(/[\s-]+/g, '-');
}
