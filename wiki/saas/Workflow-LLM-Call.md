# Workflow: LLM Call

| | |
|---|---|
| **Definition ID** | `llm-call` |
| **Class** | `LlmCallWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/LlmCallWorkflow.cs` |
| **Started by** | Almost every AI step, waiting for completion: [Document Lifecycle](Workflow-Document-Lifecycle), [Review Single Reviewer](Workflow-Review-Single-Reviewer), [Context Gathering](Workflow-Context-Gathering), [Task Review](Workflow-Task-Review), [Debugging](Workflow-Debugging), [Pull Request](Workflow-Pull-Request), [Code Review](Workflow-Code-Review), [PR Review Feedback](Workflow-PR-Review-Feedback), [Deployment Pipeline](Workflow-Deployment-Pipeline), [Mentorship](Workflow-Mentorship), [Assessment](Workflow-Assessment), [Blocker Diagnosis](Workflow-Blocker-Diagnosis) |
| **Waits** | Only in the concurrency wait loop |

Line references without a path point into the source file above.

## Purpose

One model call for a role and action. It renders the prompt from the registry, picks providers, and retries transient errors. The engine never talks to a model provider itself: each attempt goes to the Tamma API at `POST /api/v1/llm/call`, which holds the credentials, runs any tool loop, and meters the cost (`apps/tamma-elsa/src/Tamma.Activities/LlmCall/CallLlmInlineActivity.cs:15`).

## Steps

