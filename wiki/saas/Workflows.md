# SaaS workflows

The hosted backend runs its work as [Elsa 3](https://elsa-workflows.github.io/elsa-core/) workflows written in C#. Each class extends `WorkflowBase` and lives in `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/`. Desktop workflows are in the [Desktop wiki](/desktop/workflows).

Each page below was checked against the C# source. A page says who starts the workflow ("No in-repo caller" when nothing in the repo does), what it waits on, and its known gaps. Code references are `path:line`; a bare line number points into the page's own source file.

## Inventory

### Issue cycle

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 1 | **ADL Orchestrator** | `adl-orchestrator` | Picks the next work item, starts a Single Issue Cycle, sleeps, restarts itself | [Details](Workflow-ADL-Orchestrator) |
| 2 | **Single Issue Cycle** | `single-issue-cycle` | One work item from selection to deployment | [Details](Workflow-Single-Issue-Cycle) |
| 3 | **Context Gathering** | `context-gathering` | Five role views of the repository, then a product owner summary | [Details](Workflow-Context-Gathering) |
| 4 | **Plan Generation** | `plan-generation` | Produces the issue's plan through the document lifecycle | [Details](Workflow-Plan-Generation) |
| 5 | **Plan Review** | `plan-review` | Read-only shim that returns the accepted plan | [Details](Workflow-Plan-Review) |
| 6 | **Task Creation** | `task-creation` | Breaks the accepted plan into tasks through the document lifecycle | [Details](Workflow-Task-Creation) |
| 7 | **Task Review** | `task-review` | Four reviewers check the task list | [Details](Workflow-Task-Review) |
| 8 | **Branch Creation** | `branch-creation` | Creates the feature branch | [Details](Workflow-Branch-Creation) |
| 9 | **Pull Request** | `pull-request` | Opens or reuses the issue's pull request | [Details](Workflow-Pull-Request) |
| 10 | **Test Case Creation** | `test-case-creation` | Writes a test specification through the document lifecycle | [Details](Workflow-Test-Case-Creation) |
| 11 | **TDD Cycle** | `tdd-cycle` | Red-green-refactor for one task | [Details](Workflow-TDD-Cycle) |
| 12 | **TDD With Debug Retry** | `tdd-with-debug-retry` | TDD Cycle with up to 3 debug rounds | [Details](Workflow-TDD-With-Debug-Retry) |
| 13 | **Testing Pipeline** | `testing-pipeline` | Triggers CI, waits, runs the quality gate and an auto-fix loop | [Details](Workflow-Testing-Pipeline) |
| 14 | **CI With Debug Retry** | `ci-with-debug-retry` | Testing Pipeline with up to 3 debug rounds | [Details](Workflow-CI-With-Debug-Retry) |
| 15 | **Debugging** | `debugging` | Diagnose, try a fix per hypothesis, re-test | [Details](Workflow-Debugging) |
| 16 | **Debug Diagnosis** | `debug-diagnosis` | Produces a typed diagnosis through the document lifecycle | [Details](Workflow-Debug-Diagnosis) |
| 17 | **Code Review** | `code-review` | Mentorship review loop: PR, guidance, fixes, merge | [Details](Workflow-Code-Review) |
| 18 | **PR Review Feedback** | `pr-review-feedback` | Handles review threads on Tamma pull requests | [Details](Workflow-PR-Review-Feedback) |
| 19 | **Merge Approval** | `merge-approval` | Human gate: merge, test again or reject | [Details](Workflow-Merge-Approval) |
| 20 | **Merge** | `merge` | Merges the PR, deletes the branch and optionally closes the issue | [Details](Workflow-Merge) |
| 21 | **Deployment Pipeline** | `deployment-pipeline` | dev, staging and production with gates, retries and rollback | [Details](Workflow-Deployment-Pipeline) |
| 22 | **Update Issue Status** | `update-issue-status` | Posts a status comment and labels, or moves a tracker item | [Details](Workflow-Update-Issue-Status) |
| 23 | **Create Issues** | `create-issues` | Creates one Git issue per draft | [Details](Workflow-Create-Issues) |
| 24 | **Security Scan** | `security-scan` | Checks a pull request for leaked credentials and vulnerable dependencies | [Details](Workflow-Security-Scan) |
| 25 | **Code Review Panel** | `code-review-panel` | Read-only review of a pull request by several roles | [Details](Workflow-Code-Review-Panel) |

### Triage

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 26 | **Issue Triage** | `issue-triage` | Finds untriaged items and starts one cycle per item | [Details](Workflow-Issue-Triage) |
| 27 | **Triage Item Cycle** | `triage-item-cycle` | Context, decision and labels for one item | [Details](Workflow-Triage-Item-Cycle) |
| 28 | **Triage Context Gathering** | `triage-context-gathering` | Produces the triage findings document | [Details](Workflow-Triage-Context-Gathering) |
| | **Triage Ambiguity** | `triage-ambiguity` | Checks whether the issue needs clarification | [Details](Workflow-Triage-Ambiguity) |
| | **Triage Split** | `triage-split` | Creates linked child issues | [Details](Workflow-Triage-Split) |
| 29 | **Triage PO Decision** | `triage-po-decision` | Produces the product owner's triage decision | [Details](Workflow-Triage-PO-Decision) |

### Documents and review

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 30 | **Document Lifecycle** | `document-lifecycle` | Produce, validate, review, revise and accept one typed document | [Details](Workflow-Document-Lifecycle) |
| 31 | **Document Review** | `document-review` | Routes a review to one reviewer or a panel | [Details](Workflow-Document-Review) |
| 32 | **Review Panel** | `review-panel` | Several reviewers, one aggregate review | [Details](Workflow-Review-Panel) |
| 33 | **Review Single Reviewer** | `review-single-reviewer` | One reviewer, one valid review or a typed failure | [Details](Workflow-Review-Single-Reviewer) |
| 34 | **LLM Call** | `llm-call` | One model call for a role and action, through the Tamma API | [Details](Workflow-LLM-Call) |

### Requirements and design

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 35 | **Research** | `research` | Produces a research document for an issue | [Details](Workflow-Research) |
| 36 | **Ambiguity Scoring** | `ambiguity-scoring` | Scores how unclear an issue is | [Details](Workflow-Ambiguity-Scoring) |
| 37 | **Clarifying Questions** | `clarifying-questions` | Asks questions, waits for answers, folds them in | [Details](Workflow-Clarifying-Questions) |
| 38 | **Issue Decomposition** | `issue-decomposition` | Splits an issue into smaller issues | [Details](Workflow-Issue-Decomposition) |
| 39 | **Design Proposal** | `design-proposal` | Produces a design proposal for an issue | [Details](Workflow-Design-Proposal) |
| 40 | **Design Proposal Delivery** | `design-proposal-delivery` | Posts the proposal to the issue before the accept gate | [Details](Workflow-Design-Proposal-Delivery) |
| 41 | **ADR Authoring** | `adr-authoring` | Produces an architecture decision record | [Details](Workflow-ADR-Authoring) |
| 42 | **Acceptance Criteria Authoring** | `acceptance-criteria-authoring` | Produces acceptance criteria for an issue | [Details](Workflow-Acceptance-Criteria-Authoring) |
| 43 | **Backlog Prioritization** | `backlog-prioritization` | Produces a ranked backlog | [Details](Workflow-Backlog-Prioritization) |

### Mentorship

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 44 | **Mentorship** | `mentorship` | Mentorship session state machine for one story | [Details](Workflow-Mentorship) |
| 45 | **Assessment** | `assessment` | Checks a junior developer's understanding | [Details](Workflow-Assessment) |
| 46 | **Blocker Diagnosis** | `blocker-diagnosis` | Hint, guidance, example, then a senior developer | [Details](Workflow-Blocker-Diagnosis) |

### Platform operations

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 47 | **Create Tenant** | `create-tenant` | Provisions a tenant schema, role and connection string | [Details](Workflow-Create-Tenant) |
| 48 | **Delete Tenant** | `delete-tenant` | Tears down one tenant | [Details](Workflow-Delete-Tenant) |
| 49 | **Clean Up Failed Tenant** | `clean-up-failed-tenant` | Best-effort teardown of a damaged tenant | [Details](Workflow-Clean-Up-Failed-Tenant) |
| 50 | **Rotate Secret** | `rotate-secret` | Mints, pushes, checks and activates a new secret version | [Details](Workflow-Rotate-Secret) |
| 51 | **Hourly Analytics Rollup** | `hourly-analytics-rollup` | Rolls last hour's events into analytics tables | [Details](Workflow-Hourly-Analytics-Rollup) |

### Repository operations

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 52 | **Git Commit Push** | `git-commit-push` | Coordinates a secret-path check, approval, commit, and optional push | [Details](Workflow-Git-Commit-Push) |
| 53 | **Branch Cleanup** | `branch-cleanup` | Scheduled, no model calls: deletes Tamma branches (`tamma/`, `adl/`) that are no longer needed | [Details](Workflow-Branch-Cleanup) |
| 54 | **Branch Sync** | `branch-sync` | Update a Tamma branch from its base, or resolve conflicts and rerun CI | [Details](Workflow-Branch-Sync) |
| 55 | **CI Health** | `ci-health` | Broken or flaky main: rerun once, record flakes, hold Tamma's merges while main is red, diagnose, then a revert PR, a quarantine PR or a ready issue | [Details](Workflow-CI-Health) |
| 56 | **Dependency Updates** | `dependency-updates` | Scheduled or from Dependabot alerts: scan, security review of majors, grouped and tested updates in one PR (a critical CVE gets its own), human merge gate | [Details](Workflow-Dependency-Updates) |

## Who starts what

Only the main chains. Each page lists every caller with line references.

```
ADL Orchestrator (restarts itself)
├── Issue Triage (fire and forget)
│   ├── Triage Item Cycle (fire and forget, one per item)
│   └── Dependency Updates (fire and forget, Dependabot alerts)
│       ├── Triage Context Gathering → Document Lifecycle
│       └── Triage PO Decision → Document Lifecycle
└── Single Issue Cycle (fire and forget)
    ├── Ambiguity Scoring → Clarifying Questions (when needed)
    ├── Context Gathering → LLM Call
    ├── Research, Design Proposal (question issues; investigation and design tasks)
    ├── Plan Generation → Document Lifecycle; then Plan Review
    ├── Task Creation → Document Lifecycle; then Task Review
    ├── Branch Creation, Pull Request (draft)
    ├── Branch Sync
    ├── Test Case Creation → Document Lifecycle
    ├── coding agent run per task; on failure TDD With Debug Retry
    │   └── TDD Cycle, Debugging → Debug Diagnosis, Testing Pipeline
    ├── CI With Debug Retry → Testing Pipeline, Debugging
    ├── Security Scan → Code Review Panel
    ├── Merge Approval → Branch Sync, Merge, CI With Debug Retry
    ├── Deployment Pipeline → LLM Call
    └── Update Issue Status (fire and forget, many steps)

Document Lifecycle → LLM Call, Document Review → Review Panel / Review Single Reviewer

Mentorship (no in-repo caller) → Context Gathering, Assessment, Plan Generation, TDD Cycle,
  Testing Pipeline, Code Review, Blocker Diagnosis, Debugging

Started by hosted services or API endpoints: Delete Tenant,
Clean Up Failed Tenant, Rotate Secret, Hourly Analytics Rollup
Started by a tenant schedule: Branch Cleanup, Dependency Updates
Create Tenant has no in-repo starter.
```

---

_See also: [Architecture](Architecture) · [How work documents are reviewed](Document-Lifecycle) · [SaaS home](Home)_
