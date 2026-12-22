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
| 11 | **TDD Cycle** | `tdd-cycle` | One task as one agent run, then CI on the pushed commit | [Details](Workflow-TDD-Cycle) |
| 12 | **TDD With Debug Retry** | `tdd-with-debug-retry` | A failed task again, with a diagnosis, up to 3 times | [Details](Workflow-TDD-With-Debug-Retry) |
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
| 26 | **Final Acceptance** | `final-acceptance` | Checks each acceptance criterion against the change; accepts, sends gaps back to implement, or asks a person | [Details](Workflow-Final-Acceptance) |
| | **Split Parent Acceptance** | `split-parent-acceptance` | When all children of a split issue are closed, runs final acceptance on the parent and closes it or asks a person | [Details](Workflow-Split-Parent-Acceptance) |

### Triage

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 27 | **Issue Triage** | `issue-triage` | Finds untriaged items and starts one cycle per item | [Details](Workflow-Issue-Triage) |
| 28 | **Triage Item Cycle** | `triage-item-cycle` | Context, decision and labels for one item | [Details](Workflow-Triage-Item-Cycle) |
| 29 | **Triage Context Gathering** | `triage-context-gathering` | Produces the triage findings document | [Details](Workflow-Triage-Context-Gathering) |
| | **Triage Ambiguity** | `triage-ambiguity` | Checks whether the issue needs clarification | [Details](Workflow-Triage-Ambiguity) |
| | **Triage Split** | `triage-split` | Creates linked child issues | [Details](Workflow-Triage-Split) |
| 30 | **Triage PO Decision** | `triage-po-decision` | Produces the product owner's triage decision | [Details](Workflow-Triage-PO-Decision) |

### Documents and review

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 31 | **Document Lifecycle** | `document-lifecycle` | Produce, validate, review, revise and accept one typed document | [Details](Workflow-Document-Lifecycle) |
| 32 | **Document Review** | `document-review` | Routes a review to one reviewer or a panel | [Details](Workflow-Document-Review) |
| 33 | **Review Panel** | `review-panel` | Several reviewers, one aggregate review | [Details](Workflow-Review-Panel) |
| 34 | **Review Single Reviewer** | `review-single-reviewer` | One reviewer, one valid review or a typed failure | [Details](Workflow-Review-Single-Reviewer) |
| 35 | **LLM Call** | `llm-call` | One model call for a role and action, through the Tamma API | [Details](Workflow-LLM-Call) |

### Requirements and design

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 36 | **Research** | `research` | Produces a research document for an issue | [Details](Workflow-Research) |
| 37 | **Ambiguity Scoring** | `ambiguity-scoring` | Scores how unclear an issue is | [Details](Workflow-Ambiguity-Scoring) |
| 38 | **Clarifying Questions** | `clarifying-questions` | Asks questions, waits for answers, folds them in | [Details](Workflow-Clarifying-Questions) |
| 39 | **Issue Decomposition** | `issue-decomposition` | Splits an issue into smaller issues | [Details](Workflow-Issue-Decomposition) |
| 40 | **Design Proposal** | `design-proposal` | Produces a design proposal for an issue | [Details](Workflow-Design-Proposal) |
| 41 | **Design Proposal Delivery** | `design-proposal-delivery` | Posts the proposal to the issue before the accept gate | [Details](Workflow-Design-Proposal-Delivery) |
| 42 | **ADR Authoring** | `adr-authoring` | Produces an architecture decision record | [Details](Workflow-ADR-Authoring) |
| 43 | **Acceptance Criteria Authoring** | `acceptance-criteria-authoring` | Produces acceptance criteria for an issue | [Details](Workflow-Acceptance-Criteria-Authoring) |
| 44 | **Backlog Prioritization** | `backlog-prioritization` | Produces a ranked backlog | [Details](Workflow-Backlog-Prioritization) |

### Mentorship

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 45 | **Mentorship** | `mentorship` | Mentorship session state machine for one story | [Details](Workflow-Mentorship) |
| 46 | **Assessment** | `assessment` | Checks a junior developer's understanding | [Details](Workflow-Assessment) |
| 47 | **Blocker Diagnosis** | `blocker-diagnosis` | Hint, guidance, example, then a senior developer | [Details](Workflow-Blocker-Diagnosis) |

