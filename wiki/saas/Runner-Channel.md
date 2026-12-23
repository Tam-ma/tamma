# Runner channel

The live connection between a run in a tenant's GitHub Actions and the tenant's Orchestrator on Tamma's server (runner 1.19.0+). The agent runs as a process in the customer's Actions job; the Orchestrator runs on the server. They talk over one WebSocket per run, opened from the job (outbound only).

This page covers the channel and what travels over it: the runner's `run.progress` (`started`, `finished`) and, from runner 1.20.0, the agent's tool approvals; from runner 1.22.0, the agent's question to a person (below). From runner 1.23.0 a shell call's approval also carries where it runs, and the [shell reader](Shell-Reader) (Desktop's, once pinned) reads the command.

## Turning it on

The channel is on when the API has `RunnerChannel:PublicUrl` set (in Docker: `TAMMA_RUNNER_CHANNEL_URL`, e.g. `https://api.tamma.dev`). Production sets it: the deploy's `scripts/deploy/render-prod-env.sh` writes `TAMMA_RUNNER_CHANNEL_URL=https://api.tamma.dev`, and `ci/check-deploy-env.sh` fails CI if it stops writing that value exactly once or no compose file reads it (a fix that is off in production is not released). After each deploy, `docker/post-deploy-tests.sh` checks that a plain GET of `/api/runner/channel` gets 400 (on and routed), not 503 (off) or 404. Tamma then adds `channel: {url, tenantId, audience}` to each dispatched run's `agent_config_json`. None of it is secret: public repositories show a run's inputs. Without the setting nothing changes: runs carry no channel and the runner skips it.

A deploy restarts the API, so a run's tool calls during the restart get no answer and are refused (fail closed); the channel reconnects with the run token once the API is back.

Settings (`RunnerChannel:*`): `PublicUrl`, `Audience` (default `tamma-runner-channel`), `TokenLifetime` (default 6 h), `AuthTimeout` (10 s), `MaxMessageBytes` (256 KB), `TokenKey` (base64, 32 bytes; when unset the key is derived from `Cranl:EncryptionKey`; with neither, a random key that does not survive a restart).

## How a run proves who it is

1. The runner workflow has a small first job, `tamma-channel`. It is the only job allowed to request a GitHub OIDC token (`id-token: write`). It runs no repository code: it fetches only `tamma-channel.sh` from the dispatched commit and checks its pinned hash.
2. It requests the job's OIDC token for the channel's audience and sends it, with the tenant and session ids, to `POST /api/runner/channel/session` (`RunnerChannelEndpoints.OpenSession`, effect `runner.channel.open`, machinery).
3. `RunnerChannelSessionService` checks the token against GitHub's signing keys (issuer `https://token.actions.githubusercontent.com`, the channel's audience, expiry; the keys are read again once when a token names a key Tamma has not seen, so GitHub rotating its keys does not refuse runners), then that a run for that session is pending in that tenant (`agent_run_waits`), and that the token's repository, workflow and event match it: `workflow_ref` must be exactly `<repo>/.github/workflows/<the dispatched file>@<the dispatched branch>` and `ref` the dispatched branch (a copy of the workflow edited on another branch is refused), and the event `workflow_dispatch`. That dispatch binds to that Actions run; a re-dispatched session binds afresh. A refusal has a code: `channel_disabled`, `bad_request`, `invalid_identity`, `unknown_session` (retried: Tamma records the run just after dispatching it), `repository_mismatch`, `workflow_mismatch`, `event_mismatch`, `run_mismatch`.
4. The answer is a ticket: the session (tenant, session, repository, run) signed by the server (HMAC-SHA256), single use, good for `TicketLifetime` (15 min). Any API process accepts it, and it survives a restart. The job writes it to its output.
5. The agent's job gets the ticket in one step, `Open Tamma channel`, which starts the channel in the background. GitHub shows that step's inputs in the job log, so the ticket opens one socket and is worthless after. The socket's `welcome` carries a run token (same signature, good while the run is pending and at most `TokenLifetime`); the channel keeps it in memory to reconnect and it is never in a log. The agent and the branch's code never hold an OIDC token. `Close Tamma channel` closes the channel after the agent's report is handed to the delivery job and waits until it has ended (it is killed if it does not), before the exact-string check runs the branch's code.

