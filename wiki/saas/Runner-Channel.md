# Runner channel

The live connection between a run in a tenant's GitHub Actions and the tenant's Orchestrator on Tamma's server (runner 1.19.0+). The agent runs as a process in the customer's Actions job; the Orchestrator runs on the server. They talk over one WebSocket per run, opened from the job (outbound only).

This page covers the channel and what travels over it: the runner's `run.progress` (`started`, `finished`) and, from runner 1.20.0, the agent's tool approvals. The agent's questions and the command reader come in later changes.

## Turning it on

The channel is on when the API has `RunnerChannel:PublicUrl` set (in Docker: `TAMMA_RUNNER_CHANNEL_URL`, e.g. `https://api.tamma.dev`). Tamma then adds `channel: {url, tenantId, audience}` to each dispatched run's `agent_config_json`. None of it is secret: public repositories show a run's inputs. Without the setting nothing changes: runs carry no channel and the runner skips it.

Settings (`RunnerChannel:*`): `PublicUrl`, `Audience` (default `tamma-runner-channel`), `TokenLifetime` (default 6 h), `AuthTimeout` (10 s), `MaxMessageBytes` (256 KB), `TokenKey` (base64, 32 bytes; when unset the key is derived from `Cranl:EncryptionKey`; with neither, a random key that does not survive a restart).

## How a run proves who it is

1. The runner workflow has a small first job, `tamma-channel`. It is the only job allowed to request a GitHub OIDC token (`id-token: write`). It runs no repository code: it fetches only `tamma-channel.sh` from the dispatched commit and checks its pinned hash.
2. It requests the job's OIDC token for the channel's audience and sends it, with the tenant and session ids, to `POST /api/runner/channel/session` (`RunnerChannelEndpoints.OpenSession`, effect `runner.channel.open`, machinery).
3. `RunnerChannelSessionService` checks the token against GitHub's signing keys (issuer `https://token.actions.githubusercontent.com`, the channel's audience, expiry), then that a run for that session is pending in that tenant (`agent_run_waits`), and that the token's repository, workflow file and event (`workflow_dispatch`) match it. The session binds to that Actions run. A refusal has a code: `channel_disabled`, `bad_request`, `invalid_identity`, `unknown_session` (retried: Tamma records the run just after dispatching it), `repository_mismatch`, `workflow_mismatch`, `event_mismatch`, `run_mismatch`.
4. The answer is a run token: the session (tenant, session, repository, run, expiry) signed by the server (HMAC-SHA256). Any API process accepts it, and it survives a restart. It opens a socket only while the run is pending, and at most for `TokenLifetime`. The job writes it to its output and never prints it.
5. The agent's job gets the run token in one step, `Open Tamma channel`, which starts the channel in the background. The agent and the branch's code never hold an OIDC token. `Close Tamma channel` closes it after the result is uploaded and before the exact-string check runs the branch's code.

## The socket

`GET /api/runner/channel` (WebSocket). The first message must be `{"v":1,"id","type":"auth","data":{"token"}}` within 10 s; the token is never in the URL. Then every message, either way, is `{"v":1,"id","type","replyTo","data"}`.

- Each message type has one handler (`IRunnerMessageHandler`); its answer names the message in `replyTo`. An unknown type gets `error` `unknown_type`; a malformed message gets `bad_message`.
- Tamma keeps each session's last 256 answers. A runner that lost its socket resends an unanswered message with the same id and gets the same answer: an ask is never decided twice.
- A newer socket for the same session replaces the older one (close 4409). A token that is not valid, or a run whose result is in, gets close 4401; the runner tries three times, then stops. A message over the size limit closes the socket (1009).
- The server can push a message to a connected run (`RunnerChannelRegistry.PushAsync`).
- The API pings every 20 s. Nginx routes `/api/runner/channel` on `api.tamma.dev` with the WebSocket upgrade and a 6 h read timeout.

## The runner side

