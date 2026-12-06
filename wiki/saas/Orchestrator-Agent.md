# Orchestrator Agent

Each tenant has one Orchestrator Agent (`Tamma.Api/Services/Orchestrator/OrchestratorAgentInstance.cs`). It reads one inbox and answers four kinds of message: acceptance requests, escalations, guidance questions from workflows, and chat from tenant users. Every answer and every tool call is an event on the tenant's stream.

## The inbox

- Escalations, guidance questions and chat run one at a time, in order.
- An acceptance turn runs off the inbox loop, so a long acceptance never holds an escalation or a guidance question behind it. Acceptance turns still run one at a time. An acceptance item is acknowledged when its turn finishes; one that fails stays unacknowledged and is delivered again.
- The acceptance turn works on a copy of the conversation. Its new messages are added to the conversation when it ends.

## When the model changes

The Orchestrator's provider or model can change through `ORCHESTRATOR.CONFIG.UPDATED` or the config resolver's fallback. Before the first turn on the new model, the agent builds a handoff and puts it at the top of the conversation, after the system prompt. It holds, in this order:

1. The context (the stream bootstrap: accepted plans, open work).
2. The conversation history (kept in the session as it was).
3. A fresh snapshot of recent `ORCHESTRATOR.`, `APPROVAL.`, `ESCALATION.`, `DOCUMENT.` and `TASK.` events.
4. Each open dispatched workflow: its Elsa status (where it is) and the task it was started with.
5. Each open assignment (`TASK.ASSIGNED` with no `TASK.COMPLETED` for the same document).

The handoff says nothing was restarted, and that the model should continue each open item and answer any waiting message. It is sized to the new model's session budget. A finished workflow is left out; a workflow whose status cannot be read is listed as unknown. Every user chat gets the same handoff. A new user chat always starts with the stream bootstrap.

The agent records `ORCHESTRATOR.SESSION.HANDED_OFF` with `fromModel`, `toModel`, `openWorkflows`, `openAssignments`, `userChats` and `chars`.

After a restart the agent starts with the bootstrap only. It does not know the earlier model, so it records no handoff.

## Events

| Event | When | Tags and data |
|---|---|---|
| `ORCHESTRATOR.TOOL.INVOKED` | Each tool call | Tags gain `workflowInstanceId` and `documentId` when the call names one |
| `ORCHESTRATOR.WORKFLOW.DISPATCHED` | `workflow_control` started a workflow | Tag `workflowInstanceId`; data `workflowName`, `initialTask` (the dispatch input, up to 4000 characters), `correlationId` |
| `ORCHESTRATOR.SESSION.HANDED_OFF` | First turn on a new provider or model | See above |

A new model finds everything about one dispatched workflow by its `workflowInstanceId` tag.

## Known gaps

- After a restart on a different model, no handoff is built; the new model sees the bootstrap only.
- If the handoff cannot be built (an event or status read throws), the turn runs without it and a warning is logged.
- Open workflows are found from `ORCHESTRATOR.WORKFLOW.DISPATCHED`, so a workflow dispatched before this event existed is not listed.
