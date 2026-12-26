# How to build and document a flow

For everyone who designs, builds, changes or documents a Tamma flow, in any repository.

A flow is built in full detail and shown in full detail. **The page and the engine show the same steps:**
what is drawn is what runs. A page is made from the flow's file, never written by hand next to it.

The file format, versions and the store are in
[`apps/tamma-elsa/flows/brain/README.md`](../../apps/tamma-elsa/flows/brain/README.md). This guide says what belongs in the file.

> The real flows are not in this repository. Examples here are made up. Never paste a real flow, prompt or page link into a public issue,
> pull request or document.

## 1. Build the flow

### One thing per step

A step is an action, a check, a gate, a call of another flow, or an end. If you need "and" to say what it does, it is two steps.

| Its own step | Example |
|---|---|
| An AI call or agent turn | Draft the questions |
| Checking what the AI returned | Check the questions' form |
| Saving something | Save the answers |
| Deciding who may do something | Check who may answer |
| Showing something to a person | Show the questions |
| Waiting for an answer | Wait for the answers |
| A tool Tamma gives the agent | Read the issue |
| Calling another flow | Review the document |
| Starting, and ending | Start, End |

- **A coding tool's own tools are not steps.** Reading, searching, editing and shell commands inside Claude Code, Codex and the like belong to the
  agent's one step. Only tools given through Tamma are steps.
- **Never merge steps to make a map look smaller.** Move them into a sub-flow (below).
- **Two gates for different reasons are the same gate with another parameter**, not two kinds of gate.
- Each step is its own activity in the flow's file, of a general kind such as "check" or "wait". It doesn't need its own class in the code. Routes are real connections.
  Nothing important hides in a script, a prompt or one large activity.
- The order is in the connections. Don't rely on the order of the list.

### What each step needs

| Field | What to write |
|---|---|
| Id | Stable and lowercase, such as `check_question_form`. Changing it is a major version. |
| Name | Starts with a verb, at most about 36 characters, plain words |
| Description | One or two sentences: what it does and why it is there |
| Done by | Tamma, the orchestrator, a role, or the person |
| AI call | Yes or no |
| Inputs and outputs | Name, type and meaning |
| Outcomes | Every way out, by name. Each one has a route. |
| What stays on the computer | Which text the step keeps on the computer |

Design each step so that the server needs only ids, codes, counts, hashes, order and times. Don't send it what a person or an AI wrote.

A called flow gets only four kinds of value: an **id** in a fixed format, a **code** from the flow's own list, a **count**, or a **hash**.

### Entry, end and routes

- One start. If a run can continue later, the start decides where, and there is a route to each place.
- Every end says how it ended: done, stopped by the person, or could not go on.
- Every outcome leads somewhere. A route label says what happened ("needs changes"), not what it is called in the code.
- A loop that runs by itself has a budget. When it is used up, the orchestrator decides if it may, otherwise the person. The run is not just ended.
  A loop in which a person asks for changes each time has no limit.
- One step is open at a time in a run. Work at the same time is several called flows, not parallel branches.
- A flow's step limit must cover its longest normal path, loops included: each step done on the computer is one trip to the server.

### Failures

No failure goes straight to the end.

1. A temporary error: wait and try again, 10 s, 30 s, 1, 3 and 5 minutes. After 20 minutes in all (the default), go to point 5.
2. An account that is used up: Desktop takes the next one at once. The flow hears of it only when none is left, and then asks.
   All accounts busy is not a failure: the run waits for a free one.
3. A missing tool: call the flow for missing tools.
4. A step that changes something: check first whether it already happened, then repeat it.
5. Still failing: the orchestrator, then the person. The person can continue or stop.

Use the shared recovery flow. Don't build your own.

### Waiting and continuing

- Waiting for a person has no time limit. Write "no limit" in the file; don't rely on the default.
- After a crash or restart the run goes on at the same step. A finished step is never repeated. The step that was open can run again,
  which is why a step that changes something checks first.
- Cancelling reaches the flow that is open, at any depth.
- When the run can't go on right away:
  - **The run is gone on the server:** the app says it expired and offers to run it again.
  - **The server can't be reached:** keep trying. The run isn't gone.
  - **The run needs a newer server version:** it waits untouched and goes on after the upgrade.
- It never goes on locally without saying so.

### Sub-flows

- A sub-flow is a flow of its own: awaited, with named inputs and outcomes.
- Split by purpose: "Ask the open questions", not "Part 2". Above about 12 to 15 steps, look for a split. A simple straight flow can be longer.
- The same work in several flows is one shared flow with parameters. Seven reviewers are one reviewer flow with the role as a parameter.
- Flows must not call each other in a circle, and must fit the engine's depth limit.
- Pin each sub-flow in `requires.flows`.

### Who decides

- Name the person, the orchestrator or a role. Don't write "Tamma" when it is the orchestrator.
- Whether the orchestrator may answer or approve comes from the action levels, not from the flow. An answer to a requirements question goes to the person by default.
- Steps name roles, never a provider or a model.
- Prompts are in the prompt store, not in the flow.

## 2. Document the flow

### The map

- **One level per map.** A sub-flow is one box with its name and number of steps. Clicking it opens its own map; a path at the top leads back.
  Never draw a sub-flow's steps inside the map that calls it.
