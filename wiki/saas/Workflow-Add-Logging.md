---
title: "Workflow: Add Logging"
---

**Definition ID:** `add-logging`
**Class:** `AddLoggingWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/AddLoggingWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Observability/LoggingFlows.cs`

## Purpose

Add Logging adds a missing log line, trace span or metric where debugging or a review found a blind spot. Logs must never carry secrets or user data, so a data check reviews every change before it ships.

The flow sets the steps, roles and gates. The agent uses the logger, tracer and conventions the project already has. Tamma never picks a logging product.

## Where it runs

A workflow or a person starts it with the gap. No in-repo workflow starts it yet. Debugging does not yet report a missing signal; that hook is a follow-up.

## Flow

```
Start -> gap readable? (needs where + missing; no -> failed)
  -> LOG.SIGNAL.PLANNED -> read repo config
  -> file or reuse the "Add missing logging: <where>" issue (tamma:observability)
  -> create or reuse its tamma/ branch
  -> Next step
     Write       -> agent run as developer / add-observability -> LOG.SIGNAL.WRITTEN -> Data check
     Data check  -> read-only run as security / audit-secrets
                    -> LOG.DATA_CHECK.PASSED, LOG.REDACTION.LEAK or LOG.DATA_CHECK.FAILED
                    |-- approve    -> Code review
                    |-- changes    -> Write again with the findings (at most 3 writes)
                    '-- no verdict -> failed
     Code review -> read-only run as senior_developer / code-review -> LOG.SIGNAL.REVIEWED
                    |-- approve    -> Ship
                    |-- changes    -> Write again (at most 3 writes)
                    '-- no verdict -> failed
     still changes after 3 writes -> needs-human (LOG.SIGNAL.REJECTED)
  Ship -> open the pull request (tamma:observability) -> CI once
       -> a person reviews and merges it (Tamma never merges)
       -> deployment-pipeline (its effect:deploy.prod gate governs production)
       -> LOG.SIGNAL.ADDED
Any other end -> comment on the issue + needs-human label -> LOG.SIGNAL.FAILED / REJECTED
```

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Write | `developer` / `add-observability` | An agent run in the repository's GitHub Actions (runner task `implement`). It logs a structured event with a stable name, carrying only ids, counts, durations, status and error codes, and adds a test that the line is emitted. A rewrite gets the reviewer's findings in `reviewNotes`. |
| Data check | `security` / `audit-secrets` | A read-only review run (runner task `review`) over the branch diff. Any log line, span attribute or metric label that carries a secret, user data or a request or response body is a critical finding. Findings send the change back to Write. |
| Code review | `senior_developer` / `code-review` | A read-only review run over the branch diff. Changes send it back to Write. |
| Ship | — | `pull-request`, then `ci-with-debug-retry` with no retries, then a person merges on the platform (`WaitForPRMergedActivity`, the usual SLA), then `deployment-pipeline`. |

The steps name roles and actions only. The provider is the runner's default.

## Inputs and outputs

**Inputs:** `repository`, `tenantId`, `baseBranch` (default `main`), `gapJson`:

```json
{ "where": "billing/charge retry", "missing": "no log when a retry gives up", "why": "could not tell retries from failures", "sourceIssue": 123 }
```

| Output | Meaning |
|---|---|
| `outcome` | `added`, `needs-human` or `failed` |
| `issueNumber` | The tracking issue |
| `prNumber` | The pull request, or `0` |
| `detail` | Why it ended this way |

## Events

`LOG.SIGNAL.PLANNED`, `LOG.SIGNAL.WRITTEN`, `LOG.DATA_CHECK.PASSED`, `LOG.REDACTION.LEAK`, `LOG.DATA_CHECK.FAILED`, `LOG.SIGNAL.REVIEWED`, `LOG.SIGNAL.ADDED`, `LOG.SIGNAL.REJECTED`, `LOG.SIGNAL.FAILED`. Tags: `flow`, `issueNumber`, `prNumber`, `repository`, `tenantId`.

## Not covered

- Starting from Debugging when a diagnosis finds a missing signal.
- The Desktop version. Desktop workflows are in the [Desktop wiki](/desktop/workflows).
