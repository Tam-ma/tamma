---
schema: 1
kind: pr
pr: 924
title: One guide for building and documenting flows
date: 2026-12-26
session: f45d14aa-97ff-4f52-ae36-c0b4ecd14c3c
agent: claude-code
---

## What happened

The rules for flows were spread over chats and one page. They are now in `docs/guides/flows.md`: how detailed a flow
must be, how to split it, how to draw it and what to check. The agent instructions point to it.

## What we learned

- A map of 49 steps with every sub-flow in it was unreadable, also with well-routed lines. The same flow with one level per
  map has 7 boxes on its main map, and no step was removed.
- A page listed every flow stored in the same file, so it showed one that this flow never calls. Work the list out from the calls.
- The old viewer computed routes around the boxes and then drew its own lines through them.

## Keep doing

- Make the page from the flow's file, and check that every step is on exactly one map.

## Open

- The shared viewer does not yet have one level per map and routed lines.
