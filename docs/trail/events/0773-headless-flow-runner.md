---
schema: 1
kind: pr
pr: 773
title: Headless Brain flow runner (dry-run, sandbox, replay)
date: 2026-12-20
session: 5c432210-7a9f-4486-8976-86fd044aa72c
agent: claude-code
---

## What happened

`apps/tamma-elsa/tools/Tamma.FlowRunner` runs a Brain flow definition file with no live cell,
Docker, database or network. It hosts Elsa in memory with the real bridge service, seeds the flow
and the sub-flows it pins, and plays the Desktop's part. `dry-run` stubs every step, `sandbox`
takes replies from a script, and `replay` runs a recording again and can compare two versions.
Events are JSON lines on stdout; breakpoints are controlled on stdin. The contract is the tool's
`README.md`.

One review by another model found six important defects, all fixed: the parent never got its
children's results, a replay that did not finish exited 0, both sides of `--against` used the same
sub-flows, an abort let the paused step run, malformed replies crashed, and host services leaked
when a definition did not load. Fixing the weak replay test showed one more: replay missed runs
that take the same steps but end differently.

## What we learned

- "Every root flow finishes" was too weak a test. Triage, requirements, coding and debug finished
  at an escalation, because the stub receipts had no stage-specific fields. A dry-run test has to
  assert the normal end, not only that the run ended.
- A replay compares the end of the run as well as its steps.
- Elsa's SQLite provider was not available offline, so the store is in memory only.
- CI runs only on pull requests based on `main`. A stacked one gets its first checks when it is
  pointed at `main`.

## Keep doing

Drive new flow versions through the real bridge in the runner rather than through a second
implementation of the rules. Make a test prove a changed outcome, not only that some difference
was reported.
