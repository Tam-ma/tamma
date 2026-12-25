# The `file_issue` directive

When a stuck review loop ends with its findings deferred as a **known issue** or **tech debt** (see [Desktop Coding](Workflow-Desktop-Coding#when-the-loop-is-stuck-the-orchestrator-decides-first)), the cell asks the client to file a tracker issue for them. This applies to `desktop-coding` (self-review), `desktop-debug` (fix review and root-cause review) and `desktop-issue-cycle` (review).

## Who gets it

Only v2 runs whose client declared the capability at start:

```json
{ "capabilities": ["file_issue"] }
```

Fan-out children inherit it from their parent. A v1 run, or a client without the capability, never gets the step: the deferral stands and is recorded as **deferred, not filed (`unsupported`)**.

## The step

After the deferral is decided, the next step is `stage_id: "file_issue"` (role orchestrator, fast tier) with one exact call:

```json
{
  "type": "file_issue",
  "kind": "tech-debt",
  "title": "Tech debt: self-review findings sum_order in \"Add CSV export\"",
  "body": "## Findings\n- sum_order (minor, plan)\n\n## Risk\n- …\n\n## What was tried\n…\n\n## Decision\nDeferred as tech debt by the Orchestrator, to be fixed next. Reason: \"…\".\n\n## Suggested fix\n…\n\n## Run\nWorkflow `desktop-coding`, self-review, stopped because the loop was stuck. The client adds the link to this run.\n",
  "labels": ["tech-debt", "tamma:p2"],
  "doc_location_hint": "project_conventions",
  "code_comment": { "prefix": "TECH-DEBT", "sites": [] },
  "when": "fix_next",
  "finding_ids": ["sum_order"]
}
```

- `kind`: `known-issue` | `tech-debt`. `labels`: that label and `tamma:p0` … `tamma:p3`.
- `title` is the dedupe key: the client reuses an open issue with exactly this title instead of filing a second one. It is built from closed values (kind, review, finding ids) and the task title.
- Model text reaches the tracker inert. Secrets, home paths and emails are redacted everywhere. The risk reasons, the decision reason and the suggested fix each sit in a ```` ```text ```` block, where GitHub renders no markup, links or mentions; backticks are swapped so the text cannot close the block, and nothing else changes, so code such as `Dictionary<string,int>` stays as written. Text outside a block (the task title, what was tried) also has links and HTML removed (link text kept) and `@` mentions and `#123` references broken with a zero-width joiner. Finding ids, severities and categories are closed values the cell checked.
- The redactor is shared app-wide. A home path is matched case-sensitively and only where a path starts (start of text, whitespace, a quote, `=` or `(`), so API routes such as `/api/v1/users/42` and URLs are left alone. An ssh remote such as `git@github.com` has the form of an email and is redacted on purpose; a name ending in a file extension, such as `image@2x.png`, is kept.
- The body stays under 8,000 characters by limiting each section, never by cutting the whole: at most 20 findings and 10 risk entries are listed (the rest as "and M more"), every block is closed, and the Decision, Reason, Suggested fix and Run sections are always there.
- `when`: `backlog` | `fix_next`.
- `code_comment.prefix`: `KNOWN ISSUE` | `TECH-DEBT`; a comment `<PREFIX> #<number>: …` at the sites, when the project documents issues that way.
- The exact call refuses unknown fields, in the call and in `code_comment`.

## The receipt

```json
{
  "status": "succeeded",
  "action_outcome": "done",
  "filed_issue": { "number": 812, "url": "https://github.com/acme/app/issues/812", "reused": false, "doc_location": "dev_bugs" }
}
```

- `doc_location`: `dev_bugs` | `wiki` | `code_comment` | `changelog` | `pr_body` | `none`.
- `action_outcome: needs_approval`: the cell asks the person ("File the issue …?", options `approve` | `skip`). `approve` sends the step again; `skip`: not filed (`skipped`); expiry: not filed (`approval_expired`). Any other answer asks again, so a typo is never a skip. A child run cannot ask: not filed (`cannot_ask`). A second `needs_approval` after the person approved: not filed (`denied`).
- `action_outcome: denied`: not filed (`denied`, by the client).
- `status: blocked` with the note `unsupported`: not filed (`unsupported`).
- The step was not finished in time: not filed (`timed_out`).
- Anything else: not filed (`failed`). `done` without a valid `filed_issue` (number, a known `doc_location`, an http(s) url): not filed (`invalid_receipt`).

Filed or not, the run goes on: `desktop-coding` and `desktop-debug` complete; the issue cycle goes on to `accept` or delivery. The work is done either way; only the issue is missing.

## The outcome

The `complete` body carries `deferral`:

```json
{
  "kind": "tech_debt",
  "when": "fix_next",
  "by": "orchestrator",
  "priority": "p2",
  "finding_ids": ["sum_order"],
  "filed": true,
  "issue_number": 812,
  "issue_url": "https://github.com/acme/app/issues/812",
  "doc_location": "dev_bugs",
  "summary": "Deferred as tech debt #812 (fix queued next).",
  "follow_up": { "issue_number": 812, "when": "after_delivery", "run_id": "run-123.follow-up.812" }
}
```

Not filed: `"filed": false`, `"not_filed_reason": "unsupported" | "denied" | "skipped" | "approval_expired" | "cannot_ask" | "timed_out" | "failed" | "invalid_receipt"`, no issue fields, no `follow_up`, and the summary says it loudly and names the issue, so the person can file it: `Deferred as tech debt, not filed (unsupported). The issue would have been: "Tech debt: self-review findings sum_order in "Sort rows"". Fix next was chosen, but no follow-up run can start without an issue.` The run's message ends with the same summary. `reused: true` appears only when an existing issue was reused.

## Fix next: the follow-up run

`follow_up` is set only by the **root** run, when `when` is `fix_next`, the issue was filed, and the root ended done (`complete`, that is delivered). A run that escalates, halts or ends `not_delivered` schedules nothing.

A child run (a `desktop-coding` child of the issue cycle, a `desktop-debug` child of `desktop-coding`) schedules nothing: its deferrals go up to its parent at fan-in, read from the cell's own record of the child, never from the client. The root's `complete` lists them in `child_deferrals` (the same shape as `deferral`), each fix-next one with its `follow_up` once the root is delivered. Two deferrals of the same issue give one follow-up.

After delivery the client starts the follow-up with the given run id and a link back:

```json
{
  "run_id": "run-123.follow-up.812",
  "follow_up_of": { "run_id": "run-123", "issue_number": 812 }
}
```

The cell refuses (400 `invalid_follow_up`) a `follow_up_of` unless the parent run (same tenant) finished `complete` and handed out this follow-up: a `follow_up` (on `deferral` or one of `child_deferrals`) with the same issue number and run id `<run_id>.follow-up.<issue_number>`. Because the run id is fixed, starting the same follow-up twice replays the first run: there is never a duplicate. The two runs are linked both ways: the parent's `follow_up.run_id` and the follow-up's `follow_up_of.run_id`.

## Events

| Event | When |
|---|---|
| `KNOWN_ISSUE.RECORD.COMPLETED` / `KNOWN_ISSUE.RECORD.FAILED` | A known issue was filed / not filed (with `notFiledReason`) |
| `TECH_DEBT.DEFER.COMPLETED` / `TECH_DEBT.DEFER.FAILED` | The same for tech debt |
| `FOLLOW_UP.RUN.SCHEDULED` | The run completed with a `follow_up` |
| `FOLLOW_UP.RUN.STARTED` | A run started with `follow_up_of` |

The run ledger has `deferral.filed`, `deferral.not_filed`, `follow_up.scheduled` and `follow_up.started`, with ids and closed values only. The events carry the kind, when, who, priority, finding ids, labels, title, the issue number and the not-filed reason; never review text.

## The approval key

When the client reports `needs_approval`, the cell's question carries `action_key: "file_issue"`. The client owns this key: its own action matrix and dial decide whether filing needs approval (it asks the cell by reporting `needs_approval`), and its auto-answer, if any, applies to the cell's question. The cell has no level for it; the `review.settle.*` keys stay the only cell-side levels.

## Labels

`known-issue` or `tech-debt`, plus `tamma:pN`. The tech-debt triage sweep finds the issues by these labels.

## The SaaS issue cycle

The SaaS `single-issue-cycle` has no stuck-review deferral, so it has no `file_issue` step. Its plan review already files issues with the `create-issues` workflow when it defers or splits work.
