---
schema: 1
kind: pr
pr: 762
title: Make ProviderTurn max_turns optional and drop fixed step defaults
date: 2026-12-18
session: 24acbbd0-190c-40bb-905c-6ab56d6562be
agent: claude-code
---

## What happened

`max_turns` on the Brain-to-Desktop `ProviderTurn` is now optional. In `BrainCellDtos.cs`
`ExactCall.ProviderTurn.MaxTurns` went from `ushort` to `ushort? MaxTurns = null`;
`ExactCallJsonConverter` accepts an omitted or `null` `max_turns` on read and leaves
`"max_turns"` out on write when it is `null`. A missing or `null` value means no turn limit.

The Desktop policies (`DesktopCodingPolicy`, `DesktopCyclePolicy`, `DesktopDebugPolicy`,
`DesktopReviewSettle`, `DesktopRequirementsPolicy`, `DesktopTriagePolicy`) no longer send fixed
default turn caps (the PR names 24, 40, 60 and 16 as examples). A limit will be sent only once
a later history- or setting-based design fills it. The directive schema fixture
`internal_cell_directive_response.json` no longer lists `max_turns` as required and types it
`["integer", "null"]`. A new test, `ProviderTurn_MaxTurnsIsOptionalOnWire_AndDefaultPoliciesOmitIt`,
and a fixture, `Fixtures/rust/directive_execute_no_max_turns.json`, cover it. `dotnet test`
filtered to BrainCell: 781 passed, 0 failed.

## What we learned

The gateway rejects a directive that omits `max_turns` until it is updated, so the order of
deploy matters: deploy the gateway change (tamma-brain #45) before this Brain change. The
Desktop companion is tamma-desktop #860.

## Keep doing

Put the deploy order in the PR description when a wire field becomes optional or required.
