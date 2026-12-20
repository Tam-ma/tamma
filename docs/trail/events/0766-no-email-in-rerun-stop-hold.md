---
schema: 1
kind: pr
pr: 766
title: No email in re-run logs and events; a lift survives a lost audit row; "stop" ends a provider hold
date: 2026-12-19
session: 24acbbd0-190c-40bb-905c-6ab56d6562be
agent: claude-code
---

## What happened

Follow-up to #765, from its final review. Three defects:

- **The person's email reached logs and events.** `POST /api/adl/agent-run/rerun` set
  `requestedBy` from `ResolveApprover`, which reads the email first. The value was logged by
  the API, sent to the engine and logged there, and stored on
  `AGENT_RUN.PROVIDER_LIMIT.REDISPATCHED`, `AGENT_RUN.MISSING_TOOL.ANSWERED` and
  `AGENT_RUN.QUESTION.ANSWERED`. Now the route sends, logs and records the caller's user id
  (`sub`, then `NameIdentifier`), or `unknown` when the token has none. The engine records and
  logs `requestedBy` only when it is not an email (`WaitForAgentRunActivity.Actor`): an email,
  from an API not yet updated, becomes `unknown`. That covers the three events, the engine's
  logs and the workflow input the engine's rerun endpoint hands to Elsa (which persists it with
  the instance). A lift by someone with no user id is recorded with `liftedBy` `unknown`
  instead of null. The wiki page `Agent-Dispatch.md` now says `requestedBy` is the user id.
- **One failed audit write stopped the lift.** In `ProviderProblemReporter` a failed
  `PROVIDER.HOLD.LIFTED` append, or the problem's `CLEARED` append, threw out of the loop: the
  remaining providers stayed held and a provider already lifted was left out of the result.
  Each append is now caught and logged per provider (provider, tenant and the user id of who
  lifted), for tenants and self-hosted installs. A lost `CLEARED` leaves the problem listed
  until the provider works again, when the stale-problem check ends it.
- **"stop" on a provider hold re-ran the task.** The engine re-dispatched a run held for its
  provider whatever the answer. Answering `stop` (any case, any surrounding spaces) now ends it
  as failed at once ("... The person stopped the task."), without a new run, and records who
  stopped it in a new `AGENT_RUN.PROVIDER_LIMIT.ANSWERED` event (`answer` = `stop`,
  `requestedBy` = the user id). This is what the engine already did for "stop" on a
  missing-program or agent question. The API still lifts nothing on "stop".

Tests were each written first and failed before their fix, except the failed-`CLEARED` append test (see below): `WaitForAgentRunActivityTests`
("stop" in three spellings, no `@` in any of the three events, `Actor`),
`AgentRunRerunEndpointTests` (an email sent to the engine never reaches the workflow input),
`AgentRunRerunApiTests` (the engine gets the user id or `unknown`; no log line, event or tag
holds an `@`) and `ProviderProblemReporterTests` (one failed audit write stops no other lift,
tenant and self-hosted; a failed `CLEARED` append stops no lift; a lift with no user id is
`unknown`). Locally: the affected classes 117 and 101 passed; `Tamma.Core.Tests` 2681,
`Tamma.Activities.Tests` 6806 and `Tamma.Api.Tests` without the integration fixtures 6982
passed, with 146 failing the same way on main because they need the test database.

## What we learned

- **Deploy the engine (`Tamma.ElsaServer`) before the API (`Tamma.Api`).** This was true for
  #765 too and its description did not say so. Since #765 the API lifts a tenant's refusal holds
  only when the engine says the re-run answered a run held for its provider (`heldFor` on
  `/elsa/api/agent-runs/rerun`); an older engine does not send it, so a newer API in front of
  it lifts nothing. That is safe, but nothing is lifted until the engine is updated. While an
  older API still runs, its own log lines ("Re-ran held agent run ... requested by ...") keep
  showing the email; an updated engine never records or persists it.
- An identity helper that reads the email first (`ResolveApprover`) is the wrong source for a
  value that is logged or stored. No reader of these events shows `requestedBy`, so a display
  name, when needed, is looked up when it is shown.
- A test that passes on the first commit (the failed `CLEARED` append) still needs checking:
  it fails with that catch removed.

## Keep doing

Write the deploy order into the description of a change whose two halves must ship in a given
order, and check logs, events and workflow inputs for an `@` when a user's identity is passed
along.