- **Lines go around boxes**, never through them or on top of each other. Each line has its own point on the box and its own space for its label.
- The normal way runs from top to bottom.
- Use the shared viewer (`packages/workflow-viewer`). Don't draw a map by hand or build another viewer.
  One level per map and routed lines are being added to it (December 2026). Until they are in, ask the flows team for the page builder.

| Looks like | Means |
|---|---|
| Blue outline | Opens a flow of its own |
| Grey outline | A step; click it to read about it |
| Green outline, no fill, `from: …` | Where this part is entered from |
| Pink outline, no fill, `to: …` | Where it goes next |
| Orange line | Goes back to an earlier step |

Always say it in words too; colour alone is not enough.

- **Failure routes are not drawn at first.** The page says so, and links to the recovery flow. Each step's details list all its ways out, these too.

### The page

In this order:

1. Name, and one sentence on what the flow is for.
2. Whether it is a design or already runs. Never let a design look like something that runs.
3. The map, with the details of the chosen step below it.
4. **Flows this one uses**: name, number of steps, what it does, and which step calls it.
   Work this out from the calls in the files, directly or through a sub-flow. A flow that only belongs to the same topic is not listed.
5. Decisions for the owner, if there are any: problem, example, options, and your pick first.

Write plain English. No internal ids, class names or codes on the page. Count steps from the file, and say what a number counts.

### In Lawh

- A page is a **draft** until it needs the owner's answer, then **in review**.
- Update the same page. Keep each decision's key and wording; changing them asks the owner again.
- Never ask again what is already settled.

## 3. Example

"Publish a note", made up. The main map has three boxes:

```
Write the note ──draft ready──▶ Get approval ──approved──▶ Publish
      ▲                              │
      └──────── needs changes ───────┘
```

"Get approval" opened:

```
from: Write the note
   │ draft ready
   ▼
Check who may approve ──orchestrator may──▶ Orchestrator checks the note ──approved──▶ to: Publish
   │ person only                                   │ unsure
   ▼                                               │
Show the note to the person ◀──────────────────────┘
   ▼
Wait for the decision ──approve──▶ Check the note is unchanged ──unchanged──▶ to: Publish
   │ change                              │ changed: back to "Show the note to the person"
   ▼
Save what should change ──saved──▶ to: Write the note
```

**Wrong:** one step "Handle approval" that checks, shows, waits and saves. When it fails, nobody can see where, and a restart repeats all of it.

One step in full:

| Field | Value |
|---|---|
| Id | `check_note_unchanged` |
| Name | Check the note is unchanged |
| Description | Compares the note's hash with the one the person approved, so an edit made while waiting isn't published unseen. |
| Done by | Tamma |
| AI call | No |
| Inputs | `approvedHash` (hash): the approved note |
| Outputs | `unchanged` (yes or no) |
| Outcomes | `unchanged` → Publish; `changed` → Show the note to the person |
| Stays on the computer | The note itself |

## 4. Before you call it done

**The file**
- [ ] Every step does one thing and has all fields from the table above.
- [ ] Every outcome has a route; every step can be reached; every path comes to an end.
- [ ] No failure goes straight to the end. Every loop that runs by itself has a budget.
- [ ] No circle between flows; the depth fits the engine.
- [ ] No text of a person or an AI in anything the server stores.

**The engine**
- [ ] Ran in the flow runner to its normal end, and through every other end.
- [ ] Passed the kill tests in CI in every sub-flow: goes on at the right step and repeats no finished step. The flow runner keeps everything in
      memory, so it can't show this.
- [ ] Answered, cancelled and continued inside a nested flow, in the same tests.
- [ ] Reviewed by a model that didn't write it.

**The page**
- [ ] Made from the same file version that runs.
- [ ] Every step is on exactly one map, and every route is on a map or in the step's details.
- [ ] No line through a box, no label on a box or on another label.
- [ ] Only flows that are really called are listed.
- [ ] Looked at on desktop and phone, dark and light.

Something the rules don't cover: if people using the app would notice it, ask the owner. Otherwise decide, and list it in the pull request.

## 5. What the engine can't do yet

This guide describes the target, and older flows don't follow all of it yet. The table lists engine gaps that matter when you build a flow;
it isn't a full list. State on 26 December 2026; whoever closes a gap removes its row.

| Topic | Today | Target |
|---|---|---|
| Each step its own activity | Catalog flows keep their steps in one spec that a few general activities work through | One activity per step. Rebuilding such a flow means new files, not only a new page. |
| Waiting without a limit | An approval without "no limit" ends after 1 hour; a run without news from the computer after 24 hours | No limit |
| Retry pauses | Built in the engine for steps that only read; not live yet, the app has to support it too | Built in, for steps that only read first |
| Check before repeating a change | Built in the engine behind its capability; not live yet, the gateway and app have to support it too | Every step that changes something |
| A kill inside a nested flow | Not proven | Proven at every depth |
| Depth | 3 levels | Enough for the deepest real path, checked before a flow is published |
| Values for a called flow | Fixed text | The four kinds above |
| "Expired, run it again" | Not built | In the app |

Cancelling through all levels, fixed versions of sub-flows, and finishing on the version a run started with work today.
