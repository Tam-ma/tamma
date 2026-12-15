# Workflow: Issue Triage

**Definition ID:** `issue-triage`
**Class:** `IssueTriageWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/IssueTriageWorkflow.cs`

## Purpose

The Issue Triage workflow fetches **untriaged items** (GitHub issues, Dependabot alerts, CodeQL alerts) and dispatches a **singleton triage cycle** for each one. The per-item processing (context → ambiguity → decision → split → labels) is handled by the `TriageItemCycleWorkflow` sub-workflow, which runs as a singleton — Elsa queues dispatches so items are triaged sequentially without overloading LLM resources.

**Dependabot alerts are not triaged.** They leave the item list and start [Dependency Updates](Workflow-Dependency-Updates) (mode `security`, fire and forget): one run per critical alert, which gets its own pull request, and one run for all other alerts together, which adds to the open dependency pull request. CodeQL alerts stay in triage. The alert fetch reads the engine route's `{dependabot, codeScanning}` answer and the platform's raw alert JSON (`FetchUntriagedItemsActivity.ParseDependabotAlerts`).

## Triggers

- **ADL Orchestrator** -- Dispatched when the orchestrator detects `NeedsTriage` outcome
- **GitHub webhook** -- `issues.opened` event
- **Manual dispatch** -- Via ELSA Studio or API

## Flow Diagram

```
+----------------------------+
| Fetch Untriaged Items      |
| (issues + Dependabot +     |
|  CodeQL alerts)            |
+-----------+----------------+
            |
            v
+----------------------------+
| Has Items?                 |
+---+--------------------+---+
   YES                    NO
    |                      |
    v                      v
+----------------------------+   +------------------+
| Extract Current Item       |   | Report Complete  |
+-----------+----------------+   +--------+---------+
            |                             |
            v                             v
+----------------------------+   +------------------+
| Dispatch Triage Cycle      |   | Finish           |
| (fire & forget, singleton) |   +------------------+
+-----------+----------------+
            |
            v
+----------------------------+
| Next Item                  |
+-----------+----------------+
            |
            v
+----------------------------+
| More Items?                |
+---+--------------------+---+
   YES                    NO
    |                      |
    +-- (loop back to      +-- Report Complete
        Extract Current        → Finish
        Item)
```

## Sub-Workflows

### Triage Item Cycle (singleton)

**Definition ID:** `triage-item-cycle`

Triages one item at a time: mark `tamma:triaging` → context → ambiguity → decision → split → `tamma:` labels → unmark. Triage never starts work. See [Triage Item Cycle](Workflow-Triage-Item-Cycle).

| Step | Workflow |
|---|---|
| Context | [Triage Context Gathering](Workflow-Triage-Context-Gathering) |
| Ambiguity | [Triage Ambiguity](Workflow-Triage-Ambiguity) (wraps [Ambiguity Scoring](Workflow-Ambiguity-Scoring) and [Clarifying Questions](Workflow-Clarifying-Questions)) |
| Decision | [Triage PO Decision](Workflow-Triage-PO-Decision) (4-role panel inside the `TriageDecision` lifecycle) |
| Split | [Triage Split](Workflow-Triage-Split) (wraps [Issue Decomposition](Workflow-Issue-Decomposition)) |

Desktop runs the same steps in the brain cell: [Desktop Triage](/desktop/workflows/desktop-triage).

### Which items are triaged

An item is skipped when it already has a `tamma:` kind label and a `tamma:` automation label, or is marked `tamma:triaging`, `tamma:needs-human` or `tamma:error`. Labels people set are hints only. When the repository has an enabled [Tech-Debt Triage](Workflow-Tech-Debt-Triage) schedule, an issue labelled `tech-debt` or `known-issue` is also skipped: it belongs to that sweep, so the two never triage one issue twice. Without that schedule (or if the schedules can't be read), these issues are triaged here like any other.

## Concurrency Model

```
IssueTriageWorkflow          TriageItemCycleWorkflow (singleton)
┌──────────────┐             ┌──────────────────────┐
│ Fetch 5 items│             │ Item 1: context →    │
│ Dispatch #1  │──f&f──────→ │   ... → labels       │
│ Dispatch #2  │──f&f──┐     │                      │
│ Dispatch #3  │──f&f──┤     └──────────────────────┘
│ Dispatch #4  │──f&f──┤          ↓ (queued)
│ Dispatch #5  │──f&f──┤     ┌──────────────────────┐
│ Report Done  │       ├────→│ Item 2: context →    │
└──────────────┘       │     │   ... → labels       │
                       │     └──────────────────────┘
                       │          ↓ (queued)
                       └───→ Items 3, 4, 5 ...
```

The triage workflow completes quickly (just dispatches). The actual work is serialized by the singleton constraint on `triage-item-cycle`. Each LLM call within the cycle self-throttles via budget and concurrency guards.

## Inputs

| Input | Type | Default | Description |
|-------|------|---------|-------------|
| `repository` | string | required | Repository identifier (owner/repo) |

## Variables

| Variable | Type | Description |
|----------|------|-------------|
| `ItemsJson` | string | JSON array of untriaged items |
| `TotalItems` | int | Count of items to process |
| `CurrentItemIndex` | int | Current loop index |

---

_See also: [ADL Orchestrator](Workflow-ADL-Orchestrator) | [Triage Item Cycle](Workflow-Triage-Item-Cycle) | [Workflows Index](Workflows)_
