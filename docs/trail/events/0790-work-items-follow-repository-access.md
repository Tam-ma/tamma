---
schema: 1
kind: pr
pr: 790
title: Show and change work items only for people who can read their repository
date: 2026-12-21
session: a09c577e-d7d9-47ce-bfcc-48ce0c136780
agent: claude-code
---

## What happened

The tracker had a per-person rule for work items, but it never told the access check which
repository an item belongs to. The check treats a task without one as open, so every member saw
every item. Items now follow the repository their project is linked to, in every read, write and
count (`WorkItemVisibility`).

## What we learned

- A rule tested only with a made-up resolver proves nothing about production. The fake hid items;
  the real one hid none. Test access with the real resolver and made-up people.
- The access check answers "open" for a repository its cached copy does not hold, and that copy can
  be a minute old. Reading a fresh catalogue next to it does not help, because the two can disagree.
  Decide on one copy, and refresh it when the repository is missing.
- "No person id" is not "the engine". Name the engine by its service key, and resolve who is asking
  in one place; review found one route that still did it by itself.
- Filter inside the query, not after it. Dropping rows afterwards leaves totals, child counts and
  page cursors that give the hidden rows away.
- Error texts leak too: a blocked delete or kind change listed the keys and titles in the way.

## Keep doing

Compare the answer for a hidden item with the answer for a missing one word for word, also with an
outdated version header.

## Open

A visible item still carries the id of a hidden parent.
