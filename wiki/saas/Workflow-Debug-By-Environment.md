---
title: "Workflow: Debug By Environment"
---

**Definition ID:** `debug-by-environment`
**Class:** `DebugByEnvironmentWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DebugByEnvironmentWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Debugging/DebugFlows.cs`, `DebugAccessTable.cs`, `RedactionCheck.cs`

## Purpose

Debug By Environment picks how to debug from where the bug lives: `local`, `dev`, `qa`, `staging` or `prod`. The closer to prod, the less direct access. Prod is debugged only from logs, metrics and traces, then reproduced locally without prod data.

An empty or unknown environment counts as `prod`.

## Access

The gates come from the environment access table. The flow acts only where the table says **auto**. Anything else is not done, and the flow works from logs only.

| | local | dev | qa | staging | prod |
|---|---|---|---|---|---|
| Logs, metrics, traces | auto | auto | auto | auto | auto (redacted) |
| Attach a debugger | auto | auto | ask → logs only | human → logs only | never |
| Server shell | not used | not used | not used | not used | not used |

Attaching to prod is never done. The flow never opens a server shell.

## Flow

```
Start (DEBUG.ENV.SELECTED)
  -> branch given? else branch-creation (reuse the issue's tamma/ branch)
  -> local:
       reproduce in the runner (tester / write-regression-test; may attach a debugger)
       |-- reproduced          -> DEBUG.REPRODUCED.SUCCESS -> Diagnose
       |-- not yet, 1st try    -> DEBUG.REPRODUCED.FAILED  -> try again with the notes
       '-- not after 2 tries   -> needs-human
  -> dev, qa, staging, prod:
       attach allowed? no -> DEBUG.ATTACH.DENIED (logs only)
       read telemetry (devops / collect-telemetry, read-only run)
       |-- no logs or telemetry -> DEBUG.TELEMETRY.MISSING -> finding -> needs-human
       |-- evidence holds user data or a secret -> LOG.REDACTION.LEAK -> drop it -> finding -> needs-human
       |-- run failed or no report -> DEBUG.TELEMETRY.FAILED -> failed
       '-- DEBUG.TELEMETRY.COLLECTED
             |-- prod -> Debug Without Data (reproduce locally with fake data)
             |            |-- reproduced -> Diagnose
             |            '-- not        -> needs-human (the child filed its finding)
             '-- dev, qa, staging -> Diagnose
Diagnose = the existing Debugging workflow (BugInvestigation mode) with the redacted
           evidence, the reproduction and the failing test already committed
           -> resolved (fix committed, CI green on that commit), or needs-human
A missing signal the telemetry run named -> an observability finding
-> DEBUG.FINDING.FILED / .FAILED (when a finding is due) -> DEBUG.ENV.COMPLETED -> outputs
```

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Branch | — | Uses the given branch, or `branch-creation` with `reuse`. No branch → `failed`. |
| Telemetry | `devops` / `collect-telemetry` | A read-only run in the repository's GitHub Actions (runner task `investigate`, runner 1.8.0+). The agent reads logs, metrics and traces with the tools the project already uses and writes `.tamma/report.json`. It may attach a debugger only in dev. |
| Leak check | — | `RedactionCheck` looks for e-mail addresses, card numbers, JWTs, bearer tokens, API keys, private keys and URL credentials. A hit drops the evidence. An agent that finds the source unredacted reports `"telemetry": "unredacted"` without the values; that is a leak too. A report that says it attached where the access table does not allow it fails the step. |
| Reproduce (local) | `tester` / `write-regression-test` | A runner task that commits a failing test or script. Two tries. The runner gives this run its own instructions: reproduce the defect, do not fix it, leave the test failing (`runner/github-actions/tamma-agent.yml`). |
| Prod → local | child [Debug Without Data](Workflow-Debug-Without-Data) | Rebuilds the failing path from redacted evidence and reproduces it with fake data. |
| Diagnose | child [Debugging](Workflow-Debugging) | Hypotheses, `debug-diagnosis`, and a fix committed on the branch by a runner run (`developer` / `implement-fix`). On the local and prod paths it gets the failing test the reproduction already committed (`regressionTestFilesJson`, `regressionCommitSha`), runs CI on it, and fixes on top; on dev, qa and staging it commits its own. Resolved only when CI passed on the fix commit. |
| Finding | — | `create-issues` files a `tamma:observability` issue: no telemetry, a redaction leak, or a missing signal. The body holds no evidence. |

The steps name roles and actions only. The agent picks the tools: log provider, debugger and telemetry query.

## Rules

- **Fail closed.** A run that times out, fails or writes no readable report ends the flow. Nothing is guessed.
- **No workaround for missing logging.** A project with no logs or telemetry gets a finding, and the bug goes to a person.
- **No user or tenant data in events or issues.** Events carry the environment, step outcomes, counts and issue numbers. Evidence goes only to the model steps, after the leak check.
- **Add logging** is not automated yet. A missing signal is filed as a finding for a person.

## Inputs and outputs

**Inputs:** `repository`, `issueNumber`, `issueTitle`, `environment`, `symptom`, `branchName` (optional), `baseBranch`, `conventions`, `tenantId`.

| Output | Meaning |
|---|---|
| `success` | `true` only for `resolved` |
| `status` | `resolved`, `needs-human` or `failed` |
| `environment` | The environment used (`prod` when the input was empty or unknown) |
| `findingIssue` | The finding filed by this flow or by Debug Without Data, or `0` |
| `detail` / `error` | Why it ended. Never agent or evidence text. When Debugging escalated, its reason code and detail are added (for example `fix-no-commit: the fix run committed nothing to the branch`) |

## Events

`DEBUG.ENV.SELECTED` (first step, attach and telemetry access), `DEBUG.ATTACH.DENIED` (access and the logs-only fallback), `DEBUG.TELEMETRY.COLLECTED` / `.MISSING` / `.FAILED`, `LOG.REDACTION.LEAK` (the kinds found, never the values), `DEBUG.REPRODUCED.SUCCESS` / `.FAILED`, `DEBUG.FINDING.FILED` / `.FAILED`, `DEBUG.ENV.COMPLETED` (status, reason, tries, finding). Tags: `issueNumber`, `repository`, `environment`, `tenantId`. The Debugging child adds its own `DEBUG.*` events.

## Not covered

- Waiting for a person to approve an attach in qa or staging. Those environments work from logs only.
- A read-only staging shell. That needs the server-access flow, which does not exist yet.
- Callers. Nothing starts this flow automatically yet. Start it through the Elsa API with the inputs above.
- The Desktop app. See the [Desktop wiki](/desktop/workflows).