## The socket

`GET /api/runner/channel` (WebSocket; 503 while the channel is off). The socket and the session route share their own rate limit, `RunnerChannel` (`RateLimits:RunnerChannel`, default 300 a minute per caller address), apart from the GitHub and Stripe webhooks' budget. The caller address is the forwarded client address only when `Tamma:TrustedProxies:Cidrs` trusts the proxy in front; otherwise every runner shares the proxy's budget. The first message must be `{"v":1,"id","type":"auth","data":{"ticket"}}` (or `{"token"}` with the run token, to reconnect) within 10 s; neither is ever in the URL. Then every message, either way, is `{"v":1,"id","type","replyTo","data"}`.

- Each message type has one handler (`IRunnerMessageHandler`); its answer names the message in `replyTo`. An unknown type gets `error` `unknown_type`; a malformed message gets `bad_message`. Messages are handled side by side (up to 16 per socket), each within `HandlerTimeout` (2 min), and a handler keeps going if the socket drops.
- Tamma keeps each session's last 256 answers. A runner that lost its socket resends an unanswered message with the same id and gets the same answer, or waits for it if it is still being decided: an ask is never decided twice. A failed answer (`handler_failed`) is not kept, so a resend tries again. A session's answers are dropped 7 h after its last message.
- A newer socket for the same session replaces the older one (close 4409, sent in the background so the new socket is not held up). A spent ticket, a token that is not valid, or a run whose result is in gets close 4401; so does no auth in time. The runner tries three times, then stops. A message over the size limit closes the socket (1009), the auth message included.
- The server can push a message to a connected run (`RunnerChannelSocketHost.PushAsync`); it is recorded like every other message.
- The API pings every 20 s. Nginx routes `/api/runner/channel` on `api.tamma.dev` with the WebSocket upgrade and a 6 h read timeout.

## The runner side

`tamma-channel.sh` (Node 22, embedded): `open`, `start`, `stop`, and `request TYPE JSON [TIMEOUT_MS]`, which prints one typed result: `ok` with the reply (exit 0), `unreachable` (exit 3: never reached the server, or the channel is off) or `timeout` (exit 4: sent, no answer). A caller that needs an answer fails closed on 3 and 4. The channel reconnects 1 s to 30 s apart and resends what is unanswered; a socket with no `welcome` within 15 s is dropped and tried again. Its folder (`$RUNNER_TEMP/tamma-channel`, mode 700) holds the local socket and a log of message types and ids only.

## Tool approvals (runner 1.20.0+; every tool an action from 1.21.0)

The agent in the job asks the tenant's Orchestrator before every tool call, as a server-side agent's tool loop does.

