// Only reviewed wiki sources belong here. Names are relative to wiki/.
// The site holds two wikis: `saas/` (the hosted backend) and `desktop/`
// (Tamma Desktop and the brain cell). Top-level pages are shared.

const saasWorkflowPages = [
  'ADL-Orchestrator',
  'Single-Issue-Cycle',
  'Issue-Triage',
  'Triage-Item-Cycle',
  'Triage-Ambiguity',
  'Triage-Context-Gathering',
  'Triage-PO-Decision',
  'Triage-Split',
  'Context-Gathering',
  'Plan-Generation',
  'Plan-Review',
  'Task-Creation',
  'Task-Review',
  'Branch-Creation',
  'Branch-Sync',
  'Test-Case-Creation',
  'TDD-Cycle',
  'Git-Commit-Push',
  'TDD-With-Debug-Retry',
  'Testing-Pipeline',
  'CI-With-Debug-Retry',
  'Debugging',
  'Debug-Diagnosis',
  'Pull-Request',
  'Code-Review',
  'Code-Review-Panel',
  'Final-Acceptance',
  'Split-Parent-Acceptance',
  'Security-Scan',
  'PR-Review-Feedback',
  'Merge-Approval',
  'Merge',
  'Deployment-Pipeline',
  'Update-Issue-Status',
  'LLM-Call',
  'Document-Lifecycle',
  'Document-Review',
  'Review-Panel',
  'Review-Single-Reviewer',
  'Research',
  'Ambiguity-Scoring',
  'Clarifying-Questions',
  'Issue-Decomposition',
  'Design-Proposal',
  'Design-Proposal-Delivery',
  'ADR-Authoring',
  'Acceptance-Criteria-Authoring',
  'Backlog-Prioritization',
  'Create-Issues',
  'Mentorship',
  'Assessment',
  'Blocker-Diagnosis',
  'Create-Tenant',
  'Delete-Tenant',
  'Clean-Up-Failed-Tenant',
  'Rotate-Secret',
  'Hourly-Analytics-Rollup',
  'Branch-Cleanup',
  'CI-Health',
  'Dependency-Updates',
  'Release',
  'Docs-Task',
  'Debug-By-Environment',
  'Debug-Without-Data',
  'Database',
  'Add-Logging',
  'Prod-Logging-Setup',
  'Server-Access',
  'User-Data-Access',
  'Hosting',
  'Project-Setup',
].map((name) => `saas/Workflow-${name}`);

const desktopWorkflowPages = [
  'Desktop-Issue-Cycle',
  'Desktop-Subtask',
  'Desktop-Triage',
  'Desktop-Requirements',
  'Desktop-Coding',
  'Desktop-Debug',
  'Repo-Hygiene',
].map((name) => `desktop/Workflow-${name}`);

export const publicPages = [
  // Shared
  'Home',
  'Roadmap',
  'Privacy',
  'Contributing',
  // SaaS wiki
  'saas/Home',
  'saas/Architecture',
  'saas/Epics',
  'saas/GitHub-Integration',
  'saas/Multi-Git-Platform',
  'saas/Security',
  'saas/Document-Lifecycle',
  'saas/Testing',
  'saas/Epics/Epic-4-Event-Sourcing',
  'saas/Epics/Epic-9-Agent-Management',
  ...saasWorkflowPages,
  // Desktop wiki
  'desktop/Home',
  'desktop/Brain-Cell-Model',
  'desktop/Planned-Workflows',
  ...desktopWorkflowPages,
];

export type Wiki = 'saas' | 'desktop';
export const wikis: readonly Wiki[] = ['saas', 'desktop'];
export const wikiTitles: Record<Wiki, string> = { saas: 'SaaS', desktop: 'Desktop' };

/** The workflow list of each wiki is a React page, not a Markdown source. */
export const workflowIndexRoutes = wikis.map((wiki) => `/${wiki}/workflows`);

export function pageRoute(name: string): string {
  if (name === 'Home') return '/';
  const [, wiki, rest] = /^(?:(saas|desktop)\/)?(.+)$/.exec(name)!;
  const base = wiki ? '/' + wiki : '';
  if (rest === 'Home') return base;
  return (base + '/' + rest.replace(/^Epics\/Epic-/, 'epics/').replace(/^Workflow-/, 'workflows/')).toLowerCase();
}

/** Which wiki a route belongs to; null for shared pages. */
export function wikiOf(pathname: string): Wiki | null {
  const match = /^\/(saas|desktop)(?:\/|$)/.exec(pathname);
  return match ? (match[1] as Wiki) : null;
}

export const siteRoutes = new Set([...workflowIndexRoutes, ...publicPages.map(pageRoute)]);

export function isWorkflowMapRoute(path: string): boolean {
  return /\/workflows\/[\w-]+\/map$/.test(path) && siteRoutes.has(path.slice(0, -4));
}

// Pages renamed when the wiki split; the old slug points at the new one.
const renamedWorkflows = new Map([
  ['testing', 'testing-pipeline'],
  ['triage', 'issue-triage'],
  ['merge-complete', 'merge'],
]);

/**
 * Before the split every page lived at the site root (`/architecture`,
 * `/workflows/merge`, `/epics/...`). Those pages are now in the SaaS wiki.
 * Returns the new route for an old URL, or null when there is none.
 */
export function legacyRedirect(pathname: string): string | null {
  const path = pathname.replace(/\/$/, '') || '/';
  if (wikiOf(path)) return null;
  const workflow = /^\/workflows\/([\w-]+)(\/map)?$/.exec(path);
  if (workflow) {
    const page = `/saas/workflows/${renamedWorkflows.get(workflow[1]) ?? workflow[1]}`;
    return siteRoutes.has(page) ? page + (workflow[2] ?? '') : null;
  }
  if (siteRoutes.has(path)) return null;
  return siteRoutes.has('/saas' + path) ? '/saas' + path : null;
}

export function headingId(text: string): string {
  return text.toLowerCase().replace(/[^\w\s-]/g, '').trim().replace(/[\s-]+/g, '-');
}
