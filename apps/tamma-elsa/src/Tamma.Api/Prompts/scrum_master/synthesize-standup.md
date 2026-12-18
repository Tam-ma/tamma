---
variables: eventWindowJson, sprintPlanJson, previousDigest, repairNotes
enableTools: false
maxTokens: 4096
version: 4
---
Write a standup digest from the team's recorded events for the last working day: what moved, what is blocked, and what is at risk.

[events]
{{eventWindowJson}}
[/events]

[sprint_plan]
{{sprintPlanJson}}
[/sprint_plan]

[previous_digest]
{{previousDigest}}
[/previous_digest]

[validation_feedback]
{{repairNotes}}
[/validation_feedback]

Report only what the events show. Each event in `[events]` has an `eventId`. `[sprint_plan]`, `[previous_digest]` and `[validation_feedback]` may be empty; when `[validation_feedback]` is not empty, it lists what was wrong with your last reply: fix each point. Use `[sprint_plan]` and `[previous_digest]`, when present, to say what a movement means for the sprint and what changed since the last digest. Order the findings by how soon the team has to act, blockers first.

Reply with one JSON object of this shape (the values are illustrative):
```json
{
  "topic": "standup digest for the reported window",
  "summary": "one paragraph: what moved, what is blocked, what is at risk",
  "findings": [
    {
      "title": "short headline, for example: Issue #42 blocked on a failing check",
      "summary": "what happened and what it means for the sprint",
      "relevance": 0.9,
      "confidence": 0.85,
      "citations": ["the eventId of each event this is based on, for example 0193b7c2-…"],
      "blocker": { "owningRole": "developer", "issueId": "acme/shop#42" }
    }
  ],
  "overallConfidence": 0.85
}
```
Field rules, which the reply is validated against:
- `summary` is not empty, and `findings` has at least one entry.
- Every finding cites, in `citations`, the `eventId` of at least one event in `[events]`. A finding that cites no event from `[events]` is rejected. You may also cite issues or pull requests.
- `blocker` is only for a finding that blocks work; leave it out otherwise. `owningRole` is the role that must act to unblock it, one of: developer, senior_developer, tester, security, devops, architect, product_owner, tech_writer, scrum_master, project_manager, ux_designer. `issueId` is the blocked issue, when the events name one.
- `relevance`, `confidence` and `overallConfidence` are each from 0 to 1.

You are done when every blocker and every status change in `[events]` is in `findings`, blockers first, each citing the events it rests on.