- **Runner.** When the run has a channel, `run-claude-code.sh` runs Claude Code with `--permission-mode default` and a `PreToolUse` hook on every tool (`tamma-channel.sh hook`) in place of `bypassPermissions`. The hook sends `tool.approval` `{tool, input}`, where `input` holds only the fields Tamma reads or shows (`command`, `subcommand`, `file_path`, `path`, `notebook_path`, and from 1.21.0 a web read's `url` or `query`, a skill's name and a subagent's type): file contents never leave the runner, and a field over 64 KB is refused on the runner (the channel also refuses to send any message over 200 KB, so the server never closes the socket over one). It waits up to `TAMMA_ASK_TIMEOUT_MS` (default 30 s). Only `allow` lets the call run. A `deny`, no answer, an unreachable or closed channel, an unreadable call or any failure of the hook (it exits 2, which blocks the call) refuses it with the reason; the agent goes on without it. Nothing falls back to `bypassPermissions`. The hook's timeout is 30 s past the wait, so Claude Code never kills it first and lets the call through; the run's settings set `disableAllHooks: false`, which outranks the repository's own `.claude` settings, and `TAMMA_CLAUDE_EXTRA_ARGS` cannot pass `--setting-sources`. Claude Code's tools map to Tamma actions, graded like Tamma Desktop's (runner 1.21.0+ for the second group):

  | Claude Code tool | Action | Level |
  |---|---|---|
  | `Read`, `LS`, `NotebookRead` | `tool:file_read` | 5 |
  | `Grep`, `Glob` | `tool:search_code` | 5 |
  | a read or search of secret material (`.env`, `.env.*` but not `.example`/`.sample`/`.template`, `.ssh`, `.aws`, `.npmrc`, private keys, anything under `/proc` or `/run/secrets`, …) | `effect:secret.read` | 90 |
  | `Write`, `Edit`, `MultiEdit`, `NotebookEdit` | `tool:file_write` | 25 |
  | a write to a secret file (anything on the shared secret list: `.env`, `.kube/config`, `.ssh/`, keys, …), named by the call's own path, a multi-path edit's paths or a patch's headers | refused outright (`secret-file`), 1.25.0+ | never runs: no dial, grant, remembered answer or person allows it |
  | a write to an agent's permissions or config (`.claude/`, `.codex/`, `.cursor/`, `.gemini/`, `.grok/`, `.opencode/`, `.mcp.json`, `opencode.json`, `.tamma/config.json`) | `effect:fs.write.agent-permissions` | 100 (Desktop: always a person) |
  | `Bash`, `BashOutput`, `KillShell`, `TaskOutput`, `TaskStop` | `tool:shell_execute` | 80 |
  | `TodoWrite`, `TaskCreate`, `TaskUpdate`, `TaskList`, `TaskGet`, `ToolSearch` | `effect:agent.analyze` | 5 (Desktop: 1) |
  | `WebSearch` | `effect:web.search` | 15 |
  | `WebFetch` | `effect:web.fetch` | 30 |
  | `Agent`, `Task` (a subagent; its own calls are each asked about) | `effect:agent.delegate` | 35 |
  | `EnterPlanMode`, `ExitPlanMode` | `effect:agent.mode.switch` | 100 (Desktop: always a person) |
  | `Skill`, `SlashCommand` (what the skill's file runs is never seen) | `effect:shell.opaque` | 100 (Desktop: always a person) |
  | `AskUserQuestion` (1.22.0+; not a tool approval: sent as `agent.question`, below) | `effect:agent.ask.person` | 100 (Desktop: always a person); the dial never answers it |

  The file rows are graded by the path the call names, at the gate, for the runner agent and the server's own tool loop alike (as Desktop's `fs.read.secrets` and `fs.write.agent_permissions`). A secret read is not a level-5 read that a level-30 web read could then send out, and a written hook, subagent, skill or test command (which run without a tool call Tamma sees) is not a level-25 file write. The rest of `.tamma/` stays a file write: the agent is told to write its reports there. `effect:fs.write.agent-permissions` is in the command-execution group, not code-write as on Desktop (my call): a group threshold sets every member, and code-write's members are file writes at 25.

  The secret-file row is one floor, port of tamma-desktop #1021: the gate refuses it before the catalog, the policy, break-glass or the dial are read, and no ask goes to a person. The runner checks the same list itself before it asks (`tamma-channel.sh hook`), with every link in the path resolved (a link to `.env`, a folder link into `.kube`, a dangling link) and `~` expanded; a run with no channel gets the same check as a `PreToolUse` hook on `Write`, `Edit`, `MultiEdit` and `NotebookEdit` (`tamma-channel.sh guard`), which refuses a secret file and leaves any other edit to the mode. The server's own `file_write` resolves links the same way when it writes, refuses a secret file, and refuses a link that lands outside the workspace. The runner's `secret-paths.v1.json` and Tamma.Core's are the same file (a Core test compares them).

  A review keeps its own `--disallowedTools`: every tool that writes, runs, fetches, starts a subagent, runs a skill or switches mode (`Bash`, `BashOutput`, `KillShell`, `TaskOutput`, `TaskStop`, `Edit`, `Write`, `MultiEdit`, `NotebookEdit`, `WebFetch`, `WebSearch`, `Task`, `Agent`, `Skill`, `SlashCommand`, `EnterPlanMode`, `ExitPlanMode`, and from 1.22.0 `AskUserQuestion`: a review never asks), so the hook never decides them for a review.

  Two SaaS rules make the differences from Desktop: nothing runs on its own at dial 1, and nothing is always a person, so dial 100 automates everything. From runner 1.22.0 no tool is turned off: the agent's question (`AskUserQuestion`) goes to the Orchestrator as `agent.question` (below). Any other tool is an unknown tool: refused, with no ask, since nothing a person allows could let it run. A channel that is not connected when the agent starts stops the run before the agent runs. A run without a channel keeps `bypassPermissions` (my call, so a server without `RunnerChannel:PublicUrl` behaves as before).
- **Orchestrator** (`RunnerToolApprovalHandler`), in the run's tenant:
  0. a policy row that turns the action off, or limits it to roles (this seam has no role, so any role limit refuses), refuses the call with no grant, memory or ask (`refused`), as on the HTTP seam;
  1. the tenant's own dial (its base acceptance rules, read for each ask) against the action's level from the policy snapshot, by rule: no model call and no database write before the answer (`decidedBy: rules`, or `break_glass` when the policy could not be read). Tool calls used to be decided at the shipped dial (70) whatever the tenant set; the runner's asks and the server's own tool loop now use the tenant's dial (the SaaS side of Tamma Desktop #595). A dial that cannot be read decides nothing automatically (`failed`);
  A shell call the [shell reader](Shell-Reader) could not read clearly (routing kind `unclear`), and that only its reading raised above the dial, first goes to the Orchestrator's model. The model names the call's actions, and the reader's engine decides by their levels (`llm_judged`; Desktop #587);
  2. above the dial: a grant that covers this run (the Tamma session is the correlation id, so one "this run may use the shell" covers every later call) (`grant`). Only a tool action (a file, search or shell call) gets a grant for the run; a person's yes for an effect (a web read, a subagent, a plan-mode switch, a skill) covers that one call, since each one has its own target;
  3. a person's remembered answer for the same request shape, per tenant (`memory`);
  4. otherwise the call is refused and one pending approval is minted for the run, however many calls join it (`asked`). It reaches a person through the Orchestrator's approval flow; once they allow it, the same call goes through. Only the Orchestrator involves a person.

  An unknown tool is refused with nothing to grant or remember. A failure refuses (`failed`).
- **Answer:** `decision {decision: allow|deny, decidedBy, reason?, authorizationId?}`.
- **Shown to the person:** what the call targets, with secrets hidden: a shell call's command, a web read's URL (credentials in it hidden) or query, a skill's name, a subagent's type.
- **Recorded:** the tool, the action, the decision, who decided, the dial and how long it took (`decisionMs`). Never the tool's input, which can hold secrets. A clear allow (`rules`, or a `grant` for the run) is sent before its `RUNNER.MESSAGE.RECEIVED` and its `AUTHORIZED` event are written, so it never waits on storage; consuming the grant stays before the answer. The stream still lists the message received before the reply sent. A resent message gets its answer first, and its `resent` event is written after. A refusal and an ask are recorded before they are sent; when that record fails, the refusal is sent all the same and its record waits. A remembered answer, a `break_glass` allow and a judged allow run only once their record is saved, and are refused (`error` `record_failed`, not kept) when it cannot be. When a tenant's record cannot be saved, nothing is allowed automatically for that tenant until its records are saved again: what the rules, a remembered answer, break glass or the judge would allow is asked of a person instead (one ask per action and run, rule `storage_trouble`). A person's grant still allows, and a refusal still refuses. When the ask cannot be saved either, the call is refused (`failed`, not kept, so a resend is decided again). Other tenants are not affected. The records that could not be saved, a clear allow's `AUTHORIZED` event and the reply's `RUNNER.MESSAGE.SENT` included, wait in order and are retried in the background every `RunnerChannel:RecordRetryInterval` (2 s). A handler's own record that fails 10 times is dropped and logged, and so is the oldest once 10,000 wait for one tenant. Each API process keeps its own list: a second one notices the outage at its own first failed record. The tenant recovers once nothing is left waiting. Meanwhile the API's `/health` reports `runner-approval-records` unhealthy while any tenant's records fail (no tenant or session in it), and healthy again once none does; `/health/ready` leaves it out, since the database is the cause, not the pod. A remembered allow is recorded before it runs. An outage is reported by the log and `/health` only: SaaS chat writes to the same database. The gate's own events (`APPROVAL_REQUESTED`, `ANSWERED_FROM_MEMORY`, `BREAK_GLASS_BYPASS`) carry `seam: runner-channel` and the tenant.

Judging an unclear action with the Orchestrator's model comes with the port of Desktop #587; until then an unclear action is asked of a person.

## The agent's question (runner 1.22.0+)

The agent's `AskUserQuestion` is not a tool approval. The hook sends `agent.question` `{questions: [{question, header?, options?: [{label}], multiSelect?}]}` (1 to 4 questions, each at most 2,000 characters; an option's description stays on the runner).

