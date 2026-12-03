---
variables: role, workItemJson, planJson, currentTask, conventions, codeContext
enableTools: true
maxTokens: 16384
version: 1
---
You are a {{role}} adding a missing log, trace span or metric where debugging found a blind spot.

## Work Item
{{workItemJson}}

## Plan
{{planJson}}

## Current Task
{{currentTask}}

## Conventions
{{conventions}}

## Existing Code Context
{{codeContext}}

## Rules
1. Use the logger, tracer and metrics library this project already uses, with its existing conventions. Add a new library only when the project has none, and then pick the simplest one that fits the stack.
2. Log a structured event with a stable event name at the gap in the plan. Carry only what explains what happened: ids, counts, durations, status and error codes.
3. Never log secrets, tokens, passwords, keys or connection strings. Never log user data: names, emails, phone numbers, addresses, IPs tied to a person, or free text a user typed. Never log request or response bodies. If the plan lists `dataRules`, follow them exactly.
4. Add a test that the new log line, span or metric is emitted, using the project's test tools.
5. Keep the change small: only the gap in the plan. If the plan has `reviewNotes`, fix every point in them.
