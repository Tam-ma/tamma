# Action Catalog & Autonomy

How Tamma decides — for every consequential thing it can do — whether to do it on its own or stop and ask a person.

> Figures on this page were derived from the code on `main` (catalog totals, dial rows, enforced-route counts). They are pinned by tests, so if the code changes and this page is not updated, those tests go red first.

## The idea in one paragraph

Every action Tamma can take is written down in a **catalog**, and every catalogued action carries a **level** from 1 to 100 — roughly "how consequential is this?". Separately there is a single **autonomy dial**, also 1–100. The rule is simply:

> **Tamma acts on its own when the action's level is at or below the dial. Otherwise it stops and asks a human.**

Turn the dial down and more things need approval. Turn it up and Tamma acts more independently. One number, one comparison.

## What is in the catalog

**320 catalogued members** across six planes:

| Plane | What it covers |
|---|---|
| `agent-action:*` | The 110 things an agent role can be asked to do (write a design, triage an issue, …) |
| `document-type:*` | The 17 typed documents the system produces |
| `tool:*` | The 17 tools an agent can call in its tool loop (`git_operations` counts twice: read and write) |
| `effect:*` | The **131** consequential side effects — merge a PR, deploy, send mail, read a secret, and the runner agent's web reads, subagents, plan lists, plan-mode switches, skills, writes to an agent's permissions, questions to the person, and the [shell reader](Shell-Reader)'s gradings of a shell command (`shell.run`, `shell.invalid`, `shell.oversize`, `fs.read.outside`) |
| `automation:*` | The 38 background workers |
| `platform-task:*` | The 11 platform task kinds |

Of these, **233 are "dial rows"** — rows the dial actually governs. The rest are *machinery*: internal plumbing that is off the dial entirely (see below).

The catalog is not documentation that drifts. It is enforced: startup refuses to boot if a catalogued member has no descriptor, and test sweeps walk the **running** application to check that what the catalog claims matches the routes that actually exist.

## The dial

| | Value |
|---|---|
| Minimum | 1 |
| Maximum | 100 |
| **Shipped default** | **70** |
| `AlwaysHuman` | 101 — above the maximum, so it can never be satisfied at any dial position |

Levels are assigned in **zones** at 5-point steps, so related actions cluster. Roughly:

| Level | Examples |
|---|---|
| 20–30 | Call a model, trigger CI, run a task |
| 35–40 | Open/close/comment on a PR, update an issue, post a review comment |
| 50–65 | Bypass required checks; merge to `dev` (55), `qa` (60), `main` (65) |
| 70–90 | Deploy to environments: dev (70), qa (75, reserved: no pipeline stage), staging (85), prod (90); read a secret value (90) |

At the shipped dial of **70**, everything at or below 70 is automated and everything above needs a person. That is why a production deploy (90) stops for approval while opening a PR (35) does not.

