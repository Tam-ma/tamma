---
title: "Workflow: Debug Without Data"
---

**Definition ID:** `debug-without-data`
**Class:** `DebugWithoutDataWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DebugWithoutDataWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Debugging/DebugFlows.cs`, `RedactionCheck.cs`

## Purpose

Debug Without Data reproduces a prod failure locally when the real data can't be used. It rebuilds the failure from redacted logs and traces, generates fake data with the same shape, and reproduces it. Prod data is never copied.

## Where it runs

[Debug By Environment](Workflow-Debug-By-Environment) calls it for `prod` (and for an unlabelled environment) and waits for it.

## Flow

```
Start
  -> evidence and branch given? no -> failed
  -> leak check on the evidence
     '-- leak -> drop the evidence -> LOG.REDACTION.LEAK -> finding -> leak
  -> DEBUG.REPRO.STARTED
  -> rebuild the failing path (developer / plan-debugging, read-only run)
     |-- not enough signal -> finding (what was missing) -> not-reproduced
     '-- no readable report -> failed
  -> fake data + replay (tester / generate-test-data, commits fixtures)
     |-- reproduced        -> regression test
     |-- not, 1st try      -> DEBUG.REPRODUCED.FAILED -> try again with the notes
     '-- not after 2 tries -> finding -> not-reproduced
  -> regression test (tester / write-regression-test, commits the test)
     '-- DEBUG.REPRO.SUCCESS -> reproduced
Any other end -> DEBUG.FINDING.FILED / .FAILED (when a finding is due) -> DEBUG.REPRO.FAILED
```

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Leak check | — | `RedactionCheck` on the evidence. Anything that looks like user data or a secret is a redaction bug: the evidence is dropped and a `tamma:observability` finding is filed. |
| Rebuild | `developer` / `plan-debugging` | Read-only run (runner task `investigate`). Works out the request sequence, the code path and the data shape (types, nulls, sizes, counts) from the evidence and the schema in the repo. |
| Fake data | `tester` / `generate-test-data` | Builds fixtures or a seed script from the shape only, seeds it and replays the requests on the runner. Redaction markers stay markers. Two tries. |
| Regression test | `tester` / `write-regression-test` | Turns the reproduction into a test that fails now. The runner tells this run not to fix the defect and to leave the test failing, instead of the usual "make the tests pass". |

The fixtures and the test are commits on the branch, so they are reviewed with the fix.

The input is only redacted telemetry and the repo. This flow never reads prod rows, opens a shell or uses break-glass.

## Inputs and outputs

**Inputs:** `repository`, `issueNumber`, `issueTitle`, `branchName`, `baseBranch`, `symptom`, `evidence` (redacted), `environment`, `conventions`, `tenantId`.

| Output | Meaning |
|---|---|
| `success` | `true` only for `reproduced` |
| `status` | `reproduced`, `not-reproduced`, `leak` or `failed` |
| `reproduction` | How to run the reproduction (empty unless reproduced) |
| `regressionCommitSha`, `regressionTestFilesJson` | The commit and files of the failing regression test (empty unless reproduced). [Debug By Environment](Workflow-Debug-By-Environment) hands them to [Debugging](Workflow-Debugging), which runs CI on that test instead of writing another |
| `findingIssue` | The finding filed, or `0` |
| `detail` / `error` | Why it ended. Never evidence text |

## Events

`LOG.REDACTION.LEAK` (kinds only), `DEBUG.REPRO.STARTED`, `DEBUG.REPRODUCED.FAILED` (a failed try), `DEBUG.REPRO.SUCCESS`, `DEBUG.REPRO.FAILED` (status, reason, finding), `DEBUG.FINDING.FILED` / `.FAILED`. Tags: `issueNumber`, `repository`, `environment`, `tenantId`. Data: tries, reasons and issue numbers only.

## Not covered

- Adding the missing logging and waiting for the bug to happen again. A missing signal is filed as a finding for a person until the add-logging flow exists.
- The Desktop app. See the [Desktop wiki](/desktop/workflows).
