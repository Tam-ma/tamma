---
schema: 1
kind: pr
pr: 945
title: Three reviews for every change, and who writes documentation
date: 2026-12-28
session: 6f3ea86b-5ac1-4968-b1e8-358242de3aea
agent: claude-code
---

## What happened

AGENTS.md got a new section called Reviews, documentation and choices. CLAUDE.md now points to that section. The change is text only.

## What we learned

- OpenCode 2.6.7 allows reading outside its folder unless a rule for `external_directory` denies it.
- `opencode run` uses a background server unless `--standalone` is given.
- With a rule that denies everything and then allows only read, grep and glob, GLM 5.4 and Kimi K3.1 Pro had no shell, write or web tool, and reading outside the folder was refused. This was tested.

## Keep doing

Test the limits with a probe before the first real run.
