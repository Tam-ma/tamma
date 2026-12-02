# Planned Desktop workflows

> **Not built yet.** None of the workflows on this page exist in the code. They are being designed. Names and steps may change.

## desktop-orchestrator

A copy of the SaaS [ADL Orchestrator](../saas/Workflow-ADL-Orchestrator) for Desktop. It picks ready issues from the tracker and starts a cycle when a slot is free.

## Triage

Prepares an issue so it is ready for work. Triage never starts work; the orchestrator picks ready issues when a slot is free.

1. Mark the issue as under triage.
2. Gather context.
3. Clear ambiguity.
4. Decide with several agents.
5. If the issue is split, run a small loop for each child. A child inherits the parent's kind and is not triaged again.
6. Mark the result and save it on the tracker.

## git-commit-push

Stage → hygiene check → approve → commit → push → report.

## repo-hygiene

Hygiene check → propose → approve → apply → report.

---

_See also: [Desktop workflows](Workflows) · [Brain cell model](Brain-Cell-Model)_
