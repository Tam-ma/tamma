# Workflow: Document Lifecycle

| | |
|---|---|
| **Definition ID** | `document-lifecycle` |
| **Class** | `DocumentLifecycleWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DocumentLifecycleWorkflow.cs` |
| **Logic** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/Helpers/DocumentLifecycleHelper.cs` |
| **Started by** | Every document-producing binding, waiting for completion: [ADR Authoring](Workflow-ADR-Authoring), [Acceptance Criteria Authoring](Workflow-Acceptance-Criteria-Authoring), [Ambiguity Scoring](Workflow-Ambiguity-Scoring), [Backlog Prioritization](Workflow-Backlog-Prioritization), [Clarifying Questions](Workflow-Clarifying-Questions) (twice), [Debug Diagnosis](Workflow-Debug-Diagnosis), [Design Proposal](Workflow-Design-Proposal), [Diff Review](Workflow-Diff-Review), [Exploratory Test Charter](Workflow-Exploratory-Charter), [Issue Decomposition](Workflow-Issue-Decomposition), [Plan Generation](Workflow-Plan-Generation), [Research](Workflow-Research), [Standup Synthesis](Workflow-Standup-Synthesis), [Task Creation](Workflow-Task-Creation), [Test Case Creation](Workflow-Test-Case-Creation), [Test Plan Authoring](Workflow-Test-Plan-Authoring), [Threat Modeling](Workflow-Threat-Model), [Triage Context Gathering](Workflow-Triage-Context-Gathering), [Triage PO Decision](Workflow-Triage-PO-Decision) |
| **Waits** | `WaitForDocumentDecisionActivity` at the accept stage. No timeout. |

Line references without a path point into the source file above.

## Purpose

One lifecycle for every typed document (plan, review, test spec, diagnosis, and so on): **produce → validate (with bounded repair) → review → revise (bounded) → accept**. The caller says which role and action produce the document and which type it is. The graph only routes; the decisions are in `DocumentLifecycleHelper`.

See [How work documents are reviewed](Document-Lifecycle) for the idea behind it.

## Steps

1. **Init** (line 242). Reads the inputs, resolves the acceptance rules, and starts a decision session.
2. **Compute Re-Entry Position** (line 314), **Re-Entry Read OK?** (line 330) and **Apply Re-Entry** (line 349). Checks the document store for this issue and type. If the store cannot be read, **Record Re-Entry Read Failure** (line 335) ends the run with status `failed`, an empty outcome, and the store's error in the `error` output; nothing is produced, and nothing is escalated to a person. After a crash the run continues where it was:
   - already accepted → emit `DOCUMENT.REENTERED` and finish as accepted (no second `DOCUMENT.ACCEPTED`);
   - at review → skip to review;
   - at accept → wait for the decision again;
   - a revision to validate → validate;
   - otherwise produce.

   A run rebuilt while waiting in a revision round keeps that round, so its acceptance request keeps its own message id and is not dropped as a repeat of an earlier round's request. (The events tag the round from zero; the rebuild reads it as a revision counted from one.) A run with no tenant cannot read the document store: the API refuses the read (403, or 404 `no_active_tenant`). It then runs fresh and ends on the same `request-undelivered` escalation as a run without re-entry, instead of faulting with empty outputs. A tenant run whose read fails still fails loud.
3. **Produce** (line 427). Dispatches [LLM Call](Workflow-LLM-Call) with `agentRole = producerRole`, `action = producerAction` and the producer variables. Tools are off by default. A binding can pass `producerEnableTools = true`; even then the producer gets tools only when its template (or the tenant's override of it) also allows them, because `llm-call` requires both. The repair and revise calls follow the same rule. Five bindings opt in, because their producer reads the repository: [Triage Context Gathering](Workflow-Triage-Context-Gathering) (`triage-context-scan`), [Debug Diagnosis](Workflow-Debug-Diagnosis) (`debug-rootcause`), [Plan Generation](Workflow-Plan-Generation) (`plan-system-design`), [Task Creation](Workflow-Task-Creation) (`create-tasks`) and [Test Case Creation](Workflow-Test-Case-Creation) (`write-tests`). `ProducerToolsOptInTests` pins that list, and reads the source so an opt-in can only be the literal `true`. With tools off the API offers the model no tools at all, so the agent's own tool list does not apply. Emits `DOCUMENT.PRODUCED.SUCCESS` or `.FAILED`.
4. **Validate Draft** (line 468). Runs the document type's validator (with `validationContextJson` when given). A failed or unparseable produce counts as a validation failure (`PRODUCE_FAILED`). Emits `DOCUMENT.VALIDATED.*`.
   - Invalid and repair budget left → **Dispatch Repair** (line 547, LLM Call with the violations in the feedback variable) → validate again.
   - Invalid and no budget left → escalate `validation-exhausted`. The invalid draft is not persisted (the store refuses an invalid document).
5. **Ambiguity Check** (line 575). If the document is an ambiguity assessment, or the caller passed `ambiguityScore`, a score at or above the threshold (default 0.7) escalates `ambiguity-above-threshold`.
6. **Review**. Emits `DOCUMENT.REVIEW_REQUESTED`, dispatches the review workflow (default [Document Review](Workflow-Document-Review), line 601) with the work item the producer was given (`workItemJson`, else `itemJson`; `DocumentLifecycleHelper.ReadWorkItem`), then emits `DOCUMENT.REVIEWED`. The review routes:
   - `Approve` → accept stage;
   - `RequestChanges` or `NeedsDiscussion` with rounds left → **Revise** (emit `DOCUMENT.REVISION_STARTED`, dispatch LLM Call, line 704) → validate again;
   - no rounds left → escalate `rounds-exhausted`;
   - unreadable review → escalate `review-undecidable`.
7. **Accept**.
   - **Build Acceptance Request** (line 729).
   - **Persist Waiting**. Saves the draft, in review, before anyone is asked about it, because a decision needs a stored document. The later save of the same document only moves its status and event. If the save fails, nobody is asked and the run escalates as `delivery-failed`. A run with no tenant can't save; it goes on and escalates as `request-undelivered`.
   - When `deliveryWorkflowDefinitionId` is set and this is the first entry to accept, **Dispatch Delivery** (line 813). Only [Design Proposal Delivery](Workflow-Design-Proposal-Delivery) uses this. A failed or missing delivery result escalates as `delivery-failed` before the acceptance request is published.
   - **Publish Acceptance Request** (line 758). Sends the request to the engine channel for the run's tenant (on the message and in the `X-Tenant-Id` header), and reports whether it was delivered. The message id is built from the tenant, the decision session and the round, so sending the same request again (a re-entry, a retry, or a resend after a lost response) keeps one outbox row and wakes the Orchestrator only when that row is new; a revision round is a new request. (The row itself is sent again to a client that reconnects before acknowledging it, so the Orchestrator can see the same request more than once; that is why its answers name their round.) A send counts as delivered only when the API answers with its enqueue reply (`{"ok": true, ...}`); any other answer, even a 200 such as a proxy page, counts as not reaching the API. If the API cannot be reached (a connection failure, a 5xx, or no enqueue reply), the send is tried 3 times in all; a refusal (4xx) is not retried. The request goes to its own route, `POST /api/engine/channel/outbox/acceptance-request`, with its own action, `effect:engine.channel-outbox.acceptance-request`. That action is machinery: no autonomy level blocks it, because it asks for a decision and the Orchestrator's acceptance guardrails govern the decision. The route accepts an acceptance request and nothing else (any other kind gets 400, and so does an acceptance-request message with no request inside, on either route). Every other engine message (a task assignment, guidance, an agent question) still goes to `POST /api/engine/channel/outbox`, whose action `effect:engine.channel-outbox.enqueue` keeps its level, 75. Just before sending, the step marks the gate as expected (see the next step).
   - **Wait For Document Decision** (line 770). If the request was not delivered (the channel refused or could not be reached, or the run has no tenant), the wait does not start: it emits `APPROVAL.REQUEST.FAILED` with the reason and its kind (`data.failure`: `no-tenant`, `refused`, `unreachable` or `publisher-error`), and the run escalates as `request-undelivered`. Nobody can answer a request they never received. Otherwise it suspends until `POST /elsa/api/documents/decision/resume` supplies a decision (`Accept`, `RequestRevision`, `Reject`, `Escalate`). A decider cannot claim the reasons only the wait may give: an escalation with reason `request-undelivered` or `decision-expired` arriving on the resume route is read as `acceptor-judgment`. The bookmark name includes the tenant, so one tenant cannot resume another's gate. The acceptance request is published one step before this gate stores its bookmark, and the Orchestrator's rule-only answers (a pre-gate escalation, the daily spend cap) can arrive in that gap. So when no gate is waiting yet, the resume endpoint first waits up to 5 seconds for it (`DocumentDecisionResumeEndpoint.GateWait`). How answers are handled (`EarlyDocumentDecisions`):
     - **The first answer wins.** Before anything resumes the gate, the endpoint saves the answer in Elsa's key-value store (the runtime database's `KeyValuePairs` table, shared by every engine process). It does this under a lock per gate (a PostgreSQL advisory lock in production). Only the saved answer is ever delivered. The same answer again gets 202; a different one gets 409 `another_answer_received`. The API reports that 409 as "already answered" to the Orchestrator, and as 409 on `POST /api/documents/decisions/{sessionId}/resume`.
     - **An early answer is kept.** If the gate is not stored yet but its request was just published (the publish step marks the gate as expected), the endpoint answers 202 with `kept: true`. When the gate is stored, `ReconcileEarlyDocumentDecisionHandler` queues the resume with the saved answer.
     - **A saved answer is not lost when a process stops.** It is removed only when the gate is answered, expires or escalates; publishing the same request again keeps it. Every minute, `EarlyDocumentDecisionSweep` queues the resume again for any saved answer whose gate is stored and still waiting. This covers a process that stopped after saving and before resuming.
     - **An answer can name its round.** Every revision round waits on the same gate, because parent workflows (design, ADL and others) answer by the session they started. The Orchestrator sends the round of the request it answers (`AcceptanceRequest.RoundsUsed`); the REST body may send `round`. The engine refuses such an answer with 404 when the gate is waiting on another round, so a repeat of round 0's answer during round 1 decides nothing.
     - **What this does not promise:**
       - The resume can be attempted more than once: directly by the endpoint, by the handler, and again by the sweep. Only the first attempt finds the gate, because its bookmark is used up on the first resume. Later attempts do nothing.
       - Answers that do not name their round are not checked against it: the Orchestrator hub's `SubmitDecision`, the chat tool, the design and ADL resume routes, and REST calls without `round`. A repeat of an earlier round's answer from one of these can still decide a later round.
       - If the key-value store or the lock cannot be reached, the resume call fails and the caller must try again. If the publish step cannot mark the gate as expected (logged), an answer that arrives before the gate is stored gets 404, as before this change.
       - If clearing fails after a gate is answered (logged), a later repeat can be acknowledged with 202 although it decides nothing. The answer left behind is never delivered to a later round: each saved answer records the round it was given for, it is offered only while the gate waits on that round, and the next round's request removes it.
       - Marks and saved answers for a run that ends without answering, expiring or escalating its gate (for example a cancelled run) stay in the store.
   - **Apply Guardrails** (line 840). Can only pass the decision through or turn it into an escalation: accepting a review that is not `Approve` or has a blocking issue escalates; `Reject` from the orchestrator channel escalates (reject is human-only); a revision past the round budget escalates. An accept that does not come from a person (the `orchestrator` or `api` channel) escalates when the document type says only a person may accept this document, whatever the autonomy level (see *Documents only a person may accept* below).
   - Accept → `DOCUMENT.ACCEPTED`; reject → `DOCUMENT.REJECTED`; revision → back to step 6's revise; otherwise `DOCUMENT.ESCALATED`.
8. **Persist** the final document and **Set Outputs** (line 1007). The accepted, rejected and revised saves fail the run if the document store refuses them. The escalated save does not: an escalation must reach a person even when the store cannot be reached (a run with no tenant gets 403, or the API is down). Then the run still ends `escalated` with its outcome, keeps the draft and lineage in `documentJson` and `lifecycleResult` so they can be saved later, and says what went wrong in `persistError`.

Defaults (`apps/tamma-elsa/src/Tamma.Core/Documents/Policy/AcceptanceDefaults.cs:36`): 2 repair attempts, 2 revision rounds, ambiguity threshold 0.7.

## The reviewer avoids the author's provider

A review never goes back to the provider that produced the work when another one can do it (port of Desktop #503).

- The lifecycle passes the provider that wrote the draft under review to `document-review` as `avoidProvider`: `providerUsed` from the last produce, repair or revise `llm-call` that returned a draft. A draft loaded on re-entry has no known author, so nothing is avoided and nothing is recorded for its review. A custom review workflow (`reviewWorkflowDefinitionId`) gets `avoidProvider` too and must pass it on to use it. `document-review` passes it to the single reviewer or to every panel member, and each reviewer's `llm-call` gets it too.
- That `llm-call` builds the reviewer's chain: the reviewer role's provider chain (its agent config, then `Llm:DefaultProviderChain`, filtered by the allowlist), then the other providers the tenant can call (`GET /api/engine/llm/usable-providers`: the tenant's own keys, and the platform's keys where the tenant may use them), with the author's provider last. So a role whose chain names only the author's provider still gets reviewed by another provider the tenant has set up.
- The tenant's list only adds providers. A provider in the role's chain stays even when the list doesn't name it. Not listed: a platform key set only in configuration, providers that need no key (local models), and a key with no active version. Added providers are tried in name order, after the role's chain; the order carries no preference. When the list can't be read (any failure), the role's chain is used as it is. Only a reviewer's call reads the list.
- Each reviewer call writes `REVIEW.REVIEWER_PROVIDER.RECORDED`: `authorProvider`, `reviewerProvider`, `reviewerModel`, `providerChain`, `independent`, `independence` (`cross_provider`, `same_provider`, `weak_fallback` or `review_failed`), `weakModel`, `sameProviderFallback`, `reviewFailed` and `otherProviderInChain`. A review on the author's provider is a `warning` row; so is a review on a weak model (`weak_fallback`, port of tamma-desktop #540: independence is never bought with a weak model, so it is never `independent`, whatever its provider); a review where every provider failed is an `error` row. `providerChain` is the order the chain is tried from (including the tenant's added providers), not the providers actually called.
- Code reviews on the Actions runner use a different model rather than a different provider, because the runner has one provider today. See [Code Review Panel](Workflow-Code-Review-Panel).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `documentType` | string | Document type key, for example `plan`, `diagnosis` |
| `producerRole` (or `agentRole`) | string | Role for the produce, repair and revise calls |
| `producerAction` (or `action`) | string | Action for those calls |
| `producerVariablesJson` | string | Prompt variables |
| `producerEnableTools` | bool | Optional; default `false`. `true` lets the producer use tools when its template also allows them. |
| `feedbackVariableName` | string | Variable that carries repair and revise notes |
| `issueId`, `correlationId` | string | Anchors for the store and events |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules; defaults when empty. Always gets the shipped acceptor floor at the dial it states |
| `ambiguityScore` | number | Optional score from an accepted ambiguity assessment |
| `validationContextJson` | string | Optional context for cross-document checks |
| `reviewWorkflowDefinitionId` | string | Optional; default `document-review` |
| `deliveryWorkflowDefinitionId`, `repository`, `issueNumber` | | Optional pre-accept delivery |
| `documentRepository` | string | Optional. Full name (`owner/repo`) of the repository the document is about, saved with the document and its events; empty when it has none. Without it, `repository` counts. A caller that passes neither key leaves it unknown, and only admins and owners read the document |
| `sessionId`, `parentDocumentId` | | Optional |

## Outputs

| Output | Description |
|--------|-------------|
| `status` | `pending` while waiting for a decision, then `accepted`, `rejected` or `escalated` |
| `outcome` | For `escalated`: `validation-exhausted`, `ambiguity-above-threshold`, `rounds-exhausted`, `review-undecidable`, `delivery-failed`, `decision-expired` or `request-undelivered` |
| `documentId` | Final document id |
| `lifecycleResult` | Result with lineage (all drafts and reviews) |
| `documentJson` | Payload of the final document |
| `persistError` | Empty, unless the escalated document could not be saved (the draft is still in `documentJson`) |
| `decisionNotes` | The decider's notes |
| `sessionId` | Decision session id |
| `error` | Why a `failed` run failed (the store's error); empty otherwise |
| `parentDocumentId` | The parent of the run's final document; empty when it has none or the run ended before any document |
| `reEntryStage` | The re-entry stage: `produce`, `validate`, `review`, `accept` or `complete`. It is `complete` only when this run's own read of the store found the document already accepted, so a caller uses it to tell a document accepted in this run from one that was already accepted. A revision re-routes it to `validate`, so the other values are not where the run started |

## Dispatches

| Child | When |
|-------|------|
| [LLM Call](Workflow-LLM-Call) | Produce, repair, revise (`producerRole` / `producerAction`) |
| [Document Review](Workflow-Document-Review) (or the given review workflow) | Each review |
| The given delivery workflow | Before the first accept request |

## Events

`DOCUMENT.PRODUCED.SUCCESS/FAILED`, `DOCUMENT.VALIDATED.SUCCESS/FAILED`, `DOCUMENT.REVIEW_REQUESTED`, `DOCUMENT.REVIEWED`, `DOCUMENT.REVISION_STARTED`, `DOCUMENT.ACCEPTED`, `DOCUMENT.REJECTED`, `DOCUMENT.ESCALATED`, `DOCUMENT.REENTERED` (`apps/tamma-elsa/src/Tamma.Activities/Documents/DocumentEvents.cs:28`). The decision gate emits `APPROVAL.REQUESTED` and `APPROVAL.PROVIDED`.

## Pending decisions

The decision gate stays suspended until a decision arrives. It emits `APPROVAL.REMINDER.SENT` on a durable timer, using `Documents:DecisionReminderMinutes` (24 hours by default) for the first reminder. Reminders back off up to seven days.

---

_See also: [How work documents are reviewed](Document-Lifecycle) · [Document Review](Workflow-Document-Review) · [LLM Call](Workflow-LLM-Call) · [Workflows](Workflows)_

## Documents only a person may accept

Some documents must never be accepted by an automated decider. Two things can require a person, and either one is enough:

1. **The document type's rule over the body.** A type opts in by declaring a rule (`IRequiresHumanAcceptance`); `HumanAcceptance` reads the body and says whether a person is required. This holds at every autonomy level.
   - **Threat model** (`threat-model`): a person is required when any threat has high or critical risk left after its mitigation, or has no mitigation. An escalation note in the document is not a mitigation. The rule trusts the mitigations and risk levels the body states; it does not check them against the code.
   - **Unreadable body:** if a type has a rule but its body cannot be read (no threats list, a threat with no id or risk, a risk outside low/medium/high/critical), a person is required. The guard fails closed.
   - **Other types** have no body rule.
2. **The resolved acceptance rules' `acceptorRequirement: human`** (code `acceptor_requirement_human`). The shipped floor sets it while the dial is below the type's catalog level: below 45 for `design` and `threat-model`, below 95 for `sprint-plan`, and below each other type's level too. A per-type rule may set it explicitly. The engine applies the same floor to every rules body: its shipped defaults at the default dial, and a supplied `acceptanceRulesJson` at the dial that body states. A supplied body arrives as workflow input, which a model can write, so it can't be told apart from a forged one. As a result, a tenant's explicit per-type `any` no longer lowers the acceptor below the catalog level.

Where it is enforced:

1. **The orchestrator** checks both before it asks the model anything. If a person is required, it emits `DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED` (reason, `code`, threat ids, role, document id, autonomy level) and assigns the decision to a role: the type rule's role (`security` for a threat model), else the rules' reviewer role. If no one in that role can take it, it escalates with reason `human-required`.
2. **The lifecycle's Apply Guardrails** is the backstop. An accept on the `orchestrator` or `api` channel is turned into an escalation (reason `human-required`; the run ends escalated with outcome `review-undecidable`). An accept from a person (`user` channel) goes through.
3. **The chat assistant cannot accept.** Its `workflow_control` tool submits request-revision, reject and escalate for the user, but never accept: the model's words are not the person's action. It replies `needs_person_in_ui`, and the person accepts in the UI.
4. **A model cannot set the rules.** The `workflow_control` tool starts only listed workflows with only their listed inputs, for a chat user's turn and for the orchestrator's own turns alike. Rules inputs are never listed, so a dispatch carrying `acceptanceRulesJson` is refused whole and the refusal names it (see *What a model may start* in [Orchestrator Agent](Orchestrator-Agent)). The document lifecycle can't be started directly. The lifecycle then uses the system defaults with the shipped floor. The floor alone can't stop a body that also states a high dial; the input check is what does.

**The role is routing, not permission.** The role only decides who is asked. Any person's accept on the `user` channel stands; the guard does not check the decider's role.
