---
title: "Workflow: Desktop Issue Cycle"
---

**Definition ID:** `desktop-issue-cycle` (child part: `desktop-subtask`)
**Class:** `DesktopIssueCycleWorkflow` (rules in `DesktopCyclePolicy`)
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DesktopIssueCycleWorkflow.cs`

## Purpose

The Desktop Issue Cycle drives one issue on a person's own machine through Tamma Desktop. The workflow hands Desktop one step at a time; Desktop runs it locally and sends back a receipt.

## Stages

```
root (v1): plan -> implement (or fan-out) -> verify <-> repair -> sync -> review -> complete
root (v2): plan -> implement (or fan-out) -> verify <-> repair -> sync -> review
           -> push -> open_pull_request -> merge -> complete
child    : implement -> verify <-> repair -> complete
```

## The sync stage

After verify passes, `sync` brings the branch up to date with its base branch: the agent fetches the base, merges it in, resolves conflicts and commits the merge.

- The receipt reports `"changed": true` when the branch got new commits. The cycle then goes back to **verify**, so the merged code is built and tested again.
- Otherwise (`"changed": false`, or no flag) the cycle goes on to **review**.
- A conflict in a migration or in CI or deploy config, or a file the agent is not sure about, is reported as **blocked**. On v2 the cycle pauses for a person (retry with guidance or abort); on v1 it escalates.
- Sync shares no retry budget with verify; a failed sync is retried twice, then escalates.
- Child parts (`desktop-subtask`) do not sync; the parent syncs once the parts are merged.

The server-side equivalent for pull requests is [Branch Sync](Workflow-Branch-Sync).