The dial is the tenant's own setting (its base acceptance rules); 70 is the shipped value until a tenant changes it. An agent's tool calls are decided under that setting too: the server's tool loop reads the tenant's dial once per loop, at its first tool call, and the runner's asks over the [live channel](Runner-Channel) read it for each ask (port of Tamma Desktop #595, where some turns ran under a dial nobody set). Before this, tool calls were always decided at 70, whatever the tenant had set. If the tenant's dial cannot be read, no tool call runs: each is refused with that reason, and no grant, remembered answer or ask stands in for the dial (`decidedBy: failed` in the turn's decision timings).

### A consequence worth knowing

Most catalogued actions sit **below** 70. The dial's expressive range is therefore mostly *downward* — lowering it is how you tighten the system. The dashboard slider currently has a floor of 70, so the lower range is not yet reachable from the UI. That is a deliberate, recorded decision rather than an oversight, and it is expected to change.

## Machinery is off the dial

Not everything Tamma does is a judgement call. Sweepers, outbox drains, event appends and similar plumbing are marked **machinery** and never consult the dial. Gating them would mean a control-plane hiccup could stop the platform's own housekeeping — which is not a safety property, just an outage.

This is why the catalog is bigger than the set of dial rows: 320 members, 233 of them governed.

## Who is asking? (caller kinds)

The dial governs **the LLM**, not everyone. When a request arrives, Tamma grades the caller:

| Caller | Treatment |
|---|---|
| Authenticated human | Not gated — a person is already deciding |
| Machinery | Off the dial |
| Anonymous / service credential | **Treated as the LLM** — fail-closed |

The fail-closed default matters: an unauthenticated or service-token call is assumed to be the model, so a missing credential can never accidentally buy a caller *more* freedom than it should have.

## Enforcement is opt-in, per route, and written down

Binding a route to a catalogued action and *enforcing* that binding are two separate lines of code:

```csharp
.Governs(new ActionKey(ActionNamespace.Effect, ExternalEffect.GitPullRequestClose.ToWire()))
.EnforcesGovernance();
```

The first line says what the route does — that feeds the admin view and the drift sweeps. The second turns on blocking. They are separate on purpose: switching a route to "can hard-refuse" is a behaviour change and must be a reviewed line, never something inherited from a helper.

**30 routes currently enforce.** The set is pinned exactly, in *both* directions — adding an opt-in fails the build, and so does silently removing one (which would ungovern a route while every binding test stayed green).

### The ratchet

Routes that mutate something but carry no catalog member sit on a **shrink-only baseline**: currently **208**, out of an in-scope surface of **245**. The count may only go down. A new ungoverned route is not a reason to raise the number — it is the signal the ratchet exists to produce.

## What a refusal looks like

When the gate declines, the caller gets **409 Conflict**, not 403:

```json
{
  "code": "ACTION.GATE.REQUIRES_HUMAN",
  "action": "effect:deploy.prod",
  "effectiveMinAutonomy": 90,
  "autonomyLevel": 70,
  "authorizationId": "…"
}
```

403 would be wrong — the *caller* is authorized. The **system** is not yet permitted to act by itself. And it is never 202, because 202 already means success to the engine, which would then carry on as though the effect had happened.

The `authorizationId` names a real pending row a human can act on, so a refusal is always actionable rather than a dead end.

## Approvals: single-use vs standing

An approval can be scoped two ways:

- **single-use** — consumed by one action, then spent.
- **correlation-standing** — covers a whole run. Granted once, it applies to every subsequent step of that same run and is never consumed.

Standing grants exist because an agent run can hit the same gated action repeatedly; asking a person once per run is reasonable, asking twenty times is not. Standing grants are scoped to one correlation — they never leak across runs.

## What an approval request records

When the tool loop refuses a call, the pending authorization says what was asked and why, in one line a person can act on:

```
below-min-autonomy: developer asked to run shell_execute at turn 3; tool:shell_execute needs 85, the dial is 70. Command: PGPASSWORD=*** psql -c 'select 1'
```

- **The command** is shown with secrets hidden by their shape. That covers user:password flags (`-u`), `-p` values, any `--…password/secret/token/key…` flag, secret-named variables and keys (`PGPASSWORD=`, `_authToken x`), credential headers (`Authorization`, `Cookie`, `X-…-Token`), URL credentials, values piped into `sudo -S` or `--password-stdin`, heredoc bodies, private keys and known token shapes. The shapes are broad on purpose: hiding too much is safe. A command over 8,000 characters is not shown at all. A web read shows its URL (credentials in it hidden) or query, a skill its name, a subagent its type. A tool with none of these shows only its name, never its arguments.
- **`autonomyLevelAtRequest`** is the dial when the call was asked, not the level the action needs.
- **`ACTION.GATE.APPROVAL_REQUESTED`** records the ask: the tool, the shown command, the turn, the role, the dial, the level needed and the gate's reason, tagged with the authorization id. It is written once per pending authorization in a run; later denied calls in the same run join the same row. If the ledger cannot open the row, the event is still written, without an authorization id.
- **`ACTION.GATE.AUTHORIZATION_DECIDED`** records each answer, granted or denied, with the same authorization id, who answered, the person's own reason and `delayMs` (request to answer). Deciding with a reason replaces the row's reason, so the ask's text lives on the requested event. `ACTION.GATE.AUTHORIZATION_DENIED` is still written for denials.

## Who answers a tool-loop ask

Every tool the agent calls must map to a catalog action. A tool name with no action is never allowed: the gate refuses it at every dial, as if its level were 101, and a person decides (`unknown-tool`). Tamma refuses to boot if a registered tool has no catalog entry, so only a name nothing registered can reach this.

Who answers is decided by rules, with no model call. Today every refused tool call goes to a person:

| Rule | When |
|---|---|
| `above_dial` | the action's level is above the dial |
| `always_ask` | the action always needs a person (level 101) |
| `unknown_tool` | the tool maps to no catalog action |
| `policy_unavailable` | the autonomy policy could not be read (fail-closed) |

The rule is on `ACTION.GATE.APPROVAL_REQUESTED` as `routing` (`to`, `rule`, `decidedBy: rules`). Tamma Desktop also lets its Orchestrator answer asks below the dial that a step's own limits blocked (for example a read-only step writing files). SaaS has no such limit yet, so the Orchestrator Agent answers none of these asks.

## Remembered answers

A person deciding a tool-loop ask can answer **always allow** or **always refuse** (`POST /api/actions/authorizations/{id}/decide` with `"remember": true`). The next time the same shape of request comes up for the same team, it is answered without asking. The response says `rememberError` when the ask cannot be remembered; the decision still stands.

- **Only above-the-dial asks.** Memory is read only for rule `above_dial`. Always-ask actions, unknown tools, an unreadable policy and a break-glass decision always ask, and a tenant's own policy rows still apply first (managed rules win). A run with no tenant never uses memory.
- **Only listed commands.** A shell command can be remembered only when every piped part is a listed read-only program (`ls`, `cat`, `grep`, `rg`, `find`, `head`, `tail`, `wc`, `jq`, `git status/log/diff/show/blame`, listing-only `git branch`/`git tag`, …) or a test or build command (`npm test`, `npm run <script>`, `dotnet test/build`, `cargo test`, `go test`, `pytest`, `make <target>`). Anything else always asks: other programs, a program named by a path, an option that writes or runs a command (`find -exec`, `sort -o`, `rg --pre`, `git log --output`), an option before a subcommand (`git -C x`), an argument outside the workspace (absolute, `~`, `..`, hidden files such as `.env`), environment-variable prefixes and anything beyond simple pipes (`; && > $ \``).
- **The shape.** It is the action, the tool and, for each piped part, the program, subcommand, option names, argument count and any script or target name. `npm test | tail -n 20` and `npm test | tail -n 5` share a shape; `tail -c 20`, another argument count or `npm run deploy` instead of `npm run build` does not. The person sees the shape, for example `npm test · tail -n <1 arg>`.
- **Never remembered tools:** tools that write (`file_write`, `git_operations`, whose reads can also write, `workflow_control`) and effects (secret reads, MCP tools).
- **One shape per ask.** The shape is taken from the first call that raised the ask; if that call cannot be remembered, later calls joining the same ask cannot make it rememberable.
- **Listing and removing:** `GET /api/actions/approval-memory` lists the team's active answers for a tenant owner or admin (other members get an empty list); `DELETE /api/actions/approval-memory/{id}` (tenant owner or admin) stops one from answering. Rows are kept (removed, replaced, by whom, when).
- **Events:** `ACTION.GATE.ANSWERED_FROM_MEMORY` when memory answers a call (written on the non-swallowing path when it allows one), `APPROVAL.MEMORY.REMEMBERED` (non-swallowing for an allow, with the id of any answer it replaced; if it cannot be written the answer is taken back) and `APPROVAL.MEMORY.REMOVED`.

## A known action is answered at once

Owner rule (2026-12-06): once a tool call's action is known, the tool loop answers it with no model call and without waiting on a write. Who answers:
- `rules`: the dial is at or above the action's level;
- `grant`: a person's earlier grant covers the run;
- `memory`: a remembered answer for that request shape.

The answer comes first. Its record (`ACTION.GATE.AUTHORIZED`, `ACTION.GATE.ANSWERED_FROM_MEMORY`) is written after the tools ran, and the turn waits for it before it ends, so a record is never lost: an allow whose record cannot be written still fails the run.

If the loop fails or is cancelled mid-turn, the records it started are still awaited before the run ends. Because a record is written after the call, its row can be later than the call's `TOOL.*` rows.

Each model turn with gated calls and a known tenant writes one `ACTION.GATE.DECISIONS_TIMED` row. It lists every call's `decidedBy` and `decisionMs`, plus the turn's `slowestMs`. `decidedBy` is one of:
- `rules`;
- `break_glass`: allowed on shipped defaults;
- `grant`;
- `memory`;
- `asked`: refused to the model and a person was asked;
- `refused`: refused with no ask. A person's own delay, from the ask to the answer, is `delayMs` on `ACTION.GATE.AUTHORIZATION_DECIDED`.

## Document acceptance is derived, not stored

Whether a produced document (a design, a threat model, a sprint plan) needs a **human** to accept it is *computed*, not saved:

> A document type requires human acceptance when the dial sits **below that document type's level**.

There is no stored "requires human" flag to be accidentally overwritten. Lower the dial and more document types require a person; raise it and fewer do. This is worth stating plainly because the older, stored-flag design is still described in some places.

## Where to look in the code

| Concern | Location |
|---|---|
| The catalog and its descriptors | `Tamma.Core/Actions/ActionCatalog.Descriptors.cs` |
| Effect vocabulary | `Tamma.Core/Actions/ExternalEffect.cs` |
| Dial constants | `Tamma.Core/Documents/Policy/AutonomyDial.cs` |
| Document acceptance floors | `Tamma.Core/Documents/Policy/AcceptanceFloors.cs` |
| Route enforcement filter | `Tamma.Api/Infrastructure` (`AutonomyGateEndpointFilter`) |
| Route bindings | `Tamma.Api/Program.cs` (`.Governs` / `.EnforcesGovernance`) |

## Related

- [Security](/security/) — authentication, credentials, secret handling
- [Multi-Git-Platform](/multi-git-platform/) — which git platforms support which operations
- [Event Schema and Catalog](/event-schema-and-catalog/) — the audit trail every gated action writes