`tamma-channel.sh` (Node 22, embedded): `open`, `start`, `stop`, and `request TYPE JSON [TIMEOUT_MS]`, which prints one typed result: `ok` with the reply (exit 0), `unreachable` (exit 3: never reached the server, or the channel is off) or `timeout` (exit 4: sent, no answer). A caller that needs an answer fails closed on 3 and 4. The channel reconnects 1 s to 30 s apart and resends what is unanswered. Its folder (`$RUNNER_TEMP/tamma-channel`, mode 700) holds the local socket and a log of message types and ids only.

## Tool approvals (runner 1.20.0+)

The agent in the job asks the tenant's Orchestrator before every tool call, as a server-side agent's tool loop does.

- **Runner.** When the run has a channel, `run-claude-code.sh` runs Claude Code with `--permission-mode default` and a `PreToolUse` hook on every tool (`tamma-channel.sh hook`) in place of `bypassPermissions`. The hook sends `tool.approval` `{tool, input}` and waits up to `TAMMA_ASK_TIMEOUT_MS` (default 30 s). Only `allow` lets the call run. A `deny`, no answer, an unreachable channel or an unreadable call refuses it with the reason; the agent goes on without it. Nothing falls back to `bypassPermissions`. A channel that is not connected when the agent starts stops the run before the agent runs. A run without a channel keeps `bypassPermissions` (my call, so a server without `RunnerChannel:PublicUrl` behaves as before).
- **Orchestrator** (`RunnerToolApprovalHandler`), in the run's tenant:
  1. the tenant's dial and the action's level, by rule from the policy snapshot: no model call and no database write before the answer (`decidedBy: rules`, or `break_glass` when the policy could not be read);
  2. above the dial: a grant that covers this run (the Tamma session is the correlation id, so one "this run may use the shell" covers every later call) (`grant`);
  3. a person's remembered answer for the same request shape, per tenant (`memory`);
  4. otherwise the call is refused and one pending approval is minted for the run, however many calls join it (`asked`). It reaches a person through the Orchestrator's approval flow; once they allow it, the same call goes through. Only the Orchestrator involves a person.

  An unknown tool is refused with nothing to grant or remember. A failure refuses (`failed`).
- **Answer:** `decision {decision: allow|deny, decidedBy, reason?, authorizationId?}`.
- **Recorded:** the tool, the action, the decision, who decided and how long it took (`decisionMs`). Never the tool's input, which can hold secrets.

Judging an unclear action with the Orchestrator's model comes with the port of Desktop #587; until then an unclear action is asked of a person.

## Events

Every message is a DCB event in the tenant's stream, tagged `tenantId`, `sessionId`, `runId`, `repository` and `messageType`. Events record a message's id, type and size, and what its handler chose to record; never the raw message or a token.

| Event | When |
|---|---|
| `RUNNER.CHANNEL_SESSION.OPENED` | a run proved itself and got a run token |
| `RUNNER.CHANNEL_SESSION.REFUSED` | a session request was refused (platform scope: nobody trusts the caller yet, so it cannot write into a tenant's stream) |
| `RUNNER.CHANNEL.CONNECTED` / `DISCONNECTED` | a socket authenticated / closed (with the reason) |
| `RUNNER.MESSAGE.RECEIVED` / `SENT` | each message in and out |

## Known limits

- One API process holds a socket; a push reaches a run only through the process it is connected to. Production runs one API container.
- The session-to-run binding is kept in memory. After a restart a second run of the same session could open a session; dispatching one needs write access to the repository.
- An agent job re-run (attempt 2) reuses the first attempt's run token; it opens no socket once Tamma has the run's result.

Source: `apps/tamma-elsa/src/Tamma.Api/Services/RunnerChannel/`, `Endpoints/RunnerChannelEndpoints.cs`, `runner/github-actions/scripts/tamma-channel.sh`. Tests: `tests/Tamma.Activities.Tests/RunnerChannel/`, `runner/github-actions/tests/channel.test.sh`, `runner/github-actions/tests/approvals.test.sh`. See also [Agent Dispatch](Agent-Dispatch) and the runner README, "The live channel to Tamma".
