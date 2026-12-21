---
schema: 1
kind: pr
pr: 789
title: Run every step whose branch arrived after a retry loop
date: 2026-12-21
session: a09c577e-d7d9-47ce-bfcc-48ce0c136780
agent: claude-code
---

## What happened

The skipped-step bug from #734 was checked in all 83 coded workflows. 24 had a loop in their main
flowchart. Six lost steps with every retry failing (AddLogging, CodeReview, Db, IssueTriage,
ProdLoggingSetup, SingleIssueCycle), and five more could on some routes through the graph.
`FlowJoins.WaitAny` now creates an `AnyBranchJoin`, which runs when a branch arrives. Four
workflows got joins they did not have.

## What we learned

- One join class fixed most workflows. Nesting each loop, as #786 did, would have meant rewriting
  each flowchart.
- CodeReview crashed instead of skipping: Elsa refuses a loop back to a step that the run may not
  have passed.
- Walking the graph finds routes that no scripted scenario reaches. Running the real decisions
  shows which of them can happen. Both are needed.

- Saving and resuming the run at each wait is a test of its own. It showed that Elsa forgets, on
  a resume, that a step was entered through a loop's backward connection. No workflow is hit today.

The review by another model found no production defect. It asked for stricter tests: no step may run
without an arrival, a real save and resume, exact merge counts and events, and mixed laps.

## Keep doing

Run new tests against the old code too, and list which ones fail there.

## Stop doing

Do not use Elsa's own `FlowJoin` in a flowchart with a loop. Use `FlowJoins.WaitAny`.

## Open

The Brain flow definitions are not in this repository and were not checked.
