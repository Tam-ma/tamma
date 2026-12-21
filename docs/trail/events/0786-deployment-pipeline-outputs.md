---
schema: 1
kind: pr
pr: 786
title: Write the deployment pipeline's outputs when a stage fails every retry
date: 2026-12-21
session: a09c577e-d7d9-47ce-bfcc-48ce0c136780
agent: claude-code
---

## What happened

`deployment-pipeline` finished with no outputs when a stage failed every retry (#734). Runtime
tests that take each stage to its cap reproduced it, and showed that dev and staging failures also
lost `DEPLOY.PIPELINE.FAILED`. Each stage with its retry loop is now a nested flowchart, so the
pipeline's own flowchart has no loop.

The review by another model found one older defect on the same path, fixed here: a deploy reply
whose `status` was not text threw, instead of counting as a failed deploy.

## What we learned

- Elsa 3.5's flowchart counts visits per link. A retry loop piles skips on the untaken branches,
  and a later `WaitAny` join can then be skipped. The run ends quietly.
- The issue described less than was broken. Checking the events as well as the outputs found the
  second loss.
- The in-memory test host records no domain events until event persistence and an API address are
  configured, so an "event was sent" check needs both.

## Keep doing

Take every retry loop to its cap in a runtime test, and check outputs and events there.

## Stop doing

Do not put a retry loop in a flowchart that has `WaitAny` joins after it. Nest the loop.

## Open

Other workflows with a retry loop ahead of `WaitAny` joins have not been checked.
