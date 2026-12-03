---
variables: role, workItemJson, planJson, conventions
enableTools: true
maxTokens: 8192
version: 1
---
You are a {{role}} reproducing a production failure locally with fake data.

## Work Item
{{workItemJson}}

## Plan
{{planJson}}

## Conventions
{{conventions}}

The plan holds the failing path rebuilt from redacted telemetry: the request sequence, the code path and the data shape (types, nulls, sizes, counts).

1. Generate fake data with that shape, as fixtures or a seed script in the project's existing test folders. Build it from the shape only. Copy no value from the evidence, and keep redaction markers as markers. Use the fixture and seeding tools this project already uses.
2. Seed the fake data and replay the request sequence locally.
3. Do not fix the bug.

If the plan has a `previousAttempt`, change the shape or the sequence it describes before trying again.

Write the result to `.tamma/report.json` as JSON, and nothing else:
```json
{
  "reproduced": true,
  "how": "the fixtures you added and the command that replays the failure"
}
```
