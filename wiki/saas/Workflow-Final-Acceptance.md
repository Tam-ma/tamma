---
title: "Workflow: Final Acceptance"
---

**Definition ID:** `final-acceptance`
**Class:** `FinalAcceptanceWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/FinalAcceptanceWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Acceptance/FinalAcceptance.cs`

## Purpose

Final acceptance checks that the delivered change does what the issue asked, criterion by criterion, before anything is delivered. The [Single Issue Cycle](Workflow-Single-Issue-Cycle) runs it after the [Code Review Panel](Workflow-Code-Review-Panel) approves and before the pull request is marked ready for the merge gate. [Split Parent Acceptance](Workflow-Split-Parent-Acceptance) runs it on a split parent once all its children are closed. Tamma Desktop runs the same check as the `accept` stage of the [Desktop Issue Cycle](../desktop/Workflow-Desktop-Issue-Cycle).

It checks two lists:

- **The acceptance criteria written at triage** (`AC-n`, the accepted `acceptance-criteria` document). It never invents, adds, splits or rewords criteria. An issue with no criteria goes to a person.
- **What the person asked for, item by item** (`ASK-n`, `Tamma.Core/Acceptance/AskedItems.cs`). The items are built from the person's own words, with no model involved: the issue body's list items (or its sentences when it has no list), then each sentence of their answers to the clarifying questions. Headings, questions, fenced code and answers that leave the choice to Tamma ("I don't know", "your call") are not items. The same words always give the same items. An item is checked even when no criterion covers it, so a goal that triage's criteria or the clarified requirement left out still blocks acceptance until it is built.

## Flow

```
Read accepted acceptance criteria, triage decision, findings
  -> Has acceptance criteria?
       |-- no  -> Emit ACCEPTANCE.CRITERIA.MISSING -> record needs-human ("triage wrote no criteria")
       '-- yes -> Read-only run supported?
                    |-- no  -> record needs-human (a person checks the criteria)
                    '-- yes -> tester / verify-acceptance (read-only review run on the PR branch)
                                 |-- no usable result -> Emit ACCEPTANCE.VERIFIED.FAILED -> decision = error
                                 '-- result -> Emit ACCEPTANCE.VERIFIED.SUCCESS (counts)
                                      -> product_owner / review-acceptance (llm-call): accept | gaps | unsure
                                      -> guard -> Emit ACCEPTANCE.DECIDED.*
                                      -> record on the issue (comment + one label)
                                           |-- write failed -> Emit ACCEPTANCE.RECORDED.FAILED -> decision = error
                                           '-- written      -> Emit ACCEPTANCE.RECORDED.SUCCESS
                                                -> unsure and every criterion met? -> wait for the issue author
                                                     "/tamma accept" -> record accepted -> decision = accept
                                                     no matching author command in time -> needs_human
```

## Steps

