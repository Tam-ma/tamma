---
schema: 1
kind: pr
pr: 772
title: Brain flows as versioned definition files
date: 2026-12-20
session: 5c432210-7a9f-4486-8976-86fd044aa72c
agent: claude-code
---

## What happened

The eight workflows a Desktop-pool Brain cell runs moved from C# builders to Elsa 3 JSON files,
one per version: `apps/tamma-elsa/flows/brain/definitions/<id>/<x.y.z>.json`, all at `1.0.0`. The
C# workflow classes only load the files. Activities, policies and safety bounds stay in code.

- Published files never change (`published.lock.json` and a test). `FlowBumpRules` computes the
  version bump a diff needs. A run stays on the version it started on, and so do its sub-flows.
- A file names the lowest cell engine that can run it. An older cell answers
  `409 needs_newer_cell` for such a run and leaves it suspended.
- The activity catalog and the release manifest are generated files; a test fails when they are
  stale. `TAMMA_UPDATE_BRAIN_FLOWS=1` with the BrainFlows tests regenerates them.
- `BrainFlowEquivalenceTests` (86 cases) ran the old builders and the new files through the real
  bridge, on v1, v2 and v3, and every directive and event had to match.

One review by another model found problems that were fixed before the merge. Among them: a parent
run did not record the engine its sub-flows need, `ELSA_SEED_FORCE` could publish an older version
over a newer one, unpublished Studio drafts could run, and the v3 equivalence cases were not
running real v3.

## What we learned

- The wiki's workflow graphs are read from source. Moving a workflow out of C# broke the wiki
  check until `packages/workflow-viewer/scripts/generate-metadata.js` read the JSON files.
- A wiki link to a section fails when the page is generated and has no such heading. Put the
  section on a hand-written page.
- Inline lambdas in a workflow cannot be saved as JSON. `git-commit-push` and `repo-hygiene` had
  to become named activities first.
- An equivalence test must assert the mode it claims to cover. The v3 cases passed while running
  as v2, because the `full_v3` capability was not declared.
- Elsa's own scheduler timers are not covered by the newer-engine guard; only the bridge, the
  parked-run sweep and retention are.

## Keep doing

Keep the old implementation beside the new one in tests while moving it, and compare them step by
step. Run the wiki typecheck, tests and build locally after moving or renaming a workflow.
