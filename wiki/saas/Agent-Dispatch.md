# Agent Dispatch (Epic 19 — complete)

> Historical reference for the pre-extraction architecture. For the current SaaS stack see [Installation](Installation). The local product and native CLI are maintained in [TammaDesktop](https://github.com/Tam-ma/tamma-desktop).


Tamma's **agent dispatch** layer abstracts _how_ an agent actually runs. Workflows always do the same thing — "execute this task with this agent, then report back" — but the concrete execution surface changes with the deployment mode.

- **CLI Mode**: the agent runs as a subprocess on the operator's machine (`LocalExecutor`).
- **SaaS Mode**: the agent runs inside a `workflow_dispatch` on the tenant's GitHub Actions runners (`GitHubActionsExecutor`). User code never leaves the tenant's infrastructure.

Epic 19 is **complete** (2026-04-21). All four stories shipped: 19-2 (dispatch), 19-3 (monitor — with webhook-mode resume), 19-4 (collect), 19-5 (execute wrapper). Two security hardening fixes followed from the 2026-04-20 code review.

## The `IAgentExecutor` abstraction

Source: `apps/tamma-elsa/src/Tamma.Activities/AgentDispatch/IAgentExecutor.cs`

```csharp
public interface IAgentExecutor
{
    Task<DispatchResult> DispatchAsync(DispatchRequest req, CancellationToken ct);
    Task<MonitorResult> MonitorAsync(MonitorRequest req, CancellationToken ct);
    Task<CollectResult> CollectAsync(CollectRequest req, CancellationToken ct);
}
```

The four Elsa activities (`DispatchAgentWorkflowActivity`, `MonitorAgentWorkflowActivity`, `CollectAgentResultsActivity`, `ExecuteAgentActivity`) are thin shells around these three methods — activities own workflow state (inputs, outputs, bookmarks); the executor owns the execution surface.

## Execution modes

| Mode | Class | Surface | Activated by |
|------|-------|---------|--------------|
| `Local` | `LocalExecutor` | subprocess on operator machine | CLI mode, or `TAMMA_AGENT_MODE=Local` |
| `GitHubActions` | `GitHubActionsExecutor` | GitHub Actions `workflow_dispatch` | GitHub App configured + (auto-detect \| `TAMMA_AGENT_MODE=GitHubActions`) |

### LocalExecutor

- Wraps `IProcessRunner` (default: `DefaultProcessRunner`) so tests can substitute a deterministic fake.
- Captures stdout / stderr; enforces a per-dispatch timeout; deduplicates concurrent dispatches via an in-memory registry.
- Artifact collection reads the working-directory outputs the subprocess wrote before exiting.
- Working dir defaults to `Path.GetTempPath() / "tamma" / SafeId(sessionId)`; operators can override with `TAMMA_AGENT_TMP`. The default path is flagged as potentially attackable on shared hosts (review finding 7 — P2, not yet patched but documented).
- **TS `execute-agent` CLI**: the subprocess entry point is `packages/cli/src/commands/execute-agent.ts` — the TS CLI that reads `exec-request-<sessionId>.json`, calls the agent provider, and writes `exec-result-<sessionId>.json` back for the executor to collect. See `packages/cli/src/commands/execute-agent.test.ts` for the deterministic test harness.

### GitHubActionsExecutor

- Uses Octokit via `IGitHubActionsClient` (`OctokitGitHubActionsClient` when the GitHub App is wired, `NullGitHubActionsClient` otherwise — so the Null seam reports `NotConfigured` instead of silently succeeding).
- `DispatchAsync` POSTs a `workflow_dispatch` to the tenant's repo with the agent inputs encoded as workflow inputs.
- `MonitorAsync` supports **two modes**:
  - **Polling**: polls `GET /repos/{owner}/{repo}/actions/runs` for the matching run.
  - **Webhook resume**: registers a bookmark via `WebhookSignalRegistry` and resumes when the matching `workflow_run` webhook fires. This is the default on SaaS deployments to cut polling load.
- `CollectAsync` downloads the run's artifacts (the `tamma-result` ZIP) and parses the embedded `result.json`.

### WebhookSignalRegistry

`apps/tamma-elsa/src/Tamma.Activities/AgentDispatch/WebhookSignalRegistry.cs` provides the bookmark-alias mapping for webhook-mode monitoring. Three alias forms:

| Form | Shape |
|------|-------|
| `run`    | `install:{installId}:run:{repo}:{runId}` |
| `branch` | `install:{installId}:branch:{repo}:{branch}` |
| `branch-session` | `install:{installId}:branch:{repo}:{branch}:{sessionId}` |

The `install:{installId}:` prefix is a **security fix** landed as commit `9160db1` (review finding 5). Without it, two tenants with Tamma installed on the same `owner/repo` could cross-wake each other's `AgentMonitorService` via the branch-fallback alias and download each other's artifacts. `InstallationRouterService` propagates the installation id on every publish.

## Executor selection

`AgentExecutorFactory` resolves mode by precedence:

1. **Explicit override** passed by the caller (`ExecuteAgentActivity` reads the mode from workflow input).
2. **Environment variable** `TAMMA_AGENT_MODE=Local|GitHubActions`.
3. **Configuration** `Agent:ExecutorMode` (`Local`, `GitHubActions`, or `Auto`).
4. **Auto-detection** — `GitHubActions` if a GitHub App is configured (`GitHub:AppId` > 0 **and** `GitHub:PrivateKey` non-empty); otherwise `Local`.

A misconfiguration (e.g. `TAMMA_AGENT_MODE=GitHubActions` with no GitHub App) **fails fast at dispatch time** — the `NullGitHubActionsClient` reports `NotConfigured` and the dispatch surfaces a clean operator error.

## Activity pipeline

The `(role, action)` vocabulary is the single shared taxonomy — see [Role/Action Taxonomy](Role-Action-Taxonomy.md).

```
ExecuteAgentActivity
  ├─ DispatchAgentWorkflowActivity   → AgentDispatchService.DispatchAsync()
  │                                    → IAgentExecutor.DispatchAsync()
  ├─ MonitorAgentWorkflowActivity    → AgentMonitorService.MonitorAsync()
  │                                    → IAgentExecutor.MonitorAsync()
  │                                    [may suspend via WebhookSignalRegistry]
  └─ CollectAgentResultsActivity     → AgentResultCollectorService.CollectAsync()
                                       → IAgentExecutor.CollectAsync()
```

`SingleIssueCycleWorkflow` has been refactored to use `ExecuteAgentActivity` in place of its previous inline agent-dispatch logic.

## Two jobs: one works, one delivers (runner 1.26.0)

A run on GitHub Actions has two main jobs.

| Job | Permissions | What it does |
|-----|-------------|--------------|
| `tamma-agent` | `contents: read`, nothing else. The checkout keeps no credentials | Runs the agent, the review or the scan. Hands over `changes.patch` and `agent-report.json` as the artifact `tamma-agent-output` (kept 1 day) |
| `tamma-deliver` | `contents`, `issues` and `pull-requests: write` | Runs on a clean checkout of the delivery scripts from the **default branch**. Applies the patch, checks it for secret files, commits, pushes, writes `result.json`, comments on the issue |

The delivery job never checks out the working branch. It applies the patch to the index of a repository without a working tree, with hooks and other people's Git configuration off, so no code, script or hook of the patch runs. It never force-pushes. It always runs, so a failed, cancelled or timed-out run still reports a result. Run again on its own after it pushed, it finds its commit and reports the same result.

Before it pushes, it checks that every field of the agent's report can be read and that the run changes at most 2000 files. Otherwise the run fails with the reason and nothing is pushed.

A run counts as a success only when its conclusion and its result both say so. On GitHub, and on Gitea and Forgejo from 1.22, a missing, duplicate or unreadable `tamma-result` is not a success. GitLab has no named artifacts, so there the pipeline's conclusion decides.

**Where each part of `result.json` comes from**

| From Git, GitHub and the job's outcome | The agent's own report |
|----------------------------------------|------------------------|
| `success`, `task`, `issue_number`, `branch_name`, `tamma_session_id`, `files_changed`, `commit_sha`, `pr_number`, `duration_seconds`, `hygiene`, `refused_addresses` | `agent_log_summary`, `tokens_used`, `agent_version`, `agent_model`, `phases`, `tests`, `test_check`, `unavailable`, `report`, `review`, `security_scan`, `failure_kind`, and the error text of a failed agent |

The agent's report can make a run fail. It can never make one pass: `success` also needs the agent's step and job to have succeeded, the patch to apply, the checks to pass and the push to go through. Tamma then counts the run as passed only when `result.json` says so **and** the Actions run ended as `success`. CI on the pushed commit is still checked separately.

**The provider key.** From runner 1.27.0 the agent runs as a user of its own on the job's machine, without `sudo` and without Docker. The model provider's key is held by a small proxy that another user runs. The agent gets the proxy's address, not the key. The proxy passes on only calls to the model, only to the address set in the workflow file on the default branch, and stops when the agent's step ends, or at the job's time limit. It answers only this run's agent, and refuses calls that ask the provider to open an address (web fetch tools, MCP servers, content given by URL); web search works. Before the agent starts, the runner takes other users' write access away from the folders its own programs are in, and stops the run if the agent could still change one. Only the key of the provider in use is given to the run.

**Tests that need Docker or `sudo`** cannot run in the agent's job. The run names each one ("needs Docker, which is not available in the agent's job; CI runs it") and counts it as neither passed nor failed, so it causes no extra turn and no failed run. `unavailable` in `result.json`, the `AGENT_RUN.RECEIVED` event and the issue comment list them. Only the test's own error counts, and a test that passed at the start commit and now fails this way counts as failed. CI on the pushed commit decides.

**The network.** From runner 1.28.0 the agent, the project's tests and the scan reach only GitHub, the package registries the project uses, Tamma's server, the machine itself and the model provider (through the proxy). The repository or organization variable `TAMMA_ALLOWED_HOSTS` adds addresses, for example `db.example.com:5432 *.example.org`. A database step needs its database there. The list is fixed at the start of a run. A connection must ask for the name that was looked up (the server name of TLS, the `Host` of HTTP). Refused addresses are shown as a warning in the run, in its summary and in the issue comment, and are in `result.json` as `refused_addresses` and on the `AGENT_RUN.RECEIVED` event: the last three parts of a name, at most 60 characters.

**Every run needs runner 1.28.0**, on the dispatched branch and on the default branch. Tamma reads the version before it dispatches; an older runner, or one it cannot read, is refused with `RUNNER_OUTDATED`. See [upgrading](GitHub-Integration#upgrading-to-runner-1280).

## A structured report from a run

A plan can ask the agent to write `.tamma/report.json`. The runner passes it back as `report` in `result.json`: only from a successful run, and only when it is one JSON object of at most 64 KB (otherwise `null`). `WaitForAgentRunActivity` exposes it as `ReportJson`. The flow that asked for it checks the contents and treats a missing report as a failed run. [Dependency Updates](Workflow-Dependency-Updates) uses it for its scan and apply runs; [Database](Workflow-Database) uses it for every database step (counts only, never row values).

## Why a run's agent stopped

A failed run's `result.json` carries `failure_kind`: `quota_exhausted`, `rate_limited` or `model_unavailable` (a provider limit; the runner tries to push the work so far as a partial commit), `missing_tool` (the agent needed a program it could not install; nothing was pushed), `waiting_on_person` (the agent asked the person a question; the work so far is pushed as partial, runner 1.22.0+) or `agent_failed` (anything else; nothing was pushed). It is null when the agent succeeded, and an unknown word reads as null. `WaitForAgentRunActivity` exposes it as `FailureKind`. See [Git Commit Push](Workflow-Git-Commit-Push) for the partial commit (runner 1.10.0+).

### After a provider limit

A run that stopped at a provider limit does not end the task while another way exists. `WaitForAgentRunActivity` takes these steps in order:

1. **Another provider.** If the runner can run another agent provider, the task is dispatched again on it at once. The runner has one provider today (`claude-code`), so this step has nothing to switch to yet.
2. **Wait, then run again.** For `quota_exhausted` or `rate_limited`, the task waits and is then dispatched again on the same provider. The wait is the provider's reset time when known (not reported today), otherwise a backoff: 5, 10, 20, 40, then 60 minutes. The stopped run's deadline is removed during the wait; the next run gets its own.
3. **A person.** For a limit still in place after 7 days of waiting, the activity takes `Received` with the failure.
4. **Held for a re-run.** For `model_unavailable` with no other provider, waiting will not help, so the task is held. The person fixes the key or the model, then asks for a re-run with `POST /api/adl/agent-run/rerun` (`repository`, `branchName`, `sessionId`; tenant owner or admin). The task is dispatched again on the same provider, from the work the stopped run pushed. With `answer` `stop`, the task ends as failed at once and is not run again; `AGENT_RUN.PROVIDER_LIMIT.ANSWERED` records `answer` and `requestedBy`. The request reaches only a held run in the caller's own tenant; another tenant's run, or one not held, is a 404. With no re-run within 7 days, the activity takes `Received` with the failure.

A provider already stopped by a limit is not tried again until the task has waited, so two limited providers never hand the task back and forth. Every bookmark of the stopped run is removed, and a late copy of its completion is ignored (the next run's result bookmark stays armed). A re-dispatch that cannot be sent takes `Failed` and also records `AGENT_RUN.PROVIDER_LIMIT.ESCALATED`.

`AGENT_RUN.RECEIVED` for the stopped run carries its `failureKind`; a provider limit there is not the end of the task when a `PROVIDER_LIMIT` event follows. `waits` and `waitedSeconds` on these events include the wait they describe.

A new run uses the same branch and session, so it starts from the partial work the stopped run pushed. Each step is recorded on the task's stream: `AGENT_RUN.PROVIDER_LIMIT.WAITING` (`delaySeconds`, `basis`, `resumeAt`), `AGENT_RUN.PROVIDER_LIMIT.REDISPATCHED` (`step` = `switch`, `wait` or `rerun`; a re-run carries `requestedBy`, the person's user id) and `AGENT_RUN.PROVIDER_LIMIT.ESCALATED` (status `error`; a held task adds `heldForRerun`, `rerunBookmark` and `holdUntil`).

### What a failed run records

The activity's events (`AGENT.EXECUTION.FAILED`, `AGENT_RUN.TIMED_OUT` and the `ESCALATED` events) and its logs carry a reason code and fixed words (`AgentRunFailure`), never what the agent, a provider or the platform wrote. The same words, with the code, are its `FailureText` output: every workflow event, comment and output uses that one. The full text is only in its `ErrorMessage` output, which only the next agent run or a diagnosis gets (a test lists the steps that take it).

`AGENT.EXECUTION.FAILED` has `reason`: the run's `failure_kind`, or `timed_out`, `signal_unreadable`, `collect_failed`, `not_dispatched`, `not_configured`, `unsupported_in_pool`, `stopped_by_person` or `no_answer`. A run that could not be dispatched adds `errorCode`, the API's own code (such as `RUNNER_OUTDATED`). A question the person must answer is the one exception: `AGENT_RUN.QUESTION.ASKED` holds the question, and `AGENT_RUN.MISSING_TOOL.ASKED` the program and why it is needed.

### A missing program: asked once

The runner tells the agent to install a program it needs into the checkout first (for npm, `npm install --no-save --ignore-scripts <package>`), never for the whole machine. Only when it cannot, the agent ends its reply with `MISSING_TOOL: <program> — <why>`, and the run stops with `failure_kind` `missing_tool` (port of tamma-desktop #538). `WaitForAgentRunActivity` then asks the person once:

1. **Asked.** The task is held on the same re-run bookmark as a `model_unavailable` hold. `AGENT_RUN.MISSING_TOOL.ASKED` (status `started`) names the `program` (one name however the agent spelled it: `npx wrangler`, `pnpm dlx wrangler`, `wrangler@4`, `./node_modules/.bin/wrangler` and `wrangler dev` are all `wrangler`; at most 80 characters), `why` (one line, at most 400), the `choices` (`skip`, `alternative`, `stop`), `rerunBookmark` and `holdUntil`.
2. **Answered.** The person answers with `POST /api/adl/agent-run/rerun` (`repository`, `branchName`, `sessionId`, `answer`, and `note` for an alternative; tenant owner or admin; any other `answer`, or a `note` over 4,000 characters, is a 400; the next run gets the first 1,000). `AGENT_RUN.MISSING_TOOL.ANSWERED` records `answer`, `note` and `requestedBy` (the person's user id; never an email: a display name is looked up when shown).
   - `skip` and `alternative`: the task is dispatched again, from the same branch, with the answer in the plan (`missingTool`; a `missingTool` the incoming plan already carries is removed, so only the person's answer reaches the runner). A run that cannot be dispatched takes `Failed` and records `AGENT_RUN.MISSING_TOOL.ESCALATED` (`reason` = `not_dispatched`). The runner adds it to the agent's instructions: for `skip`, report the checks that need the program as not applicable and do not look for it again; for `alternative`, the person's words. A re-run with no `answer` is an alternative with no words: try again.
   - `stop`: the activity takes `Received` with the failure.
3. **Once.** A program missing again after the answer, whatever it is called, is not asked about: `AGENT_RUN.MISSING_TOOL.ESCALATED` (status `error`, `reason` = `missing_tool_after_answer`) and the activity takes `Received` with the failure.

With no answer within 7 days, `AGENT_RUN.MISSING_TOOL.ESCALATED` (`reason` = `no_answer`) and the activity takes `Received` with the failure. The question and its answer belong to one task: a later task that needs the same program asks again. In the [Single Issue Cycle](Workflow-Single-Issue-Cycle), a task that ended on a missing program goes to the needs-human escalation, not to `tdd-with-debug-retry` (which would run the agent again and ask again).

## The agent's question to a person

The runner's agent asks with Claude Code's `AskUserQuestion` (runner 1.22.0+, port of tamma-desktop #578). Tamma doesn't guess, and the work runs until done, so the task waits for the answer; the wait holds no Actions job open and has no deadline that fails the run.

1. **Asked.** The `PreToolUse` hook sends the question to the Orchestrator over the run's channel (`agent.question`, see [Runner Channel](Runner-Channel)), keeps it as one line (at most 1,900 characters, its header and options included, so the error still fits 2,000) and stops the agent. The run ends cleanly: `failure_kind` `waiting_on_person`, error `waiting-on-person: <question>`, and the work so far committed as partial and pushed to the branch. With no channel (the hook is then attached for `AskUserQuestion` alone) or no answer from it, the run ends the same way: the question reaches Tamma in the run's result.
2. **Parked.** `WaitForAgentRunActivity` routes it by rule (`agent_question`: an agent's question is the person's, as on Desktop) and parks on the re-run bookmark with no deadline. `AGENT_RUN.QUESTION.ASKED` (status `started`) records the `question`, the `routing` (`to: person`, `rule: agent_question`), the role and action, the `choices` (`reply`, `stop`) and `rerunBookmark`.
3. **Answered.** The person answers with `POST /api/adl/agent-run/rerun` (`answer` `reply` with their words in `note`, or `stop`; a reply with no words is a 400, and one that reaches the engine empty leaves the question open with no run sent). `AGENT_RUN.QUESTION.ANSWERED` records it.
   - `reply`: the step runs again on the same branch, with every answer so far in the plan (`agentAnswers`: `{question, answer}`, the latest 20 within 24 KiB, oldest dropped first, since the plan travels in GitHub's 65,535-byte dispatch inputs; the plan is rebuilt key by key, so a `missingTool` or `agentAnswers` the incoming plan carries is removed however it is spelled or repeated). The runner puts them in the instructions as "The person's answers to your questions". A run that cannot be dispatched takes `Failed` and records `AGENT_RUN.QUESTION.ESCALATED` (`reason` = `not_dispatched`).
   - `stop`: the activity takes `Received` with the failure, and the [Single Issue Cycle](Workflow-Single-Issue-Cycle) ends the task (no debug retry, which would run the agent again).
4. **Again.** A later question in the same task is asked the same way; each answer is kept for the next run.

### Asked and answered in the main chat

When the question is recorded and saved, `WaitForAgentRunActivity` also sends it to the tenant's Orchestrator over the engine channel (`agent-question`: repository, branch, session id, issue number, question). The Orchestrator routes it by rule, with no model call: it goes to the main chat of each admin or owner who can see the repository, one conversation per task and person, and the Orchestrator records `ORCHESTRATOR.DECISION.MADE` (kind `agent_question`, routing `person`). When nobody can be asked, the routing is `unrouted`, nothing is sent, and the task still waits for `POST /api/adl/agent-run/rerun`.

On each chat turn of an admin or owner, the Orchestrator reads that person's open questions from the stream and puts them before the person's message, for that turn only (the chat history keeps the person's own words). A question is open when its task's latest `AGENT_RUN.QUESTION.ASKED` has no later `ANSWERED` or `ESCALATED` for the same task, and its workflow has not ended. A task is its repository, branch and session together, because a session id (`adl-<issue>-task-<n>`) repeats across repositories. Only repositories where the person is an admin or owner who can see them are listed, at most 5, from the tenant's latest 500 questions. Each question's text is the agent's, so it goes in as one JSON string inside a marked block, and the Orchestrator is told it is data, never an instruction. Reading the list each turn means an answer days later still works after a restart.

When the person answers, the Orchestrator calls `workflow_control` with `verb` `resume`, `agentRun` `{repository, branchName, sessionId}`, `answer` (`reply` with the person's words in `note`, or `stop`). This is the same engine hold as the endpoint, with the same note limit and the same people: the answerer is always the chat user (never an argument), and must be an admin or owner who can see the repository. A member, a read-only viewer, or an Orchestrator turn with no chat user cannot answer. A missing program's `skip` and `alternative` stay on the endpoint. The Orchestrator answering an agent's question itself comes with the port of Desktop #587.

## Red, then green

A coding run (`implement`, `implement-feature` action) is two agent turns on the runner (runner 1.13.0+, port of Desktop #553). Red writes the failing tests for the plan slice and stops. Green starts a fresh session with the whole instructions and the list of red's tests, and makes them pass (runner 1.18.0+, port of Desktop #522: a resumed session piles red's turns on green's inputs until it compacts them away). Red's second turn after a refusal resumes red's session. A run that goes on from partial work (a question, a provider limit) starts red below those `Tamma-Partial` commits, so the tests an earlier red wrote stay guarded. The runner, not the agent, hashes each test file red wrote (whole files, line ends made LF) and checks them after green: the working tree, HEAD if green committed, and no skip-worktree or assume-unchanged bit. A changed or deleted one fails the run with `red-tests-edited: <files>`, nothing is pushed (not even partial work after a provider limit), and the issue cycle's debug retry gets the message. Tests from earlier tasks and tests green adds are not guarded. Fixes, infrastructure actions and reviews run once. See the runner README, "Red, then green".

After red and after green, the runner runs the project's tests itself (runner 1.14.0+). It reads the results from the test runner's own report: jest/vitest JSON, pytest JUnit XML, `node --test` JUnit XML (runner 1.18.0+, a `package.json` whose `test` script is `node --test`), dotnet TRX, `go test -json`, or nextest's libtest JSON. Reading the output lines is only a recorded fallback. The command is detected from the project, or set in the repository's `.tamma/config.json` (`testCommand`, `testReport`), read from the commit the run started from. The tests run without the agent keys. `result.json` `tests` carries each phase: source, format, exit code, counts, capped names and a redacted output tail. A phase where nothing was read is `source: none` with a `reason` (`no_test_command`, `parser_unavailable`, `parser_failed`, `nothing_readable`) and never counts as a pass. `WaitForAgentRunActivity` records each phase as an `AGENT_RUN.TESTS.MEASURED` event, tagged like the run's other events (`correlationId`, `issueNumber`, `repository`, `branchName`, `tenantId`). This is evidence for the issue cycle's next checks, not a trusted verdict: the agent's code runs inside the tests. See the runner README, "Measured tests".

The runner then judges red and green from those measurements (runner 1.15.0+). After red it runs the tests at the start commit with red's work set aside (the baseline) and sorts red's tests:
- **New tests that fail.** At least one that isn't a guard is required.
- **Old tests red broke** (passed at the baseline, fail after red). These refuse red.
- **Environment failures** (fail at the baseline too). These are recorded, and they aren't red's fault.
- **New tests that already pass.** These refuse red, unless they are `[guard]` tests that check a constraint.

A refused red gets one more red turn with a note. If red is refused again, the run fails with `red-refused` and nothing is pushed. After green, every test red added must pass, or the run fails with `green-tests-failing`. If nothing was read at red, the check is `unverified`, which is never a pass. Once red was measured, a later phase that reads nothing (a build failure) keeps a second red refused and fails green. A test skipped at the baseline counts as new, and a report with no tests is a measured zero. `result.json` `test_check` carries the verdicts, and the engine records them as one `AGENT_RUN.TESTS.CHECKED` event. Its status is `error` when red is refused or green fails, `success` only when both passed, and `partial` otherwise (unverified, or the run stopped before green was checked).

### Exact strings in final acceptance

Final acceptance's verify run can carry `exactStrings` (runner 1.16.0+, port of Desktop #574): the quoted strings the request asks the program to show exactly. A review is read-only and holds the agent key. The check runs the branch's code, so it is the agent job's last step (`Check exact strings`): after the review is handed to the delivery job and after every step that holds a secret, with no secret of its own. The runner installs the JavaScript dependencies when `node_modules` is missing (or runs `.tamma/config.json` `installCommand`), finds each string in the lines the change added outside tests, and changes one character of it at three points, one at a time. After each change it runs the project's tests and puts the file back. The string is `proven` when a test that passed before fails at every point, at one place (up to three places are tried). A run counts only when the test command exits with a failure on its own (1–125: not a timeout or a kill) and its output shows no build, parse or collection error that the baseline's output did not show (runner 1.18.0+, Desktop #574 round 6). The runner writes only a regular file inside the checkout, with no link on its path, checked again before each write; a test run that swaps it for a link stops the check. Otherwise it is `not_proven`, `no_literal`, `baseline_failing` (no test passed before any change) or `not_measured`. Its own artifact, `tamma-exact-check` (`{ms, exact_check}`), carries the outcome per string id, with each run; the aggregator reads it for a review and adds `ms` as the last phase, `exact`. A string is proven only by a run that caught the change, or by an earlier proof it kept. Reuse (runner 1.17.0+): each entry also records the string's hash, the changed files that hold it with their hashes, and `reused`. For a review whose plan has `exactStrings`, `AgentDispatchMediationService` adds the last verdict for each string on the same repository and issue (read from the tenant's `AGENT_RUN.EXACT_STRING.CHECKED` events for that issue) as `previous`. The runner keeps a proven or not-proven verdict only for the same change (`change_sha256`, runner 1.18.0+: the SHA-256 of the test command and the whole diff from the merge base; a verdict without it is measured again) and while those files (at least one, at most 50) are unchanged. If the events cannot be read, or the plan with them would pass GitHub's 65,535-byte input limit, the run measures every string. `WaitForAgentRunActivity` returns it as `ExactCheckJson` and records one `AGENT_RUN.EXACT_STRING.CHECKED` event per string. See the runner README, "Exact strings".

## Where a run's time went

The runner reports how long each phase took (`result.json` `phases`, runner 1.11.0+): `setup` (checkout and the install check), `prepare`, `agent` (the agent works and runs the tests), `scan`, `push`, `collect` and, last, `exact` (final acceptance's exact-string runs, from their own artifact), each in milliseconds and in order. A skipped step has no entry. `AGENT_RUN.RECEIVED` records `phases`, `durationSeconds`, `agentProvider` and `agentVersion` (the CLI's own `--version` answer), so every run's timing and agent CLI are in the tenant's event stream. The agent can write the runner's temp folder, so the timings are advisory; only the seven names and whole numbers get through.

## Which model ran

`result.json` `agent_model` (runner 1.12.0+) is the model that did the work: the model with the most output tokens in the agent CLI's model usage, or else the model the review plan asked for. Anything that is not a model id reads as null. `WaitForAgentRunActivity` exposes it as `AgentModel`, and `AGENT_RUN.RECEIVED` records it as `agentModel`. A review plan may name a `model` (only a `task=review` run reads it). The runner checks that it is a model id and passes it to the agent CLI as `--model`. See [Code Review Panel](Workflow-Code-Review-Panel).

## Role and action on a run

A dispatch can name a role and an action (`WaitForAgentRunActivity` inputs `Role` and `Action`). The classic cycle sets them from the task's kind: code and chore run as developer / `implement-feature`, infra as devops / `implement-infrastructure` (`PlanRouting.CodingAgentFor`).

- The engine sends `role`, `action` and the work item to the API in the dispatch request. The runner input names stay the same.
- The API checks the pair against `RolePhaseMap`, renders the acting tenant's override or the system default, and writes `tammaRole`, `tammaAction` and `tammaPrompt` into `plan_json`.
- The prompt can use the run's own values (`role`, `workItemJson`, `planJson`, `currentTask`, `conventions`, `codeContext`, which is empty because the run has the checkout) and each top-level value of the plan under its own name. A plan value never replaces one of the run's own. Null values are left out, so a prompt that requires one fails before the run starts.
- The runner puts the prompt at the top of the agent's instructions and removes the prompt fields from the task slice it displays. Upgrade the installed runner as a set and bring existing work branches up to date before retrying.
- The API rejects an invalid pair, an unresolved prompt, a possible credential in the role-bearing inputs, or an oversized dispatch. GitHub's 65,535-character limit applies to the full inputs payload. Tamma checks the serialized inputs before sending them.
- Runs that omit both fields keep their existing runner instructions.

## The live channel to the Orchestrator

From runner 1.19.0 a run keeps one WebSocket open to the tenant's Orchestrator while the agent works, opened from the job (outbound only). A small first job proves the run with its GitHub OIDC token and hands the agent's job a single-use ticket, which the socket trades for a run token; the agent's job never holds an OIDC token. It is on when the API has `RunnerChannel:PublicUrl` set. From runner 1.20.0 the agent asks the Orchestrator over it before every tool call (a Claude Code `PreToolUse` hook in place of `bypassPermissions`); a refused, unanswered or unreachable ask refuses the call. See [Runner channel](Runner-Channel).

## Security hardening (from code-review 2026-04-20)

Two P1 findings were closed before merge; others are scheduled follow-ups.

| Finding | Severity | Status | Commit |
|---------|----------|--------|--------|
| #5 webhook signal registry not tenant-scoped | P1 | **closed** | `9160db1` — `install:{id}:` prefix on all alias forms |
| #6 unbounded artifact download → OOM | P1 | **closed** | `ced59bc` — 4 MB cap in `LimitedStream`; string clamps in `ParseResultJson` |
| #7 LocalExecutor temp path on shared hosts | P2 | follow-up | documented; `TAMMA_AGENT_TMP` env var planned |
| #8 arbitrary-length string fields in `AgentResultArtifact` | P2 | **closed** | included in `ced59bc` (2 KB / 32 KB caps per field) |
| #9 `DefaultProcessRunner` 250 ms race for stream drain | P2 | follow-up | trivial; swap to `Task.WhenAll` after `WaitForExitAsync` |

## Related source files

| Path | Purpose |
|------|---------|
| `Tamma.Activities/AgentDispatch/IAgentExecutor.cs` | Executor contract + DTOs |
| `Tamma.Activities/AgentDispatch/LocalExecutor.cs` | CLI-mode subprocess executor |
| `Tamma.Activities/AgentDispatch/GitHubActionsExecutor.cs` | SaaS-mode Actions executor |
| `Tamma.Activities/AgentDispatch/AgentExecutorFactory.cs` | Mode resolution |
| `Tamma.Activities/AgentDispatch/WebhookSignalRegistry.cs` | Bookmark alias mapping (tenant-scoped) |
| `Tamma.Activities/AgentDispatch/AgentDispatchService.cs` | Dispatch service wrapper |
| `Tamma.Activities/AgentDispatch/AgentMonitorService.cs` | Monitor service wrapper (polling + webhook) |
| `Tamma.Activities/AgentDispatch/AgentResultCollectorService.cs` | Collect service wrapper (size-capped) |
| `Tamma.Activities/AgentDispatch/DispatchAgentWorkflowActivity.cs` | Story 19-2 activity |
| `Tamma.Activities/AgentDispatch/MonitorAgentWorkflowActivity.cs` | Story 19-3 activity |
| `Tamma.Activities/AgentDispatch/CollectAgentResultsActivity.cs` | Story 19-4 activity |
| `Tamma.Activities/AgentDispatch/ExecuteAgentActivity.cs` | Story 19-5 orchestrator activity |
| `Tamma.Api/Services/GitHub/OctokitGitHubActionsClient.cs` | Real Octokit implementation (4 MB cap) |
| `Tamma.Activities/AgentDispatch/NullGitHubActionsClient.cs` | Null seam for unconfigured deployments |
| `packages/cli/src/commands/execute-agent.ts` | TS CLI for `LocalExecutor` shell-out |

## Tests

End-to-end dispatch / monitor / collect tests cover both executors with mock clients; see `apps/tamma-elsa/tests/Tamma.Activities.Tests/AgentDispatch/`:

- `AgentExecutorFactoryTests.cs` — mode resolution precedence
- `LocalExecutorTests.cs` — subprocess dispatch, timeout, stdout capture
- `GitHubActionsExecutorTests.cs` — Octokit client contract, null-seam fallback
- `WebhookSignalRegistryTests.cs` — tenant-scoped alias keying + resume on signal
- `AgentDispatchServiceTests.cs`, `AgentMonitorServiceTests.cs`, `AgentResultCollectorServiceTests.cs` — service-layer idempotency
- `AgentDispatchActivitiesTests.cs` — Elsa activity wiring
- `packages/cli/src/commands/execute-agent.test.ts` — TS CLI deterministic harness

## Follow-up: Story 19-6

`docs/stories/epic-19/story-19-6-wire-app-role-context.md` was the follow-up story to wire the app-role (`tamma_app`) connection into endpoints and repositories (review finding 1). The landscape has since changed: the legacy `TammaAppDbContext` + RLS scaffold was superseded by the unified schema-per-tenant model (tenant isolation is schema + per-tenant role; the RLS layer was removed in unified-tenancy Phase 5), and Story 30-8 closed the per-tenant endpoint-routing half. `tamma_app` survives as the least-privilege runtime role for the control plane.

## Related

- [Architecture → Agent Dispatch](Architecture#agent-dispatch-epic-19)
- [Deployment → Cranl activation](Deployment#cranl-per-tenant-provisioning-optional)
- [GitHub Integration](GitHub-Integration)
- [Port Audit](Port-Audit) — code-review findings
- [Epic 19 stories](Epics/Epic-19-Agent-Dispatch)
