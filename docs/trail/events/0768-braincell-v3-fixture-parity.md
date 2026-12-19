---
schema: 1
kind: pr
pr: 768
title: BrainCell protocol v3 wire fixtures round-trip identically in C# and Rust (D14-1)
date: 2026-12-19
session: 4ce425d9-72e4-4f56-9ab8-ff2e385e81d5
agent: claude-code
---

## What happened
Copied Desktop's `protocol_v3` fixture set (Tam-ma/tamma-desktop#912) byte for byte and added
`BrainCellV3FixtureParityTests`. 13 shared bodies must parse and serialize back to the same JSON,
12 invalid bodies must be refused (`autonomy_dial` 101 and 255 are refused, not clamped), and
gateway-only bodies are listed by name. A fixture that is in neither list fails the test. The PR
was stacked on #763, and once #763 merged, updating from main left only its own 33 files.

## What we learned
Elsa and the gateway always write `documents: []` on a receipt, and Desktop omits the field, so
parity treats an empty `documents` as absent. Without that, every receipt fixture differs.
The local run needs only the .NET 9 SDK with `DOTNET_ROLL_FORWARD=Major` and
`-p:RollForward=LatestMajor`; `global.json` stays unchanged.

## Keep doing
Keep the completeness check: a new fixture must be classified as shared or gateway-only, so the two
repos cannot drift without a failing test.
