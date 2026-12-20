---
schema: 1
kind: pr
pr: 761
title: Set doc.accept.acceptance_criteria action key on requirements approve wait
date: 2026-12-18
session: 24acbbd0-190c-40bb-905c-6ab56d6562be
agent: claude-code
---

## What happened

The approve wait of the `desktop-requirements` flow now tells Desktop what the wait is for.
In `DesktopRequirementsPolicy.PauseForApproval` the wait carries
`ActionKey = "doc.accept.acceptance_criteria"` (`ApproveActionKey`), and, when the document
went ahead on stated assumptions, `Assumed` and `AssumptionReason`. These travel from
`DesktopRequirementsPrepareStepActivity` through `DesktopRequirementsWorkflow` into
`WaitForHumanResponseActivity` (`WaitActionKey`, `WaitAssumed`, `WaitAssumptionReason`), so the
BrainCell bridge emits them on both `next-step` and `/active` responses.

An automated `proceed` (`answered_by == auto`) on a `desktop-requirements` wait is now refused
with `400 proceed_requires_user`, so only the person can skip the clarifying questions and
grant `user_skipped`.

Tests added in policy and bridge: `action_key`, `assumed` and `assumption_reason` (including a
`VerdictEscalate` with no rounds left), `AnsweredBy.Auto` recorded in the run events, and the
rejection of an automated `proceed`. `dotnet test` of the BrainCell and `TriageFlowStructure`
suites: 788 of 788 passed. Companion PRs: tamma-desktop #859 and tamma-brain #44.

## What we learned

A missing or omitted `answered_by` on `/respond` still counts as the person (`user`) on
purpose: older Desktop clients never send `answered_by` and only answer waits on behalf of the
person.

## Keep doing

Change the wire fields in this repo together with the Desktop and gateway PRs, and name the
companion PRs in the description.