| Step | Role / action | What it does |
|------|---------------|--------------|
| Read inputs | — | Reads the accepted `acceptance-criteria`, `triage-decision` and `findings` documents for the issue |
| Verify | `tester` / `verify-acceptance` | A read-only review run of the Tamma runner (`task=review`). The runner puts the branch diff in the prompt. For every criterion and asked item: `met`, `unmet` or `untested`, with evidence. An asked item that the change, its docs or its tests call out of scope or not supported is `unmet`. An entry the tester did not report counts as `untested`; a result for any other id is dropped |
| Exact strings | — (runner) | A quoted string that a criterion or asked item tells the program to show, print, return or otherwise produce (up to 200 characters) is sent to the verify run as `exactStrings`. A string the request names as what shows something else is not one: "`npm run calc` must keep showing the same value" (an active output word after the string with its own object) names a command, while "`Saved` is shown" or "`Saved` should display under the grid" still asks for `Saved`. "exactly" marks a string only before it in its own sentence (a `;` ends one) or right after it (port of tamma-desktop #627). In the run's last step, after the review's result is uploaded and with no secret, the runner finds the string written in the lines the change added outside tests. Asked items are read as the person wrote them, and a quote wrapped onto two lines is one line; at most 50 strings are sent. It changes one character at the first, last and an inner point, one at a time, and runs the project's tests. A test that passed before must fail each time, and the test command must exit with a failure on its own (not a timeout or a kill) with no build, parse or collection error in its output (runner 1.18.0+). A string not proven this way makes its entry `unmet` ("Not shown exact: add an enabled test that asserts the produced output equals or contains …"), whatever the tester said. A verdict is reused (runner 1.17.0+): the API sends the last `AGENT_RUN.EXACT_STRING.CHECKED` verdict for the string on the same issue, and the runner keeps a proven or not-proven verdict without running tests only for the same change (runner 1.18.0+: the same test command and the same whole diff from the merge base) and while every file holding the string is unchanged (same paths, same content hashes, at most 50 files). The runner writes only regular files inside the checkout; a test run that swaps the file for a link stops the check. A string the code builds at run time (runner 1.24.0+, port of tamma-desktop #627: formula text a row delete rewrites) has no literal in the code, so the runner changes the expected value of an assertion in the change's added test lines instead, the same way; only an expected value counts (not an input, an `expected` constant or a stub in the same test, and not a fixture, mock, data or helper file), and the check records `in_tests`, which a reused verdict keeps. Top-level `fixtures/` and `testutils/`, `test_helpers/`, `test-support/` folders are test data, and places never overlap. A comment in the code and a prose document (`.md`, `.rst`, `.adoc`) are never places. Strings are picked from the request, never from the code |
| Decide | `product_owner` / `review-acceptance` | Gets the request, the triage context, the criteria and the tester's results. Answers `accept`, `gaps` (with what is missing per criterion) or `unsure`. The answer is the JSON object at the end of the reply, or the last complete ```` ```json ```` block (text after that block is ignored). Text after the answer outside a fence makes it unreadable |
| Guard | — | `accept` only when the product owner accepts **and** the tester reported 0 `unmet` and 0 `untested`. Every `unmet` or `untested` criterion or asked item is a gap. Gaps with no revision budget left, `unsure`, or an unreadable answer become `needs_human`. So do gaps that name exactly the criteria and asked items the last round was sent back to fix (port of tamma-desktop #505): the detail lists them and says "the same work is still open after the last repair round", and no further round is spent on them. A round that fixed one and opened another gets another round |
| Record | — | Comments on the issue with the per-criterion table and the gaps, adds one label and removes the other two |
| Author reply | — | When the product owner is unsure and the verifier found every criterion met, waits for the issue author to reply with `/tamma accept` as a standalone command. The wait ends after `FinalAcceptance:ReplyTimeoutMinutes` (default 3 days) |

## Labels

| Decision | Label |
|----------|-------|
| accept | `tamma:accepted` |
| gaps | `tamma:acceptance-gaps` |
| needs_human | `tamma:needs-human` |

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | The issue |
| `branchName`, `baseBranch` | string | The PR branch and the branch it targets |
| `authorModel` | string | Optional. The model that wrote the change; the verify run uses a different one (see [Code Review Panel](Workflow-Code-Review-Panel)) |
| `prNumber`, `prUrl` | int, string | The pull request |
| `workItemJson` | string | The original request |
| `requestAnswers` | string | Optional. The person's answers to the clarifying questions, as `clarifying-questions` returned them. They are added to the request the verifier and product owner read, and their sentences become asked items |
| `conventions` | string | Repository conventions |
| `tenantId` | string | Owning tenant |
| `testResults` | string | What CI said (passed, or did not run) |
| `canRevise` | bool | Whether the cycle's revision budget has a round left |
| `reviewedSha` | string | Commit named by the code review panel, when available |
| `round` | int | The rework round. Each workflow run starts a fresh verifier session |
| `previousGapsJson` | string | Optional. The gaps the last acceptance round sent back to implement (`[{criterionId, missing}]`). The cycle passes its last acceptance's gaps |
| `diffNote` | string | Optional. Replaces the diff in the verifier's prompt. Split Parent Acceptance uses it: the children are already merged, so the verifier checks the base branch |

## Outputs

| Output | Description |
|--------|-------------|
| `decision` | `accept`, `gaps`, `needs_human` or `error` |
| `detail` | Plain-language reason |
| `gapsJson` | `[{criterionId, missing}]` |
| `criteria`, `met`, `unmet`, `untested` | Counts (`criteria` includes the asked items) |
| `headSha` | The commit the verifier checked |
| `recorded` | Whether the result is on the issue. The cycle routes only recorded results |

## What the cycle does with it

- **accept** → marks the PR ready → merge gate.
- **gaps** → one coding run (`task=fix`) with the gap list as its plan, then CI, the security scan, the review panel and final acceptance run again. Gaps spend the cycle's one code revision budget (2 rounds), shared with review rework.
- **needs_human** → reports `needsHuman`. The comment and label are already on the issue.
- **error** → the cycle fails loudly. Nothing is delivered.

## Events

`ACCEPTANCE.CRITERIA.MISSING`, `ACCEPTANCE.VERIFIED.SUCCESS` / `ACCEPTANCE.VERIFIED.FAILED` (counts: criteria, asked, met, unmet, untested; the person's words are never in the event), `ACCEPTANCE.DECIDED.ACCEPTED` / `ACCEPTANCE.DECIDED.GAPS` / `ACCEPTANCE.DECIDED.NEEDS_HUMAN`, `ACCEPTANCE.RECORDED.SUCCESS` / `ACCEPTANCE.RECORDED.FAILED`. The verify run also records one `AGENT_RUN.EXACT_STRING.CHECKED` per exact string, by id (`ASK-2.1`), never the string: `success` when proven, `error` when not proven or not written in the added code, `partial` when the tests could not run.

## Planning note

Epic 41's Story 41-15 (acceptance verification) is closed as delivered by this workflow. The story planned a separate binding that rewrote the `tester` / `verify-acceptance` prompt to the `review` document format; that would have broken this workflow, which reads the prompt's met / unmet / untested reply. The story file (`docs/stories/epic-41/story-41-15/`) maps each of its acceptance criteria to the code and tests here. This workflow does not store its result as a `review` document; the events above, the issue comment and the label are the record.

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) | [Desktop Issue Cycle](../desktop/Workflow-Desktop-Issue-Cycle) | [Code Review Panel](Workflow-Code-Review-Panel) | [Workflows Index](Workflows)_
