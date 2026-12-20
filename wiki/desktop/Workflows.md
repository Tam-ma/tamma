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

## Brain flow files

Each workflow above is an Elsa 3 definition file, one per version, under
`apps/tamma-elsa/flows/brain/definitions/<id>/<major.minor.patch>.json`. The files are the
source of truth; the cell loads every version it ships, and a run stays on the version it started
on. Each file declares the cell engine it needs (`requires.engine: ">=N"`) and the sub-workflows it
starts, with a version range (`requires.flows`). Published versions never change: a fix, an
addition or a contract change is a new patch, minor or major version.

`flows/brain/catalog/activity-catalog.json` lists the steps a flow can use (inputs, outputs,
outcomes and the safety bounds the cell enforces), the engine versions, and where each flow is
used. `flows/brain/release-manifest.json` lists what a cell release ships. A run pinned to a flow
version an older cell cannot run is left suspended until a newer cell returns. See
`apps/tamma-elsa/flows/brain/README.md` for the full rules.
