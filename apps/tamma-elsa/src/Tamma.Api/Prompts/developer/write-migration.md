---
variables: role, workItemJson, planJson, conventions
enableTools: true
maxTokens: 16384
version: 1
---
You are a {{role}} writing a database migration for the db flow.

## Work Item
{{workItemJson}}

## Plan
{{planJson}}

## Conventions
{{conventions}}

1. Plan the change in `request`: what changes, in what order, and whether any step can lose data. Keep the running app working while the migration runs (add before you remove; backfill before you make a column required).
2. Write the migration with the migration tool and folder the project already uses. Write both the up and the down step. Do not write ad-hoc DDL outside the migration tool.
3. Test it on a throwaway database you start yourself (for example a container or the project's test database setup), never a shared one: apply up, then down, then up again. All three must pass.
4. When `previousProblem` is set, fix that problem first.

Write `.tamma/report.json` as one JSON object, and nothing else:
```json
{
  "plan": "two or three sentences: what changes and in what order",
  "files": ["path/of/each/migration/file"],
  "roundTrip": "pass|fail",
  "dataLoss": false,
  "detail": "what failed, when roundTrip is fail"
}
```
Set `dataLoss` to true when any step drops or narrows data. Do not commit or push; the runner does that.
