# Workflow: Status Answer

| | |
|---|---|
| **Definition ID** | `status-answer` |
| **Class** | `StatusAnswerWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/StatusAnswerWorkflow.cs` |
| **Started by** | A person, from chat or the tenant start endpoint. Chat itself answers status questions with `StatusAnswerService`, which runs the same steps in the API |
| **Waits** | Never. It never asks the person anything |

## Purpose

Answers "is D15 done?", "what's waiting on me?", "did we decide X?" or "why did the run stop?" from live sources read for this question, never from memory. Every statement has a link to what it was read from. What is not found is said: "not found in event store, PRs".

## Which messages count

`StatusQuestionRouter` reads the message word by word, in English and Arabic. The message must ask about the work: a work noun ("the PR", "the build", "the project") or an id (`D15`, `#42`, `acme/shop#12`, `TAM-42`, `wf-99`). Requests ("…, can you fix it?") and questions about code ("is this function ready?") stay with the Orchestrator. When unsure it says no: a missed status question still gets a normal reply.

A status question needs no Orchestrator agent, so it is answered while the agent is offline.

## Steps

1. **Classify.** What the question names (PR, issue, run, repository or other words), the part it asks for (waiting, done, next, failed or all) and its language.
2. **Gather** (read-only). The newest 500 events without chat and tool-call traffic, plus events of the run or number named; live run state; pull requests; tracker item; documents and decisions; the person's approvals and chats. Records that do not name the subject are dropped.
3. **Reconcile.** One fact per subject. A live source beats a document or PR body. A direct read of a PR beats events about it. Otherwise the newest wins.
4. **Answer.** Done, Waiting (and on whom), What comes next, Other activity. At most 12 items each, with the rest counted. Sources that were not read are listed. States, people and documents are named in plain words ("Waiting for review", "Plan, written by the developer"), never codes. An Arabic question gets an Arabic answer.
5. **Claims check** (computed, no model). Every statement must cite a source read in this run. If one does not, gather runs again, at most 3 times; then the fixed-format answer is used.
6. **Fix stale.** A PR body that still says "awaiting approval" after the live state is final. In chat it gets a note with the live state, only when the person can change that repository; the workflow only flags it.

The limits, the event families left out and the forbidden actions are in `StatusAnswerPolicy`, used by the chat path and the workflow.

## Privacy

A person sees events that are theirs, or that name a repository they can read. Another member's events, and events that name neither, are left out. A work item follows the tracker's own rule. Its creator and its assignee always see it. Everyone else sees it when they can read the repository its project is linked to; a project without a repository is open to the whole organization. If that repository is unknown, or the check fails, only the creator and the assignee see it. Only a member who can read that repository can be made the assignee (any member, in a project without one). A hidden item is not found by link or in any tracker list, board, count or change. A run id is looked up only when the person can read one of that run's events. An agent's question is shown only to people who may answer it. Text from records is redacted, and cut to 300 characters in the answer and 40,000 on a source page.

## Source links

Every source in a chat answer is a link the person can open.

| Source | Opens |
|--------|-------|
| Event, document, run, work item | The dashboard page `/sources/{kind}/{id}` |
| Approval | The person's task, pending or already decided (`/tasks?session=…`) |
| Chat | The conversation (`/chat?conversation=…`) |
| Pull request, issue | Its page on GitHub or GitLab |

The source page shows:

- what the source is, its status in words, and when the thing itself last changed (left out when that is not known), in the person's own date format and as time passed;
- its content: a document's text, an event's details, a work item's description, or the newest 20 steps of a run;
- links to the issue, pull request, run or work item it belongs to, where there is one;
- a way back to the conversation it was opened from.

In a document only states, roles and types are put in words. Everything else, such as a branch or a variable name, is shown as stored. The value of a field named like a credential (`apiKey`, `password`, `token`) is never shown, whatever it holds, and text is redacted before it is put in words.

The API keeps the raw values (`state`, `waitingOn`) next to the words (`stateText`).

The source page reads the record again through `GET /api/chat/sources/{kind}/{id}`, with the same checks as the answer itself. A link is not a permission: a record the person can't see and one that doesn't exist get the same "not found". A document is checked against its own repository; one that names no repository is open to every member, as in the documents API.

The chat turns only `http` and `https` addresses into links. On the dashboard's own address only the pages above become links; anything else stays plain text. A link to another site shows its real address, not a name.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `question` | string | The question |
| `repository`, `issueId`, `pullRequestNumber`, `workflowInstanceId` | | Optional: what the question is about |
| `tenantId`, `initiatedBy`, `conversationId` | string | The tenant, the person asking and the conversation |

## Outputs

| Output | Description |
|--------|-------------|
| `runId` | This answer's id |
| `status` | `completed` |
| `answer` | The reply |
| `claimsVerified` | Whether every statement cited a source read in this run |
| `gatherAttempts` | How often the sources were read |
| `staleArtifactsJson`, `staleFixesJson` | Stale documents found, and what was done |

## Events

The chat path saves these after the reply is sent: `STATUS.ANSWER.STARTED`, `STATUS.ANSWER.GATHERED`, `STATUS.ANSWER.CLAIM_CHECK.PASSED` / `FAILED`, `STATUS.ANSWER.STALE.FLAGGED` / `FIXED` and `STATUS.ANSWER.COMPLETED`. The last one records `engineMs` (time outside the steps' own work, target 0) and `stepWorkMs`.