1. **Initialize Inputs** (line 123). Accepts three input shapes: typed (`agentRole` + `action` + `variables`), a legacy `InputJson`, or a legacy `role` + `content`. Without a role the default is `developer`.
2. **Resolve Conventions** (line 212) and **Merge Conventions Into Variables** (line 242). Sets the `conventions` variable for the role and action. Unparseable variables throw `LLM.CONVENTIONS.MERGE.MALFORMED_VARIABLES_JSON`.
3. **Resolve Prompt** (line 279). Renders the `(role, action)` template with the variables, using the tenant's override when there is one. The API adds the system prompt itself inside the model call (the tenant's agent or override, else the published `role/_system`); the engine holds no prompt text, and a role without one fails with an error that names it. This step also returns whether tools are on, and max tokens. Tools are on only when both the prompt (or the tenant's override of it) and the caller allow them: a caller that passes `enableTools = false` gets no tools, whatever the prompt says, and a caller that passes nothing keeps the prompt's setting (`ResolvePromptFromRegistryActivity.EffectiveEnableTools`). A legacy `InputJson` caller's `enableToolLoop` counts as the caller's value the same way. The API enforces the result: when the call says tools are off, the model is offered no tools, gets one call (plus the repair turns, which use no tools), and a tool call it makes anyway runs nothing, whatever tools the agent, persona or request names (`ManagedAgent.cs`, `InlineToolLoopRunner.RunAsync`). Before this, the API ignored the flag and always offered the agent's tools. When tools are on, the API offers the agent's tools, and the call's tool calls run only against the tools it was offered (`AgentToolSet`). The default personas offer `Read` only, which runs as `git_read`, pinned to the run's repository (the `repository` input, `owner/repo`): it reads that repository through the tenant's platform connection and refuses any other one (recorded as `AGENT.TOOL.REFUSED`). A call with no repository gets no `git_read`. A tenant's agent gets only these mediated tools: any other tool, including one registered later, is refused. Tools that act on the API host itself (`file_read`, `file_write`, `search_code`, `shell_execute`, `git_operations`, `run_tests`, and the `Write`, `Edit`, `Bash` names that ran as them) are refused for any tenant's agent at any dial, and for anyone when `ToolExecution:WorkspaceRoot` is unset or overlaps the app directory (symbolic links resolved first); each refusal writes an `AGENT.TOOL.REFUSED` event. The API refuses to start if a default persona offers a tool nothing can run or one that acts on the host.
4. **Setup Budget** (line 309). Reads a spend cap from `InputJson`.
5. **Read Provider Chain**. Unless the caller passed its own chain, asks the API (`GET /api/engine/llm/provider-chain?role&action`) which providers this step should try, in order, and records the answer as a `PROVIDER.SELECTION.RANKED` event with a reason per provider. The API decides in this order:
   - the chain the tenant configured for the role and action (agent config `chains[role][action]`, then `chains[role].default`, then `chains.default`), in the tenant's order;
   - otherwise the provider of the tenant's own agent for the role goes first;
   - everything else (the tenant's usable providers, `Llm:DefaultProviderChain`, then `anthropic`, `openai`, `openrouter`) is ranked by fit and cost. Planning, design, review and root-cause actions need a frontier model; summaries, triage and status reports need a fast one; the rest need a balanced one. Providers that can do the step come first, cheapest first; providers that cannot follow as fallback. Half-open circuits go after healthy ones, open circuits last.
   If the API cannot answer, the step keeps the configured chain below.
6. **Resolve Provider Chain**. Order: input chain, then the API's chain, then `Llm:DefaultProviderChain`. Providers outside the allowlist are removed. If the list ends up empty, it uses `anthropic`, `openai`, `openrouter` (line 393).
7. **Check LLM Concurrency** (line 368). At the limit (`Tamma:MaxConcurrentLlmCalls`) → **Concurrency Wait** (line 376) → check again.
8. **For Each Provider** (line 384), until one succeeds:
   - skip when this run already marked the provider's circuit open, or the budget is spent;
   - **Retry Loop** (line 807): **Call LLM** → **Record Diagnostics** → on success, build the output; on HTTP 429, 502, 503, 504 or a network error, try again, up to 3 attempts (line 93); any other error moves to the next provider.
   - A **used-up limit** is not retried on the same provider: when the provider's error says its credits, plan or a daily-or-longer window is used up (`insufficient_quota`, a credit balance, a usage or daily limit, requests or tokens per day), the API answers `QUOTA_EXHAUSTED` with status 402, so the call moves straight to the next provider. A short rate limit (per minute, "try again in 2s", any retry time of an hour or less) keeps its 429 and is retried. On a 400 or 403 only credits or a plan window count, because there words like "quota" or "limit reached" can name a schema field or a context limit. Provider error bodies are kept up to 2,000 characters so a late retry hint is still read. The engine's diagnostics record the failure as `quota` (`ManagedAgent.cs`, `Tamma.Core/Text/ProviderLimit.cs`).
   - An **empty reply** is an error, not a success: when the model finishes with nothing to read (blank text, `{}`, `[]`, `null`, empty code fences, an empty `<think>` block, only invisible characters) and ran no tool, the API answers `EMPTY_REPLY` with status 422, so the call moves to the next provider. A run whose work was done through tool calls still completes if its last reply is empty (`ManagedAgent.cs`, `Tamma.Core/Text/EmptyReply.cs`).
   - A **weak model, or one too small for the prompt, never runs unless someone named it** (port of tamma-desktop #540). A model is weak when its name says 14B parameters or fewer (`qwen2.5:7b`, `gemma3n:e4b`, `smollm2:135m`; the largest count in the name is the size, so `qwen3-30b-a3b` is 30B, `mixtral-8x7b` is 56B, and a context length such as `-1m` is not a size), or when it may run locally (`ollama`, `lmstudio`, `vllm`, `local-llm`, …) and its size is not known, unless its prefix names a hosted service (`anthropic/…`, not a model family's org such as `qwen/`). A local provider with no model of its own (no default) counts as having none, and is weak. A model does not fit when the prompt estimate plus the reply cap (or 2,048 tokens) is larger than its window: a seeded model's window first (Claude 200,000; gpt-6.2/6.1 400,000; gemini-4 1,048,576; kimi-k3.1-pro 262,144; kimi-k2 131,072), then the vendor's smallest (Anthropic 200,000, Google 1,048,576, Kimi 131,072, others 128,000), then 8,192 for a local model. The API answers `WEAKER_MODEL_ONLY` or `CONTEXT_TOO_SMALL` with status 422 before any provider call, so the call moves to the next provider, never down to a weak model. The refusal is recorded as `model_refused` in the attempt's diagnostics, which does not count against the provider's circuit breaker, and when every provider fails the workflow's `errorMessage` carries the refusal's text. **Named** means the call asked for the model, the tenant set it for that provider in its provider settings, or the tenant's own agent config (`tenant-*` source) names it on that agent's provider; a named model always runs (`ManagedAgent.cs`, `Tamma.Core/Providers/ModelStanding.cs`).
   - A **call that may have changed something never moves to another provider** (port of tamma-desktop #598). When the call's tool loop ran a tool that may change files, the repository or anything else (writing or editing a file, a shell command, running tests, a git commit or push, an issue or pull request update; any tool the action catalog does not mark read-only, and any tool it does not know) and the call then fails, the API marks the reply `noFailover` and lists those tools in `changedTools`. The engine then does not retry it, does not move to the next provider, and stops with an `errorMessage` that names the tools and says to check the result. The API records why in an `AGENT.FAILOVER.HELD` event (tenant-tagged, with the failure code and the tools) before `AGENT.RUN.FAILED`. A call that only read (`file_read`, `search_code`, `git status`, `git diff`, …) still moves on as before. This also holds when the loop throws after such a tool ran (a network error, a timeout, a bad reply). `git_operations` changes nothing only for `status`, `diff`, `log`, `show`, `rev-parse` and `ls-files`; `branch` and `fetch` move local refs, so they count as changes here, though the autonomy gate grades them as reads. A tool the gate denied never ran, so it is not counted. A timeout inside the API (HttpClient's own) is a failed call with a record, not an aborted request. The single-shot mediated path (`MediatedLlmText`) stops its fallback the same way and names the tools in its error (`Tamma.Api/Services/Agents/ToolChangeRisk.cs`, `InlineToolLoopRunner.cs`, `ManagedAgent.cs`, `Tamma.Activities/LlmCall/CallLlmInlineActivity.cs`, `MediatedLlmText.cs`, `LlmCallWorkflow.cs`).
   - **Workspace-only changes are handed over when the provider runs out** (port of tamma-desktop #621). When every tool that may have changed something stayed inside the workspace (`file_write` and its aliases, `run_tests` with the project's own test command and a plain project or filter, and local `git_operations` such as `commit` or `branch`), and the call stopped because the provider's limit was used up (`QUOTA_EXHAUSTED`) or its model is not available (HTTP 404), the call is not held: the API sets `handover`, a record of the attempt, and emits `AGENT.FAILOVER.HANDED_OVER` (failure code, tools, changed files, step count) before `AGENT.RUN.FAILED`. The record names the files it wrote and each tool call (at most 64); a call that may change something also keeps the first line of its redacted result (a read's output is file content, so it is never kept). A tool with no executor never ran and is not recorded. The engine moves to the next provider and sends it the same prompt, unchanged, with the records of the earlier attempts added after it, so the person's words and the work done so far both reach it. Anything that may reach outside (`shell_execute`, `git push`, `run_tests` given a `command` or a project or filter with shell characters, an unknown tool or git subcommand) still holds the call, as does any other failure (a 5xx, a timeout, a throw) and an attempt with no record. The Actions runner path (Claude Code in GitHub Actions) already pushes partial work and waits for a re-run on a used-up limit, so it needs no hand-over. The single-shot mediated path (`MediatedLlmText`) hands over the same way: each later provider in its fallback walk gets the prompt with every record so far (`ToolAttempt.cs`, `ToolChangeRisk.ReachesOutside`, `ManagedAgent.cs`, `CallLlmInlineActivity.WithHandover`, `LlmCallWorkflow.Handovers`, `MediatedLlmText.Next`).
9. **Call Succeeded?** (line 607). No → **Build Failure Output** (line 612, "All providers in the chain failed" with the per-attempt diagnostics; when an attempt failed after a tool that may have changed something, the message instead names those tools and says to check the result).
10. **Set Outputs** (line 612).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `agentRole` (or `role`) | string | Role |
| `action` | string | Action; selects the prompt template |
| `variables` | dictionary | Template variables |
| `enableTools` | bool | Optional. `false` turns tools off even when the prompt turns them on; `true` or missing lets the prompt decide. A caller cannot turn on tools the prompt has off. |
| `toolLoopConfig` | string | Optional tool loop settings |
| `taskPrompt` (or `prompt`), `context` | string | Fallback prompt when no template applies |
| `sessionId` | string | Correlation |
| `tenantId` | string | Sent as `X-Tenant-Id` |
| `documentType`, `issueId` | string | Passed to the API for metering and audit |
| `repository` | string | Optional. The run's repository, `owner/repo`. The API pins `git_read` to it; without it no repository tool is offered. `document-lifecycle` passes its own `repository` input. |
| `conventions` | string | Legacy conventions |
| `InputJson` | string | Legacy shape; also carries provider chain, tool names and budget cap |

## Outputs

| Output | Description |
|--------|-------------|
| `success` | `true` when a provider answered |
| `workflowOutput` | Full result with diagnostics |
| `llmResponse` | The normalized reply |
| `providerUsed` | Provider that answered |
| `costUsd`, `tokensUsed` | Usage |
| `toolLoopTokens`, `toolLoopTurns`, `toolLoopExhausted` | Tool loop usage |
| `contentValidation` | Content check result |

**Model fields.** Each model field is one of three kinds, and none is filled from another: **requested** (`modelRequested`, the caller's override), **resolved** (`modelResolved`, what Tamma asked the provider for; it prices the call) and **reported** (`modelReported`, what the provider said ran). `modelUsed` in `workflowOutput`, and `model` on each attempt's diagnostic, mean reported: when the provider did not say, they are empty and the model that ran is unknown. Diagnostics count such calls under an "unknown" model. A failed run still returns `modelRequested`. The SaaS chat proxy (`/api/v1/llm/chat`) answers `model` = the resolved model (OpenAI clients need one), plus `modelResolved` and `modelReported` (null when the provider did not say).

## Dispatches

None. Each attempt is an HTTP call to the Tamma API.

## Events

None of its own. The API records the call. After each attempt, Record Diagnostics also reports the provider's health to the API (port of tamma-desktop #630): every failure, with its code, HTTP status and the next provider in the chain, and successes at most once a minute per tenant and provider. The API's shared breaker and the Orchestrator's provider news come from these reports (see [Orchestrator Agent](Orchestrator-Agent)).

## Known gaps

- Retries happen at once, with no backoff delay (the retry loop has no delay step).
- The chain skips a provider by this run's own breaker state only (line 84). The tenant's shared breaker, fed by the health reports, is shown and told to people but does not skip a provider here.
- The spend cap is read only from `InputJson`. Typed callers cannot set one here.

---

_See also: [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
