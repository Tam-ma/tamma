# Desktop workflows

The brain cell runs these Elsa workflows for Tamma Desktop. See [the brain cell model](Brain-Cell-Model) for how a step moves between the cell and the computer, and [Planned workflows](Planned-Workflows) for what is being designed.

| # | Workflow | Definition ID | Description | Page |
|---|----------|---------------|-------------|------|
| 1 | **Desktop Issue Cycle** | `desktop-issue-cycle` | One issue, one client step at a time: plan, implement (optional fan-out), verify and repair, review, accept (final acceptance), and v2 delivery | [Details](Workflow-Desktop-Issue-Cycle) |
| 2 | **Desktop Subtask** | `desktop-subtask` | One fanned-out part of a non-code issue (docs, chore): implement, verify and repair, complete | [Details](Workflow-Desktop-Subtask) |
| 3 | **Repo Hygiene** | `repo-hygiene` | Checks paths, proposes fixes, and applies them after approval | [Details](Workflow-Repo-Hygiene) |

| 4 | **Desktop Triage** | `desktop-triage` | Decide how to label or split an issue | [Details](Workflow-Desktop-Triage) |
| 5 | **Desktop Requirements** | `desktop-requirements` | Ask about unclear details of any work request, then write requirements for approval | [Details](Workflow-Desktop-Requirements) |
| 6 | **Desktop Coding** | `desktop-coding` | One task in, one tested change out: design notes, failing tests, implement, refactor, run and check, self-review | [Details](Workflow-Desktop-Coding) |
| 7 | **Desktop Debug** | `desktop-debug` | Find and fix a bug whose cause is not known: gather evidence, reproduce, test hypotheses, document the root cause, fix and verify | [Details](Workflow-Desktop-Debug) |

Desktop can also run [Git Commit Push](/saas/workflows/git-commit-push).

These workflows are versioned definition files: see [Brain flow files](Brain-Cell-Model#brain-flow-files).