### Platform operations

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 48 | **Create Tenant** | `create-tenant` | Provisions a tenant schema, role and connection string | [Details](Workflow-Create-Tenant) |
| 49 | **Delete Tenant** | `delete-tenant` | Tears down one tenant | [Details](Workflow-Delete-Tenant) |
| 50 | **Clean Up Failed Tenant** | `clean-up-failed-tenant` | Best-effort teardown of a damaged tenant | [Details](Workflow-Clean-Up-Failed-Tenant) |
| 51 | **Rotate Secret** | `rotate-secret` | Mints, pushes, checks and activates a new secret version | [Details](Workflow-Rotate-Secret) |
| 52 | **Hourly Analytics Rollup** | `hourly-analytics-rollup` | Rolls last hour's events into analytics tables | [Details](Workflow-Hourly-Analytics-Rollup) |

### Repository operations

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 53 | **Git Commit Push** | `git-commit-push` | Coordinates a secret-path check, approval, commit, and optional push | [Details](Workflow-Git-Commit-Push) |
| 54 | **Branch Cleanup** | `branch-cleanup` | Scheduled, no model calls: deletes Tamma branches (`tamma/`, `adl/`) that are no longer needed | [Details](Workflow-Branch-Cleanup) |
| 55 | **Branch Sync** | `branch-sync` | Update a Tamma branch from its base, or resolve conflicts and rerun CI | [Details](Workflow-Branch-Sync) |
| 56 | **CI Health** | `ci-health` | Broken or flaky main: rerun once, record flakes, hold Tamma's merges while main is red, diagnose, then a revert PR, a quarantine PR or a ready issue | [Details](Workflow-CI-Health) |
| 57 | **Dependency Updates** | `dependency-updates` | Scheduled or from Dependabot alerts: scan, security review of majors, grouped and tested updates in one PR (a critical CVE gets its own), human merge gate | [Details](Workflow-Dependency-Updates) |
| 58 | **Release** | `release` | On command or schedule: plan the version, write notes and changelog, open a release PR, then tag, publish and deploy after a person merges it | [Details](Workflow-Release) |
| 59 | **Docs Task** | `docs-task` | tech_writer writes and reviews docs for a docs task or a code change; never blocks the merge, undone docs file an issue | [Details](Workflow-Docs-Task) |
| 60 | **Debug By Environment** | `debug-by-environment` | Picks how to debug from where the bug lives; prod only from redacted telemetry, then reproduced locally; no telemetry files a finding | [Details](Workflow-Debug-By-Environment) |
| 61 | **Debug Without Data** | `debug-without-data` | Reproduces a prod failure locally with fake data built from the shape of redacted telemetry; never copies prod data | [Details](Workflow-Debug-Without-Data) |
| 62 | **Database** | `db` | Read, update, delete, schema change and migration apply on a project's database from its runner: access table per environment, dry run, recent-backup check, human approval for prod | [Details](Workflow-Database) |
| 63 | **Add Logging** | `add-logging` | Add a missing log, span or metric where debugging found a blind spot; a data check keeps secrets and user data out of logs; a person merges | [Details](Workflow-Add-Logging) |
| 64 | **Production Logging Setup** | `prod-logging-setup` | Once per project: plan, implement and data-check logging as code, a person merges, the governance gate decides the deploy; then a scheduled check | [Details](Workflow-Prod-Logging-Setup) |
| 65 | **Server Access** | `server-access` | A short shell session on a server through the project's own access path; qa, staging and prod wait for a person, write mode never on staging or prod | [Details](Workflow-Server-Access) |
| 66 | **User Data Access** | `user-data-access` | Break-glass: approved, scoped, short-lived access to real user data in staging or prod; a person always approves, counts only come back | [Details](Workflow-User-Data-Access) |
| 67 | **Hosting** | `hosting` | Plans hosting, writes it as code and a deploy-target record, opens a PR a person merges, checks secrets by name, then deploys with a person at every stage and checks DNS, TLS and health | [Details](Workflow-Hosting) |
| 68 | **Project Setup** | `project-setup` | Gets an existing repository ready: a person picks the conventions and environments, one bootstrap PR adds `.tamma/config.json` and the agent runner, a person merges it, then a read-only check files issues for missing CI or `.gitignore` | [Details](Workflow-Project-Setup) |
| 69 | **Emergency Rollback** | `emergency-rollback` | Puts production back on the last release that worked after a deploy that already succeeded; finds the target in Tamma's deploy history, a person approves (2-hour window), every ending is a named status | [Details](Workflow-Emergency-Rollback) |
| 70 | **Incident Response** | `incident-response` | Runs an incident: a root-cause diagnosis, a response plan, an approved rollback through Emergency Rollback when the plan asks for one, and a blameless postmortem; each document goes through the document lifecycle | [Details](Workflow-Incident-Response) |
| 71 | **Test Plan Authoring** | `test-plan-authoring` | Writes the test plan for an issue: ranked risks, a strategy line per risk with its coverage, environments, entry and exit criteria; every accepted acceptance criterion must be tested by a line | [Details](Workflow-Test-Plan-Authoring) |
| 72 | **Exploratory Test Charter** | `exploratory-charter` | Writes the charter for an exploratory testing session (mission, areas to explore, each citing what it rests on); charter only, the session waits for Epic 42 | [Details](Workflow-Exploratory-Charter) |
| 73 | **Tech-Debt Triage** | `tech-debt-triage` | Scheduled or on command: marks each open `tech-debt` and `known-issue` issue `tamma:triaging` and starts a triage run for it without waiting; each run (`tech-debt-item-triage`) makes one reviewed triage decision and writes the labels | [Details](Workflow-Tech-Debt-Triage) |
| 74 | **Diff Review** | `diff-review` | Reviews a diff it is given and writes a `review` document (decision, issues, suggested fixes), checked against the issue's acceptance criteria and plan; separate from Code Review | [Details](Workflow-Diff-Review) |
| 75 | **Standup Synthesis** | `standup-synthesis` | Writes a standup digest for one repository from the team's events in a time window; every finding cites an event, each blocker names the role that owns it and becomes a `STANDUP.BLOCKER.FLAGGED` event; an empty window is skipped | [Details](Workflow-Standup-Synthesis) |
| 76 | **Threat Modeling** | `threat-model` | Writes the threat model for an issue's planned change: assets, threats, the plan's mitigations and the risk left; only a person may accept a model with high or critical risk left | [Details](Workflow-Threat-Model) |
| 77 | **Status Answer** | `status-answer` | Answers a status question ("is D15 done?", "what's waiting on me?") from sources read for that question, with a link per statement; never from memory | [Details](Workflow-Status-Answer) |

