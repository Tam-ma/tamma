---
variables: workItemJson, findings, audience
enableTools: false
maxTokens: 4096
version: 4
---
Write a blameless postmortem for the incident below.

[work_item]
{{workItemJson}}
[/work_item]

[findings]
{{findings}}
[/findings]

[audience]
{{audience}}
[/audience]

`[findings]` holds the accepted root-cause diagnosis, the accepted response plan, and what happened to the rollback. Describe what happened in the system and the process, not who was at fault. State only what the inputs support; where they do not say, write that it is not known instead of guessing.

The `body` is markdown. This section layout is the convention; it is not validated:
- `## Summary`: what happened and the impact, in two or three sentences.
- `## Timeline`: the events the inputs give, in order.
- `## Root cause`: from the accepted diagnosis.
- `## Response`: what was done, including the rollback and its result.
- `## Action items`: one checkbox per follow-up, with an owner when the inputs name one.

Reply with one JSON object of this shape (the values are illustrative):
```json
{
  "kind": "postmortem",
  "audience": "engineering",
  "title": "Postmortem: checkout errors after the 2026-12-01 release",
  "body": "## Summary\nFor 40 minutes after the release, 12% of checkouts failed with a server error.\n\n## Timeline\n- 14:02 release deployed\n- 14:09 error-rate alert\n- 14:31 production rolled back\n\n## Root cause\nA cart line with no price made the total calculation throw.\n\n## Response\nThe on-call engineer was paged and production was rolled back after approval.\n\n## Action items\n- [ ] Handle a missing price in the cart total (checkout team)\n- [ ] Add a test for a cart line with no price"
}
```
Field rules, which the reply is validated against:
- `kind` is `postmortem`.
- `audience` is one of `engineering`, `developer`, `user`, `ops`, `stakeholder`, `team`, in lowercase. Use the value in `[audience]`; when it is empty, use `engineering`.
- `title` is not empty and names the incident.
- `body` is not empty.

You are done when `body` gives the impact and timeline, and every root cause and follow-up in `[findings]` appears under Root cause or Action items.
