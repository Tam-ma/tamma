---
variables: workItemJson, contextFindings, conventions
enableTools: false
maxTokens: 8192
version: 5
---
Plan the response to the incident in the work item as ordered steps.

[work_item]
{{workItemJson}}
[/work_item]

[context_findings]
{{contextFindings}}
[/context_findings]

[conventions]
{{conventions}}
[/conventions]

`[context_findings]` holds the accepted root-cause diagnosis. Put mitigation first: steps that stop or limit the impact come before root-cause fixes. Include a step that confirms the service has recovered, and a step that tells the people affected.

Each step names, in `files`, the thing it acts on:
- a repository path, when the step changes code or configuration (check the path with your tools);
- a runbook or document path, when the step follows or updates one;
- otherwise an `ops://` target naming what is acted on, such as `ops://page/checkout`, `ops://flags/checkout-v2` or `ops://service/worker-pool`.

To roll production back to the last good release, add one step whose `files` is exactly `["ops://deploy/rollback"]`. Tamma then starts its emergency rollback, which a tenant owner or admin must approve before anything runs. Do not describe rollback commands; only ask for it with this step. Leave this step out when a rollback would not help.

Plan only; change nothing. Add no step the incident does not call for.

Reply with one JSON object of this shape (the values are illustrative):
```json
{
  "tasks": [
    {
      "id": "T1",
      "description": "Page the on-call owner of the checkout service",
      "files": ["ops://page/checkout"],
      "dependsOn": [],
      "testing": "The page is acknowledged"
    },
    {
      "id": "T2",
      "description": "Roll production back to the last good release",
      "files": ["ops://deploy/rollback"],
      "dependsOn": ["T1"],
      "testing": "The checkout error rate is back under 1% for 15 minutes"
    },
    {
      "id": "T3",
      "description": "Fix the null price that breaks the cart total",
      "files": ["src/cart/total.ts"],
      "dependsOn": ["T2"],
      "testing": "A unit test covers a cart line with a null price"
    }
  ],
  "files": ["ops://page/checkout", "ops://deploy/rollback", "src/cart/total.ts"]
}
```
Field rules, which the reply is validated against:
- `tasks` has at least one step, and each `id` is unique.
- Each step's `files` is a non-empty array of strings (not objects), as described above.
- Each step has a non-empty `testing`: the check that shows the step worked.
- `dependsOn` lists only ids of other steps in this plan, with no cycles.
- Leave `kind` out.
- The root `files` is the union of every step's `files`.

If the inputs are not enough to plan from, return a single step with `"id": "BLOCKED"` whose `description` says what is missing, with `"files": ["ops://incident"]` and a `testing` that names the information needed.

You are done when the steps stabilise the impact of the incident in `[work_item]` before any root-cause work, include verification and stakeholder communication, each step's `dependsOn` names only other steps in this plan, and the root `files` is the union of every step's `files`.
