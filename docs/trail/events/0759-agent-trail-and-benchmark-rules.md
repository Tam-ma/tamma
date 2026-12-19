---
schema: 1
kind: pr
pr: 759
title: Add the agent trail and record the benchmark rules for every agent
date: 2026-12-16
session: 24acbbd0-190c-40bb-905c-6ab56d6562be
agent: claude-code
---

## What happened

Set up the agent trail in this repository: `.trail.toml` (with `missing_after` set to the latest
PR number at the time, so older PRs are never listed as missing an event), `docs/trail/`, the
Codex hooks in `.codex/hooks.json`, the trail block in `AGENTS.md` (read by Codex,
Gemini/Antigravity, OpenCode and z.ai) and a pointer in `CLAUDE.md` for Claude Code. It also
added the decision event `d20261216-benchmark-rules`, the same event that goes into
tamma-desktop and test-platform (test-platform PR #49). The PR's check was `trail check`: ok.

The reason for the decision event is in that event: the benchmark rules were kept in one
agent's private memory under one login, and sessions on other logins and other providers lost
them.

## What we learned

- After the merge there was no `pr: 759` event: the work was recorded only in the day-named
  decision event. A PR whose work a day-named event covers still needs its own `NNNN-slug.md`
  event, and on a squash-merging repository the merged-PR list has to be checked by hand.
- This PR changed more than the trail paths (`.codex/hooks.json`, `AGENTS.md`, `CLAUDE.md`,
  `.trail.toml`), so it is not a trail-only PR under the `[trail_only]` rule of an empty `paths`
  list, which covers only the events, snapshots, current and legacy paths.
