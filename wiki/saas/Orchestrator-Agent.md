# Orchestrator Agent

Each tenant has one Orchestrator Agent (`Tamma.Api/Services/Orchestrator/OrchestratorAgentInstance.cs`). It reads one inbox and answers five kinds of message: acceptance requests, escalations, runner agents' questions for a person, provider problems, and chat from tenant users. Every answer and every tool call is an event on the tenant's stream.

## The inbox

- Escalations and chat run one at a time, in order.
- Acceptance turns run on one worker beside the inbox loop, in the order they arrive, so a long acceptance never holds an escalation behind it. An acceptance item is acknowledged when its turn finishes; one that fails stays unacknowledged and is delivered again.
- The acceptance turn works on a copy of the conversation. Its new messages are added to the conversation when it ends. It reads the config again under the turn lock, so it runs on the current model.
- When the agent stops (idle eviction or shutdown), it waits for a running acceptance turn to finish. While a turn runs, the agent does not count as idle.

## Escalations

An escalation is decided with the stored prompt `orchestrator/decide-escalation` (a tenant can override it). It gets the escalation's id, issue, outcome and lineage. If the prompt cannot be read, nothing is decided and the escalation is delivered again.

The reply is one flat JSON object: `routing` `disposition` (`disposition` is `resolved`, `overridden` or `abandoned`, `note` optional) or `routing` `assign-to-role` (`roleWire`, `basis`), each with a `reasoningSummary`. Each field appears once, is text, and belongs to that shape. Any other reply, and any reply of a turn that failed for a reason that lasts, closes nothing: the escalation goes to the admins, and the reason is in a log warning and in `refusedReply` on the `ORCHESTRATOR.DECISION.MADE` event.

## An agent's question for a person

A runner agent's question (`agent-question`, sent when a task parks on it, see [Agent Dispatch](Agent-Dispatch)) is routed by rule, with no model call: it goes to the main chat of each admin or owner who can see the repository. Each chat turn of such a person then carries their open questions for that turn only (from the stream, at most 5, each as a JSON string in a marked block), so their answer re-runs the held step through `workflow_control` `resume` with `agentRun`, as that person. Only an admin or owner chatting answers (a member or viewer cannot); the Orchestrator never answers for a person. The routing runs under the turn lock, as every other turn.

## Provider problems are told in the chat

Port of tamma-desktop #630. The engine reports every provider call to `POST /api/providers/health/providers/{key}/failure` or `/success` (ordinary successes at most once a minute per tenant and provider), with the failure code, HTTP status and the next provider in the chain. `ProviderProblemReporter` (`Tamma.Api/Services/Providers`) decides what is news:

- out of usage (`quota`) and a refused key (HTTP 401/403, or no usable key) at once;
- any other failure only when it opens the provider's breaker (not responding);
- the provider working again, only when its last told problem is still open.

Each piece of news is one `PROVIDER.PROBLEM.REPORTED` or `PROVIDER.PROBLEM.CLEARED` event and one `provider-problem` message to the Orchestrator. The same problem is told once however many calls hit it. The Orchestrator tells it by rule, with no model call, in the main chat of each admin and owner (one provider-news conversation per person), and says what it does about it: "anthropic is out of usage; I'll use openai meanwhile.", "…, and no other provider in the chain is ready, so work waits until it's back.", "anthropic is back and ready again." It records `ORCHESTRATOR.DECISION.MADE` (kind `provider_problem`). There is no banner. `GET /api/providers/health/providers` carries each provider's open problem, for the dashboard's provider-health control in the top bar (a check when every provider can take work, otherwise a warning with the count, and a list of every provider).

## A weak or too-small model stops the turn