- **Orchestrator** (`RunnerAgentQuestionHandler`): routes it at once, by rule. An agent's question is the person's (`agent_question`, as on Desktop): only the Orchestrator decides to involve a person. Answer: `answer {decision: person, routing: {to: person, rule: agent_question, kind: agent_question}, reason}`. A message with no question is `bad_request`. Recorded: the number of questions, the role and the routing, never the text (it reaches the person through the task's wait).
- **Person:** the task's wait sends the question on to the Orchestrator, which asks the repository's admins and owners in the main chat; their answer there re-runs the step (see [Agent Dispatch](Agent-Dispatch)).
- **Runner:** whatever the reply, or none, the hook keeps the question and stops the agent (`continue: false`); the run ends as `waiting_on_person` with the work pushed, and the task waits for the person (see [Agent Dispatch](Agent-Dispatch)). Short waits the Orchestrator answers at once stay on the socket; a person's answer never holds the job open.
- **Never a tool approval:** `tool.approval` refuses `AskUserQuestion` (any case, or its action `effect:agent.ask.person`) at every dial, on the runner and on the server, so no rule or grant can let the agent answer its own question. A run with no channel still gets the hook for `AskUserQuestion` alone, so its question stops it the same way.

## Events

Every message is a DCB event in the tenant's stream, tagged `tenantId`, `sessionId`, `runId`, `repository` and `messageType`. Events record a message's id, type and size, and what its handler chose to record; never the raw message or a token.

| Event | When |
|---|---|
| `RUNNER.CHANNEL_SESSION.OPENED` | a run proved itself and got a ticket |
| `RUNNER.CHANNEL_SESSION.REFUSED` | a session request was refused (platform scope: nobody trusts the caller yet, so it cannot write into a tenant's stream) |
| `RUNNER.CHANNEL.CONNECTED` / `DISCONNECTED` | a socket authenticated / closed (with the reason) |
| `RUNNER.MESSAGE.RECEIVED` / `SENT` | each message in and out |

## Known limits

- One API process holds a socket; a push reaches a run only through the process it is connected to. Production runs one API container.
- The dispatch-to-run binding and the spent tickets are kept in memory. After a restart a second run of the same dispatch could open a session (dispatching one needs write access to the repository), and a ticket spent in the last 15 minutes could be spent again; whoever spends it takes the socket over (4409) and the run's own channel stops, so the run's asks are refused (fail closed).
- Someone reading the job log live could spend the ticket in the moment before the channel does. The run's channel is then refused and its asks are refused (fail closed).
- Re-running only the agent's job reuses the first attempt's spent ticket, so it has no channel; re-run all jobs instead.

Source: `apps/tamma-elsa/src/Tamma.Api/Services/RunnerChannel/`, `Endpoints/RunnerChannelEndpoints.cs`, `runner/github-actions/scripts/tamma-channel.sh`. Tests: `tests/Tamma.Activities.Tests/RunnerChannel/`, `runner/github-actions/tests/channel.test.sh`, `runner/github-actions/tests/approvals.test.sh`. See also [Agent Dispatch](Agent-Dispatch) and the runner README, "The live channel to Tamma".
