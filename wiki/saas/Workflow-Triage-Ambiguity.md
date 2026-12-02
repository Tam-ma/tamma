# Workflow: Triage Ambiguity

**Definition ID:** `triage-ambiguity`
**Class:** `TriageAmbiguityWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TriageAmbiguityWorkflow.cs`

## Purpose

A thin step of [Triage Item Cycle](Workflow-Triage-Item-Cycle). It checks how clear the issue is and asks questions only when it is unclear.

## Steps

```
Score  (ambiguity-scoring)
  ├─ clear ─────────────────────────────────────────► clear
  └─ unclear
       ├─ issue → Ask (clarifying-questions, waits)
       │            ├─ answered ─────────────────────► clarified
       │            └─ no answer → note on issue ────► assumed
       └─ alert (nowhere to ask) → carry on as written ► assumed
```

- [Ambiguity Scoring](Workflow-Ambiguity-Scoring) gives `proceed` or `clarify`.
- [Clarifying Questions](Workflow-Clarifying-Questions) posts the questions on the issue and waits for a reply.
- When nobody answers, triage does not stop. It takes the issue as written, posts a short note saying so, and adds an `assumption` field to the requirement the decision reads.

## Inputs

| Input | Description |
|---|---|
| `repository` | `owner/repo` |
| `itemJson` | The item JSON |
| `issueId` | Item key (`owner/repo#N`) |
| `contextJson` | Triage findings |
| `tenantId` | Tenant id |

## Outputs

| Output | Description |
|---|---|
| `outcome` | `clear`, `clarified`, `assumed` or `failed` |
| `requirementJson` | The item JSON the decision reads: with `clarifiedRequirement` or `assumption` added when relevant |

---

_See also: [Triage Item Cycle](Workflow-Triage-Item-Cycle) | [Workflows Index](Workflows)_