An Orchestrator turn never runs on a weak model nobody named, nor on one the conversation does not fit (port of tamma-desktop #540, same rules as the [LLM call](Workflow-LLM-Call)). The turn fails before any provider call with `WEAKER_MODEL_ONLY` or `CONTEXT_TOO_SMALL` and a message that says how to go on: name the model in the Orchestrator config or the provider settings, or add a stronger provider. Such an acceptance turn escalates to a person; it is never retried on that model by itself. A model the tenant set for the Orchestrator (not the shipped default), or for the provider, always runs (`ToolLoopTurnRunner.cs`).

## When the model changes

The Orchestrator's provider or model can change through `ORCHESTRATOR.CONFIG.UPDATED` or the config resolver's fallback. Before the first turn on the new model, the agent builds a handoff and puts it at the top of the conversation, after the system prompt. It holds, in this order:

1. The context (the stream bootstrap: accepted plans, open work).
2. The conversation history (kept in the session as it was).
3. A fresh snapshot of recent `ORCHESTRATOR.`, `APPROVAL.`, `ESCALATION.`, `DOCUMENT.` and `TASK.` events.
4. Each open dispatched workflow (the newest 20): its Elsa status, current activity and variables (where it is), and the task it was started with. Statuses are read in parallel, each for at most 3 seconds.
5. Each open assignment: its latest `TASK.ASSIGNED` is newer than its latest `TASK.COMPLETED`, by document, or by issue when it has no document. A document completed and then routed again is open again.

The handoff says nothing was restarted, and that the model should continue each open item and answer any waiting message. It is sized to the new model's session budget: every open item's line is always listed first, and the context and events are cut before any open item. A finished workflow is left out; a workflow whose status cannot be read in time is listed as unknown. Values that look like credentials are redacted.

Each user chat gets its own handoff on its next turn, because a chat user may be allowed to see less than the tenant. An open item in a repository the user can read (the same repository-access check the chat's tools make) gets its full entry: where it is, its initial task, the assignment. Any other item, and one whose repository is not known, is left out; so is a run the person may not read. A chat handoff has no context and no tenant events. Dispatch records carry the workflow's `repository` for this; an assignment's repository comes from its `repo` tag, its `repoKey`, or its issue id. A new user chat starts with the recent events that person may read.

In a person's chat, everything the agent reads is checked against that person's repository access before the model gets it: the recent events a chat starts with, documents, events, logs, workflow runs, issues and Git. The repository comes from the stored record, not from the tool call. A document or run the person may not read is answered as one that does not exist. Three cases for a document:

- **Its repository is known** (saved with the document, or named by its issue id or its event): people who may read that repository. If several are named, the person must be able to read all of them.
- **It has no repository**: every member of the organization.
- **It can't be told** (nothing recorded says which one, or that there is none; or the id was made from a repository name that can't be read back): admins and owners.

A run belongs to the repository in its own start record (`CHAT.WORKFLOW.INITIATED` or `ORCHESTRATOR.WORKFLOW.DISPATCHED`, by run id). A run started by a GitHub event, a schedule or the main loop has no such record: then the person must be able to read every repository its own events name, and when they name none, or one can't be told, it is for admins and owners. So are events with no repository and provider diagnostics. A decision needs a stored document. If access cannot be checked, nothing is read.

When a person's repository access changes, their chat session starts afresh on the next message: the recent events, the handoff and the tool results are read again. The messages they see in the chat stay. Credentials in events and logs are masked before the model reads them, and a tool that fails says so in fixed words.

The agent records `ORCHESTRATOR.SESSION.HANDED_OFF` with `fromModel`, `toModel`, `openWorkflows`, `openAssignments`, `userChats` and `chars`. If the handoff cannot be built, it records `ORCHESTRATOR.SESSION.HANDOFF_FAILED` (`fromModel`, `toModel`, `error`), the turn runs without it, and the next turn tries again.

`ORCHESTRATOR.SESSION.STARTED` and `REHYDRATED` record the model the agent last ran on (`modelKey`). After an idle eviction or a restart, the agent reads it back, so a model change made while it was not running is still handed over on its first turn.

## What a model may start

`workflow_control` `dispatch` starts only the workflows in a fixed list (`ModelStartableWorkflows`), and only with the inputs listed for each. The list is frozen: it can't be changed while the server runs. This applies to a chat user's turn and to the Orchestrator's own acceptance and escalation turns. Anything else fails closed:

- A workflow not in the list is refused with a plain message naming the ones that can be started. A person starts others from the Tamma UI.
- A dispatch with any input not in the list is refused whole: nothing starts, and the message names every refused input and the inputs the workflow does accept.
- An `input` that is there but is not a JSON object (text, a list, a number) is refused. It is never dropped, so a workflow does not start without what the model meant to pass.
- For chat, every refusal is recorded as `CHAT.WORKFLOW.REFUSED` (`reason`, and `rejectedInputKeys` for refused inputs). This includes the early ones: no acting user, no workflow name, an `input` that is not an object, and a server without the chat start service.
- Policy is never settable, whatever the list says: rules (`*RulesJson`, the panel and reviewer inputs), `require*Approval`, autonomy, providers and models, tool opt-ins, configuration, the lifecycle's own wiring (`documentType`, `producer*`, the review and delivery workflow ids), and identity (`sessionId`, `botAssignee`, `juniorId`).
- `tenantId` and `repository` are set by the server. A chat dispatch uses the repository the user is checked against. The Orchestrator's own dispatch has to name one (`repo`), and its tenant must be allowed to use it.
- An `issueId` must name an issue in that repository (`owner/repo#N`, N a positive whole number); any other is refused.
- An `issueNumber` must be a positive whole number sent as a JSON number (not text) that fits a 32-bit int. `single-issue-cycle` needs one: without it the cycle would pick its own issue.
- A model can't hand a workflow its own copy of an issue where the workflow would trust that copy's labels as triage. `single-issue-cycle` takes only the issue number and fetches the issue itself, and `triage-item-cycle` (which takes only an item) is not on the list.
- A model can't change which issues the autonomous loop picks up: `issueLabels` (and any `*labels` input) is the tenant's setting.

| Workflow | Inputs a model may set |
|---|---|
| `single-issue-cycle` | `issueNumber` (required), `baseBranch` |
| `issue-triage` | none |
| `issue-decomposition` | `issueId`, `issueNumber`, `issueTitle`, `workItemJson`, `findings` |
| `plan-generation` | `issueId`, `issueNumber`, `workItemJson`, `poSummary` |
| `research` | `issueId`, `issueNumber`, `topic`, `workItemJson` |
| `design-proposal` | `issueId`, `issueNumber`, `requirement`, `constraints`, `conventions` |
| `adr-authoring` | `issueId`, `issueNumber`, `workItemJson`, `decisionContext`, `audience` |
| `backlog-prioritization` | `backlogScope`, `itemsJson` |
| `adl-orchestrator` | `baseBranch` |

Not on the list: `triage-item-cycle` (it trusts the item it is given), `emergency-rollback` and `incident-response` (they act on production), `mentorship` (not tied to a repository, and it takes a user id), the document lifecycle and every other internal workflow.

## Events

| Event | When | Tags and data |
|---|---|---|
| `ORCHESTRATOR.TOOL.INVOKED` | Each tool call | Tags gain `workflowInstanceId` and `documentId` when a successful call names one (plain ids of up to 64 characters) |
| `ORCHESTRATOR.WORKFLOW.DISPATCHED` | `workflow_control` started a workflow; recorded before `TOOL.INVOKED` | Tag `workflowInstanceId`; data `workflowName`, `repository`, `initialTask` (the dispatch input, or the whole arguments when there is none, credentials redacted, up to 4000 characters), `correlationId` |
| `ORCHESTRATOR.DECISION.MADE` (kinds `acceptance`, `escalation`, `chat`) | The Orchestrator decided, assigned or answered | `reason`, one fixed code: `model-decision`, `reply-refused`, `turn-failed`, `assignment-refused`, `spend-cap-reached`, `chat-reply`, `status-answer`, or the rule that decided (such as `human-required`). `decisionId`: the request it decided, which has the saved reason. `transcript`: the id of the turn's transcript (when kept). Tag `repository`: the issue's repository, for acceptance and escalation. The model's own words are never in the event |
| `ORCHESTRATOR.DECISION.MADE` (kind `agent_question`) | A runner agent's question was routed | Routing `person` (sent to the main chat) or `unrouted` (nobody can be asked); tag `correlationId` = the agent session |
| `ORCHESTRATOR.SESSION.HANDED_OFF` | First turn on a new provider or model | See above |
| `ORCHESTRATOR.SESSION.HANDOFF_FAILED` | The handoff could not be built | See above |

### Why it decided so

The short reason of an acceptance or escalation decision is saved in the organization's database, on the request it decided (`channel_outbox`: `DecisionKind`, `DecisionReasoning`, `DecisionAppliedAt`). It is saved before the decision takes effect and shown once it did. Each revision round is its own request, so it has its own reason. When someone else answered first, no reason is kept. This needs no setting. Secrets and personal data are masked first, and at most 2000 characters are kept.

People see it in the status answer and its source page, on the task it was given to (`orchestratorReason` in `GET /api/tasks`) and in the work item's timeline (`orchestratorReason` in `GET /api/work-items/{id}/timeline`), each only for whoever may see that document or issue. When nothing was saved they read "No reason was saved for this decision." It is in the account export (`orchestratorDecisions`) and is deleted with the organization's data. A status answer is a chat message, so a reason it quotes is also in that person's chat history.

The full reply and the model's note are only in the transcript, which is kept when the organization turned transcripts on (`PUT /api/v1/compliance/transcripts/policy`) and is part of the account export (`llmTranscripts`, by `correlationId`). `ESCALATION.RESOLVED` and `APPROVAL.PROVIDED` follow the same rule: a person's note or feedback is in the event, the Orchestrator's is not. When it asks for a revision, the reviser gets its instructions, masked. When its turn fails, the reason is a fixed sentence with a code, never the provider's text. A failed chat turn is answered with fixed words that say what the person can do: "Try again." for a failure that may pass (an error answer, no connection, an empty answer, a prompt store that cannot be read), and who can fix one that lasts (an admin checks the provider's key or account, the model, or the prompt). An answer that never came or cannot be read is a failed turn too, so chat still gets a reply.

An acceptance or escalation turn that failed for a reason that may pass decides nothing: no decision, no event and no assignment, and the inbox delivers the item again about 30 seconds later, until it is decided. This also holds for the turn after a refused assignment. A failure that lasts (key, account, billing, used-up limit, refused model or request, budget, all steps used without an answer) goes to a person with the fixed reason. `OrchestratorTurnFailure` marks each code as one or the other.

A new model finds everything about one dispatched workflow by its `workflowInstanceId` tag.

## Known gaps

- The daily spend cap is checked before each acceptance turn, and one other turn may run beside it, so the cap can be passed by one turn.
- Open workflows are found from `ORCHESTRATOR.WORKFLOW.DISPATCHED`, so a workflow dispatched before this event existed is not listed.
