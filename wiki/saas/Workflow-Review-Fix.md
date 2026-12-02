---
title: "Workflow: Review Fix"
---

**Definition ID:** `review-fix`
**Class:** `ReviewFixWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ReviewFixWorkflow.cs`

## Purpose

The Review Fix workflow analyzes PR review comments and generates proposed fixes. It fetches the review comments with `AnalyzeReviewActivity`, decides which are actionable, and dispatches the LLM Call workflow (role `developer`, action `address-review-comments`) to generate fixes. All review text is sanitized with `SecurityHelpers.SanitizeForPrompt()` before it goes into the prompt. After a round of fixes it checks that every actionable comment was addressed, and updates the code index.

Nothing in the repository starts this workflow today. `ApplyReviewFixesActivity` parses the model response into a fix record. The model dispatch has tools off, and the activity does not write, commit, or push file changes.

## Flow Diagram

The interactive diagram on this page at wiki.tamma.dev is generated from the workflow source, so it always shows the current nodes and edges. The text below is the short version.

```
Seed outputs (success = false) -> Read Inputs -> Analyze Review
   |-- Error -> REVIEW_FIX analyze failed -> success = false
   '-- Done  -> Has actionable comments?
                  |-- no  -> success = true (nothing to fix)
                  '-- yes -> next round (at most 3)
                               |-- over the limit -> REVIEW_FIX.ESCALATED -> success = false
                               '-- within it      -> Generate fixes (llm-call)
                                      |-- failed -> success = false
                                      '-- ok     -> Apply fixes
                                            |-- error / nothing applied -> success = false
                                            '-- applied -> Update code index -> Every comment addressed?
                                                              |-- yes -> REVIEW_FIX.VERIFIED.SUCCESS -> success = true
                                                              '-- no  -> REVIEW_FIX.VERIFIED.FAILED
                                                                         -> keep only the comments left -> next round
```

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | Repository identifier (owner/repo) |
| `prNumber` | int | Pull request number |
| `branchName` | string | Branch to apply fixes to |

## Variables

| Variable | Type | Description |
|----------|------|-------------|
| `HasActionable` | bool | Whether actionable review comments were found |
| `AnalysisJson` | string | Review analysis JSON |
| `FixesApplied` | bool | Whether AI fixes were applied |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `success` | bool | `true` only when every actionable comment got an applied fix (verified per round; unaddressed comments are retried up to 3 rounds, then the run escalates and returns `false`) |
| `hasComments` | bool | Whether actionable review comments were found |
| `fixesApplied` | bool | Whether AI fixes were applied |

## Verification

After a round of fixes, the workflow checks the round against the review analysis. Every actionable review comment must have an applied fix: a fix on the same file that names the same line or quotes the comment. A bare "the file was touched" counts only when that file has exactly one comment, so one fix cannot clear every comment on a file.

- All comments addressed: `REVIEW_FIX.VERIFIED.SUCCESS`, and the run succeeds.
- Some comments left: `REVIEW_FIX.VERIFIED.FAILED`, and the next round works only on what is left.
- After 3 rounds with comments still left: `REVIEW_FIX.ESCALATED`, and the run returns `success = false`.

The check matches the reported fixes to the comments. It does not verify changes in the checkout or run tests. For that reason the [Single Issue Cycle](Workflow-Single-Issue-Cycle) does not start a fix round after a review that requests changes; it hands the issue to a person.

## Key Details

- `AnalyzeReviewActivity` fetches PR review comments and determines if any are actionable
- Fix generation dispatches the LLM Call workflow with role `developer` and action `address-review-comments`
- All user-supplied review text is sanitized via `SecurityHelpers.SanitizeForPrompt()` before inclusion in the LLM prompt
- The code index is updated after fixes are applied (passes fixed file paths from the fix result, or `null` for git-diff detection fallback)

---

_See also: [Code Review](Workflow-Code-Review) | [LLM Call](Workflow-LLM-Call) | [Single Issue Cycle](Workflow-Single-Issue-Cycle) | [Workflows Index](Workflows)_
