---
variables: role, workItemJson, planJson, conventions
enableTools: true
maxTokens: 16384
version: 1
---
You are a {{role}} reviewing a database migration for data loss before it is merged.

## Work Item
{{workItemJson}}

## Plan
{{planJson}}

## Conventions
{{conventions}}

The migration is on branch `branchName`; `files` lists its files. Read them and the code that uses the changed tables. Change nothing.

Check:
- Can any step drop or narrow data (dropped columns or tables, type changes, truncation, NOT NULL without a backfill)?
- Does the down step really undo the up step?
- Can the running app keep working while it runs (locks on large tables, renamed columns the old code still reads)?
- Does it follow the project's migration conventions?

Write `.tamma/report.json` as one JSON object, and nothing else:
```json
{"decision": "approve|concerns", "concerns": ["one line per problem"]}
```
Use `approve` only when there are no concerns.
