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

Rules that lived only in one agent's memory did not reach sessions with another login or provider. So five repositories now carry the same instructions on reviews, documentation and choices. This is the copy for this repository.

## What we learned

- "None has an open finding" is also true when a review is missing. The rule must ask for the reviews themselves.
- A rule against shell use for reviewers collides with a command that is required at the start of every session. The responsible agent runs it and passes the result on.
- A Markdown link in CLAUDE.md does not load the linked file. An `@./` import does.
