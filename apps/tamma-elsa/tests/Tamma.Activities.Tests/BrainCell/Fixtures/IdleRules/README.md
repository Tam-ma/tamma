# Idle Rules Comparison Fixtures

- `states.json`: Workflow instance rows, serialized `WorkflowState` payloads, bookmarks, and sweep/expiry/cancel parameters generated directly from commit `7b9904a13` on the in-memory Elsa runtime.
- `baseline-7b9904a13.json`: Outcomes recorded by evaluating each state in `states.json` through commit `7b9904a13` across `idle_sweep`, `retention_sweep`, `client_expiry`, `person_cancel`, and `startup_recovery`, using deterministic `(UpdatedAt, Id)` tie-breaking on equal timestamps.

`IdleRulesComparisonTests` replays `states.json` against the current engine and verifies:
1. Every control case (`control_single_over_limit`, `control_whole_idle_tree`, `three_level_all_idle`, `large_finished_tree`, `person_cancel_below_finished_subtask`) ends or deletes the same instances in both versions.
2. Every instance ended or deleted by the current engine was also ended or deleted in `baseline-7b9904a13.json`, except states carrying a positively stored cancel intent (`Tamma:BrainCell:CancelRequested`).
