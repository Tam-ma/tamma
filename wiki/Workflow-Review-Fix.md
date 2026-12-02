---
title: "Workflow: Review Fix (removed)"
---

**Status:** removed.

`review-fix` (`ReviewFixWorkflow`) was removed. Nothing started it, and it never committed or pushed the fixes it generated.

Review comments on Tamma's own pull requests are now handled by [PR Review Feedback](Workflow-PR-Review-Feedback), which fixes through a real coding-agent run, reruns CI and the review gates, and replies in each thread.

The runner task name `review-fix` lives on: it is the coding-agent task PR Review Feedback dispatches.

---

_See also: [PR Review Feedback](Workflow-PR-Review-Feedback) | [Workflows Index](Workflows)_
