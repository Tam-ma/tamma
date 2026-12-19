---
schema: 1
kind: pr
pr: 763
title: BrainCell protocol v3, 15 canonical roles, full desktop-triage seats (D14-1, D15-1, D15-2)
date: 2026-12-19
session: 24acbbd0-190c-40bb-905c-6ab56d6562be
agent: claude-code
---

## What happened

Added the Elsa side (`apps/tamma-elsa`) of stories D14-1 (protocol v3), D15-1 (15 canonical
roles) and D15-2 (full `desktop-triage` seats). Everything new sits behind a v3 gate, so
released v1 and v2 Desktops see the wire they saw before.

**The gate (D14-1 AC5).** A run is v3 only when `BrainCellOptions.EnableFullV3`
(`TAMMA_BRAIN_CELL_ENABLE_FULL_V3`, default false) is on and the client asked for
`protocol_version: v3` and declared the `full_v3` capability. Otherwise a v3 request is stored
and run as v2, so with the flag off there are no canonical roles, review votes, split panel or
v3 wait fields. Fan-out children inherit the parent's version and its `full_v3` mark.
`BrainCellProtocolVersion` (`Normalize`, `IsAtLeastV2`, `IsAtLeastV3`) replaced every
`== "v2"` check, so v3 is never read as v1.

**D14-1.** `BrainCellDtos.cs` gained the v3 DTOs, enums and capabilities (`full_v3`,
`narration`, `intervene`, `done_facts`, `project_probe`, `new_project`). Strict checks:
`autonomy_dial` must be 0..=100 (101 or more is a 400, never clamped); `client_request_id` must
be non-blank, at most 128 UTF-8 bytes and free of control characters; `pull_facts` is required
on `repo_pulled` and refused on any other trigger; `/triggers/pending` takes at most 128
project ids. New signed routes `/internal/brain/v1/triggers/fire`, `/triggers/pending` and
`/workflows/intervene` answer `422 full_v3_disabled` while the flag is off. Intervene checks
the whole request and then answers `422 not_implemented` and writes nothing; a retry with the
same `client_request_id` gets the same answer and leaves no duplicate events.

**D15-1.** `BrainRole` has the 15 canonical roles. `planner`, `implementer` and `repairer`
still parse for v1/v2 clients and `triager` is rejected. `RolePhaseMap` gets the alias
`pentester` to `security`.

**D15-2.** On v3 runs `desktop-triage` is: `mark`, `split.create`, `labels.write` and `unmark`
as `orchestrator` with no LLM call; `triage.context` and `split.decompose` as `developer`;
ambiguity, `decision.ac` and `decision.draft` as `product_owner`; and
`decision.review.{developer,tester,pentester,devops}`, each seat under its own role with
`review_vote: true`. The decision review passes on 3 or more approvals out of 4; the split
(`split.review.*`, then `split.decide`) passes on a majority, is redrafted at most twice, and
`orchestrator` decides if there is still no majority. A failed or malformed vote, or one whose
`executed_role` is another seat's role, is retried and never counted as a reject. `orc/decide`
treats any `review_vote` step as a review, so specialist seats go to a different provider than
the one that did the work.

**Tests.** `Tamma.Activities.Tests` (BrainCell and Triage): 1124 passed. `Tamma.Core.Tests`
(RolePhaseMap, AgentRole, Triage): 84 passed. `Tamma.Api.Tests` (Agents): 882 passed, 5 failed;
the 5 are the ResolveAgent, ResolveForPhase and ValidateConfig 500s that also fail on main.

## What we learned

Released Desktops (`triage.rs`) accept a vote only on
`decision.review.{developer,tester,security,devops}` and know no split review, so any new stage
id must stay behind the v3 gate. Review ran two rounds (round 1 by Claude Opus 5.5):

- Round 1 found specialist seats not avoiding the work provider, v1/v2 clients getting the new
  roles, intervene skipping the `full_v3` check and `project_ids: null` giving a 500.
- Round 2 (fixed in 5259d59fa) found that v1/v2 runs got `decision.review.pentester` and the
  split panel, that turning the flag off did not turn v3 off, and that intervene wrote events
  and returned the same step. Released Desktops (`triage.rs`) accept a vote only on
  `decision.review.{developer,tester,security,devops}` and know no split review, so v1/v2 runs
  keep those stage ids (`decision.review.security` for the third seat), go from
  `split.decompose` straight to `split.create`, and keep the roles `planner`, `reviewer` and
  `orchestrator` with no `review_vote` or `output_schema`. A run saved mid-review at
  `decision.review.developer` or `.tester` finishes on the released ids.
- Each stage gets a fresh retry budget whenever it is entered anew, such as the same seat in a
  later round. The per-round retry budget was fixed in round 2.

## Keep doing

Gate a new wire version on both a server flag and the client's own declaration, and test the
flag-off, flag-on-without-capability and both-on cases (the PR added bridge tests for all
three) plus v1/v2 stage ids for runs in flight.

## Open

- Desktop's `StepDirective` has no `review_vote` field. The TammaBrain gateway branch
  `feat/d14-1-d15-protocol-v3-roles` (d1a23cf, not yet in a PR) forwards `review_vote` and
  `output_schema` on v2+ and covers both in `directive_hash`. Desktop does not verify that
  hash and ignores unknown fields, so the field is dropped there for now. Desktop needs it for
  D15-2.
- The RepoGit `proposal-changed` outcome is not limited to v3 clients. Each loop it causes
  still passes the human approval step.
- Intervene has no effect yet: `intervention.applied` and `step.skipped` are recorded once the
  effect exists.
