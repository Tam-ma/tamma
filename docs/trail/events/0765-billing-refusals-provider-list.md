---
schema: 1
kind: pr
pr: 765
title: Tell billing refusals and every provider that is down in the chat
date: 2026-12-19
session: 24acbbd0-190c-40bb-905c-6ab56d6562be
agent: claude-code
---

## What happened

Port of the tamma-desktop fixes for provider problems (tamma-desktop #897). Five things were
wrong: a billing refusal (payment past due, subscription unusable) was told only as "refused
its key" on a 401 or 403 and not at all on a 402 or 400 until enough failures opened the
breaker; a refused account stayed in rotation because one refusal counted as one ordinary
failure; when no provider was left the chat named only the provider that failed last; the list
could be missing or wrong because the engine names the next provider from its own run's
breakers (chains [A, B] and [B, A] with B already out of usage: the chat said "I'll use B
meanwhile" and the list was never sent); and out of usage never said until when, because the
reset time was never read from the error.

What changed:

- **Classifiers.** `Tamma.Core.Text.AccountRefusal` ports the desktop's
  `harness::account_refusal` patterns (payment past due, subscription unusable, sign-in expired,
  not signed in) with two tighter patterns: a plan that "has ended" counts only when the
  sentence ends there, and a bare "token invalid" (a JSON parser's "Unexpected token invalid")
  is no refusal. It also reads two sign-in refusals the desktop PR adds in parallel (Codex's
  "authentication token has been invalidated", a bare 401 "Missing bearer or basic
  authentication") and Gemini's bad or expired key at HTTP 400 ("API key not valid",
  "API key expired", `API_KEY_INVALID`); any other 400 is a bad request.
  `Tamma.Core.Text.ProviderReset` ports `limits::reset_from_text` (Claude Code's epoch suffix,
  ISO times and named dates, waits like "resets in 20h44m38s", clock times like "resets 3pm").
  A time with no zone is read as UTC; only a future time at most 31 days ahead counts; an
  unreadable time, an offset beyond +-14:00 or an unknown zone name gives no time, never an
  error. `Tamma.Core.Text.ProviderWire` is the one rule, shared by the API's reporter and the
  engine, for whose failure it is: the provider's own unless its message starts with one of
  Tamma's own codes (an `ERROR:` prefix counts the same in both places).
- **Hold.** A billing or sign-in refusal, or the provider refusing the key (any 401; a 403 only
  when it names the key, authentication or billing) opens the tenant's breaker at once for 30
  minutes (`AccountRefusal.Hold`, new `ICircuitBreakerService.OpenForAsync`). Not held: Tamma
  having no key (`PROVIDER_CREDENTIAL_UNAVAILABLE`) and a used-up limit. The run's own breaker
  opens too, and the live gate (`LlmCallWorkflow` "Circuit Breaker Open?") keeps the provider
  out for the 30 minutes, apart from the 5-minute cooldown of an ordinary trip; the gate and the
  activity share `CheckCircuitBreakerActivity.IsOpen`. After the hold the breaker goes half-open.
- **Lift on re-run.** Re-running a run held for its provider (`POST /api/adl/agent-run/rerun`)
  lifts that tenant's refusal holds (`ICircuitBreakerService.LiftHoldAsync`), only when the
  engine says which hold the re-run answered (`heldFor`) and only for a breaker opened by a
  refusal. Each lift is a `PROVIDER.HOLD.LIFTED` event with the person's user id, never their
  email. Nothing is lifted on a 404, a bad request, "stop", or an answer to a question. The route
  has its own per-tenant rate limit (`AgentRunRerun`, 30 a minute). The lift runs under the
  provider's lock.
- **No retry on the same account.** A refusal that came with a status `RetryCheck` retries
  (0, 429 or 5xx) is given 403, so the engine moves to the next provider; the provider's own
  status is kept as `OriginalHttpStatusCode`. In `ManagedAgent` a refusal after workspace-only
  tools is handed over to the next provider; a resolution failure, a runner throw and Tamma's
  own failure quoting a tool's output (`LOOP_EXHAUSTED: ...`) never count as a refusal.
- **The list.** When no provider is left, `ProviderProblem.Down` lists every provider in the
  run's chain, in the chain's order (the engine now sends its chain and whether the failure is
  held), matched without regard to case. A problem whose time to be back has passed no longer
  counts. A provider that worked since its notice is ended first (told as back), checked again
  under its lock. The chat then says "No provider can take work right now:" with one line per
  provider, e.g. "anthropic: payment past due" or "openai: out of usage until ...". When the
  reset time is unknown it says "out of usage, no reset time given". The dashboard
  provider-health control says the same and adds "Payment past due" and "Subscription can't be
  used". The GitHub Actions runner's wait after a limit (`WaitForAgentRunActivity`) now waits
  until the reset time instead of backing off.

Tests: new unit tests for each classifier, the reporter, the breaker state machine, the re-run
route and the per-tenant rate limit, plus `ProviderHealthReportTests` for the live gate (held at
6 and 29 minutes, through at 31). Run locally: `Tamma.Core.Tests` 2681 passed,
`Tamma.Activities.Tests` 6799 passed, `Tamma.Api.Tests` without the integration fixtures 6976
passed; 146 fail on that machine because they need the test database (they also fail on the
round-1 head), and the integration fixtures return 500 there, so they were left to CI.

## What we learned

- The failover path was already in place: a 400, 402 or 403 is not a transient error, so
  `RetryCheck` already moved to the next provider at once. The defects were the missing telling
  and holding, not the failover.
- `CheckCircuitBreakerActivity` itself is in no workflow; its static helpers are what the live
  path uses. The run's breaker states start empty in each LLM call, so a tenant's breaker or a
  lifted hold reaches the next call through the chain the API builds
  (`ProviderSelectionService`), not through the run's gate.
- The same bookmark holds a run on a missing-program question and on the agent's own question,
  so a re-run cannot tell from the bookmark alone which hold it answered; the engine had to
  report it (`heldFor`).
- A 403 about one model's access, a region or a content policy is an ordinary failure of that
  call: neither held nor told as a refused key.
- A refusal that comes in while a lift runs must wait for the lock and be told again, so a hold
  is never left without a problem.
- The route needs `workflows:manage` (owner or admin) while the breaker reset needs
  `settings:manage` (owner). The lift can only undo a refusal's own 30-minute hold, and only on
  a real held run, which is why it rides on the admin's re-run.
- Each round-2 and round-4 fix was switched off on its own to check that its test failed; the
  round-3 and round-5 tests were written first and failed before the fix.

## Open

- The desktop's "let one turn through" after a hold holds here only loosely: the calls that
  reach the provider at that moment are not limited to one, so a few in flight may reach the
  refused account before the hold is back. Limiting it needs a new engine-to-API route to claim
  the call, which in this API must be bound to a governance effect (a new catalog entry and
  about eight pinned counts); left for a separate change.
- A billing refusal in a run on the GitHub Actions runner is still reported as a generic
  `agent_failed`: no word that a payment is past due, no provider-health notice in the chat, and
  the provider stays in rotation. The runner script's `failure_kind` (`run-claude-code.sh`)
  would need a new failure kind, which changes the runner's result schema.
- The deploy order (engine before API) was not in this PR's description; see #766.