## Who starts what

Only the main chains. Each page lists every caller with line references.

```
ADL Orchestrator (restarts itself)
├── Issue Triage (fire and forget)
│   ├── Triage Item Cycle (fire and forget, one per item)
│   └── Dependency Updates (fire and forget, Dependabot alerts)
│       ├── Triage Context Gathering → Document Lifecycle
│       └── Triage PO Decision → Document Lifecycle
├── Split Parent Acceptance (fire and forget; a split parent whose children are all closed)
│   └── Final Acceptance; then Update Issue Status (close, or tamma:error)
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
    │   └── Debug Diagnosis, TDD Cycle → agent run, Testing Pipeline
    ├── CI With Debug Retry → Testing Pipeline, Debugging
    ├── Security Scan → Code Review Panel
    ├── Final Acceptance → Update Issue Status; gaps go back to a coding agent run
    ├── Merge Approval → Branch Sync, Merge, CI With Debug Retry
    ├── Deployment Pipeline → LLM Call
    └── Update Issue Status (fire and forget, many steps)

Document Lifecycle → LLM Call, Document Review → Review Panel / Review Single Reviewer

Mentorship (no in-repo caller) → Context Gathering, Assessment, Plan Generation, TDD Cycle,
  Testing Pipeline, Code Review, Blocker Diagnosis, Debugging

Started by hosted services or API endpoints: Delete Tenant,
Clean Up Failed Tenant, Rotate Secret, Hourly Analytics Rollup
Started by a tenant schedule: Branch Cleanup, Dependency Updates, Release, Production Logging Setup (check)
Started on command or by a tenant schedule: Tech-Debt Triage → Update Issue Status (mark), Tech-Debt Item Triage (→ Document Lifecycle, Update Issue Status)
Started on command or by a tenant schedule: Release → CI With Debug Retry, Deployment Pipeline
Database (no in-repo starter yet) → Branch Creation, Create Issues, Pull Request, CI With Debug Retry, Merge Approval
Started on command: Add Logging → Pull Request, CI With Debug Retry, Deployment Pipeline;
  Production Logging Setup → Pull Request, CI With Debug Retry, Deployment Pipeline
Started on command (dashboard "add project"): Project Setup → Create Issues
Started on command, from chat or by Incident Response: Emergency Rollback → LLM Call
  (an owner or admin always approves)
Started on command: Incident Response → Incident Diagnosis, Incident Response Plan,
  Emergency Rollback (when the plan asks), Incident Postmortem (each stage → Document Lifecycle)
Create Tenant has no in-repo starter.
Debug By Environment (no in-repo starter yet) → Branch Creation, Debug Without Data, Debugging
Server Access, User Data Access (no in-repo starter yet; a person answers the approval through the API)
Hosting (no in-repo starter yet) → CI With Debug Retry, Deployment Pipeline
```

---

_See also: [Architecture](Architecture) · [How work documents are reviewed](Document-Lifecycle) · [SaaS home](Home)_
