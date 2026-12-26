# Shared brain protocol contract

`brain-protocol-contract.v1.json` is copied from
[tamma-brain](https://github.com/Tam-ma/tamma-brain/blob/42b9de36d8a464cc5b31383180c8b4d800621cd6/schemas/contract/brain-protocol-contract.v1.json)
at commit `42b9de3`, unchanged. It lists what a cell may send the gateway and the gateway passes to the
client unchanged, and the receipts and answers that come back. The gateway, Elsa and Desktop each check it in their own CI.

A `read_only` step's `allowed_tools` has only `read`, `grep`, `glob`, `bash`, `git_read`, `forge_read` and `tracker_read`.

For `read_only`, update the gateway first: it holds back such a step from a client that did not declare `read_only_steps`, since
on `/workflows/next-step`, `/workflows/respond` and `/workflows/active` the cell does not know the client's capabilities.
The same goes for the engine 18 and 19 calls: it holds back a step with `merge_pull_request` or `forge.pr.checks.wait` from a client
without `pr_delivery`, one with `preview.teardown` from a client without `preview_teardown`, and one with `local_flow.run`
from a client without `local_flows`. They need no new wire field: a
gateway that passes engine 14 params on unchanged passes these on too.

The engine 21 calls do need the gateway to know them: `git_action` has a field `params`, and `forge_action` (`action`, `params`)
is a new type. It holds back each from a client without its capability: `git_action` with `git.branch.delete.local` needs
`git_branch_delete_local`, `forge_action` with `forge.pr.comment` needs `forge_pr_comment`, and with `forge.pr.review.comment`
needs `forge_pr_review_comment`. The same keys as a `tracker_action` stay as they are.

The engine 22 examples are about a disputed refusal of `desktop-coding`: `refusal` on a step, the call type `verify_refusal`,
`refusal`, `dispute`, `verification` and `coding.measured_seq` on a receipt, the wait `refusal_disputed`, `measured_failure` on a
`needs_debug` wait and on a start of `desktop-debug`, and four error codes. A next-step and a respond may also carry
`capabilities`. All of these need the gateway to know them. It holds back a step with `refusal` or `verify_refusal`, and a wait
`refusal_disputed`, from a client without `refusal_dispute`.

The flow a disputed refusal starts is an ordinary `spawn_sub_workflows` at the stage `refusal_flow`, with the closed inputs
`question_code` or `needed_for` and `missing_code`, and `from_run_id`. It can answer a next-step and a respond, for a run of
`desktop-coding` too. The gateway passes the capability `refusal_flows` on and holds the decision back from a client without it.

The engine 23 examples are `accepted_open_findings` in `full.cell_ended_response` and `tool_sha256` on a fact of a `verification`.
The gateway needs to know both: the client gets the first, and the cell gets the second.

The cell's `409 run_unreadable` (Tamma #888): a cell answers
it on `/workflows/next-step`, `/workflows/respond` and `/orc/decide` when it cannot read what an unfinished run waits for: its
step, its wait or its directive. Two causes: a newer engine stored it before a rollback (an `exact_calls` type this engine
does not know), or the row is corrupt. The body is `{"error": "run_unreadable", "reason": "not_decodable"}`, and `reason` is
`not_decodable` or `not_readable`. This is the same `reason` field that `503 flow_unavailable` has. The cell changed nothing:
the run stays suspended for a cell that can read it, and a cancel still ends it. The gateway should pass the code to the
client as it passes its other documented `409` codes, so add it to `CELL_CONFLICT_CODES`, and never retry.

The engine 24 examples are `approves` on a wait's option, `accepts_action_outcomes` on a step, and a receipt with the
`action_outcome` `nothing_to_do`. The gateway passes the first two on unchanged (Tamma #892, #893).

To add a step field, call type or enum value: change the file in tamma-brain first, copy it here, then
update the commit above and the checksum in `BrainProtocolContractTests`.

The engine 26 examples are about "Change something first": `rework` on a step, the option `request_changes` on an
`action_approval`, and `changed: false` on the receipt of a step that did the work again. A next-step, a respond and a continue
say `approval_changes`, which has no example: it never reaches a client. The gateway holds back a step with `rework` and such an
approval from a client without `approval_changes`.

The engine 28 examples are `accepts_checks_absent` on a step (`["build", "lint"]`) and `checks_absent` on receipts
(`["lint"]`, `["build", "typecheck"]`) for a check the project does not define (`typecheck` stays a legal value of the closed
set though no engine step asks for it today). A check that is defined but whose command is missing or cannot run is failed,
or a missing tool; it is not absent. The gateway passes both on unchanged and refuses any other value or shape in `checks_absent`
(`tests` included) with `400 invalid_checks_absent`.

## Shared desktop step contract

`server-steps.v1.json` is copied from
[tamma-desktop](https://github.com/Tam-ma/tamma-desktop/blob/80a7980382479ee5039135c85e7ffef9de1d6567/crates/tamma-brain-client/contracts/server-steps.v1.json)
at commit `80a7980382479ee5039135c85e7ffef9de1d6567`, unchanged. It lists per desktop flow the capabilities the client
declares, per step the stage, protocol, role, calls, `reads_stages`, a complete receipt (`report`), and JSON pointers
(`needs`) for the parts required for the step to count as done, and per flow the questions (`stages`, `kind`,
`reason_code`, `choices` in order). `DesktopStepContractTests` checks the built-in desktop flows against it through the real bridge and policies with
sample workflow definitions, verifies the contracted questions through the bridge and on the paths exercised by policy
probes, and pins its SHA-256. The `research` entry is a catalog flow (not built into this engine) and is outside the
scope of `DesktopStepContractTests`.
