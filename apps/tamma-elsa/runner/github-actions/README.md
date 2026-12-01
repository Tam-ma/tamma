# Tamma agent runner — setup

This directory is the **canonical source** of the CI-side coding-agent runner that
Tamma dispatches. It is a template Tamma ships to *your* repository; it is not a
workflow that runs on Tamma's own CI (Tamma's own copy under
`.github/workflows/tamma-agent.yml` is just the first install of it).

| File | Installs to | Purpose |
|---|---|---|
| `tamma-agent.yml` | `.github/workflows/tamma-agent.yml` | The `workflow_dispatch` runner Tamma triggers |
| `scripts/run-claude-code.sh` | `.github/tamma/scripts/run-claude-code.sh` | claude-code provider: install → run |
| `scripts/collect-results.sh` | `.github/tamma/scripts/collect-results.sh` | Assembles `.tamma/result.json` |
| `result.schema.json` | *(not installed)* | The result contract, pinned to Tamma's parser |
| `result.example.json` | *(not installed)* | Golden fixture used by `RunnerContractTests` |
| `install-runner.sh` | *(not installed)* | Installs the three files above into a repo |

All four installable/contract files carry a `# tamma-runner-version:` marker. The
workflow refuses to run if the scripts' marker differs from its own — a
half-upgraded install fails loud instead of running a mismatched contract.

## Install (SaaS / GitHub App)

Tamma can install it for you through the GitHub App (story 40-1 AC7):

```
GET  /api/v1/repos/{owner}/{repo}/runner           # state: absent | current | drifted | customized
POST /api/v1/repos/{owner}/{repo}/runner/install   # body: { "upgrade"?: bool, "force"?: bool }
```

The install never pushes to your default branch. It commits the three files as
one commit on a `tamma/runner-<version>` branch and opens a pull request; the
runner is live once you merge it (`workflow_dispatch` only sees workflows on the
default branch). The same no-clobber rule as the script applies: `drifted` needs
`upgrade`, `customized` needs `force`, and both answer `409` otherwise. Repeating
the call reuses the branch and the open PR. The GitHub App needs the
**Workflows: write** permission to create files under `.github/workflows/`.
Status is any tenant member; install needs `platforms:manage` (tenant owner/admin).
Every install call emits one `RUNNER.SCAFFOLD.{INSTALLED,UPGRADED,SKIPPED,FAILED}` event.

Or install it yourself:

```bash
# from a checkout of Tamma
apps/tamma-elsa/runner/github-actions/install-runner.sh --repo /path/to/your/repo
git -C /path/to/your/repo add .github && git -C /path/to/your/repo commit -m "Add the Tamma agent runner"
```

`--check` reports the state without writing (`absent` / `current` / `drifted` /
`customized`); `--upgrade` replaces an older version; `--force` overwrites a copy
you have edited. The installer never overwrites a customized file silently.

Without this file in the target repo, every dispatch fails the workflow-file
pre-check in `AgentDispatchMediationService` with `WorkflowNotFound` — that is the
dead end this template removes.

## Secrets and variables (in *your* repo)

| Name | Kind | Required | Meaning |
|---|---|---|---|
| `ANTHROPIC_API_KEY` | secret | yes, for `claude-code` | The agent's key. Lives only on your runner — Tamma never sends, receives, or logs it |
| `OPENAI_API_KEY` | secret | no | Passed through for providers that need it |
| `TAMMA_RUNNER_LABEL` | variable | no | `runs-on` label for self-hosted runners (default `ubuntu-latest`) |
| `TAMMA_RUNNER_TIMEOUT_MINUTES` | variable | no | Whole-job budget (default `30`) |
| `TAMMA_AGENT_TIMEOUT_MINUTES` | variable | no | Agent-step budget (default `25`; keep it below the job budget so collect still runs) |
| `TAMMA_CLAUDE_CODE_VERSION` | variable | no | Pin the agent CLI (default `latest`; pinning is recommended for reproducible runs) |
| `TAMMA_CLAUDE_EXTRA_ARGS` | variable | no | Replaces the default `claude` flags entirely |

A missing `ANTHROPIC_API_KEY` is a **loud** failure: the run still uploads a
`result.json` with `success:false` and that reason, so Tamma reports it instead of
timing out on a silent run.

### Self-hosted runners

Set `TAMMA_RUNNER_LABEL`, and make sure the runner image has `git`, `jq`, `node`
(22+), and ideally `gh`. Without `jq` the run still produces a schema-complete
`result.json`, but it reports failure with "jq is not installed on this runner".
Without `gh` the issue comment is skipped (never fatal).

## What a run does

1. Checks out `branch_name` (Tamma created it, and usually the PR, beforehand).
2. Verifies the install is a matched set.
3. Writes `.tamma/plan.json` and `.tamma/INSTRUCTIONS.md` (plan slice + issue/branch
   context + your `CLAUDE.md`, truncated). `.tamma/` is added to `.git/info/exclude`
   so scratch files are never committed.
4. Runs the agent for `agent_provider` — `claude-code` today, `mock` for smoke
   tests, and a documented `case` seam for adding others.
5. Commits and pushes to `branch_name`. **It does not open a pull request**: in a
   Tamma cycle the PR already exists, so a per-task run only adds commits.
6. Always writes `.tamma/result.json`, uploads it as the `tamma-result` artifact
   (1-day retention), comments on the issue, and fails the run if the agent failed.

## Review runs (`task=review`, runner 1.1.0+)

A review is a separate job, `tamma-review`, with `contents: read`, no stored git
credentials, and no commit step. The agent gets only the Read, Grep and Glob
tools.

- **Diff.** The branch is diffed against `origin/<baseBranch>`. A missing base, a
  failed diff or an empty diff fails the run. A diff over 200 KB is cut, the
  instructions say `TRUNCATED`, and an APPROVE of a cut diff fails the run.
- **Verdict.** The answer must end with the JSON object from the
  `senior_developer/code-review` prompt:
  `{"issues":[…],"summary":{"decision":"APPROVE|REQUEST_CHANGES","text":"…"}}`.
  `run-claude-code.sh` keeps the last JSON object in the answer that has
  `summary.decision`, ignores braces in prose, and compares the decision without
  case. COMMENT counts as REQUEST_CHANGES. No readable verdict fails the run.
- **Read-only proof.** The run fails if `HEAD` moved, the working tree changed, or
  the branch head on GitHub is no longer the commit the review started from.

**Upgrade before reviews run.** Tamma refuses to dispatch a review to a runner
older than 1.1.0 (`RUNNER_OUTDATED`): a 1.0.0 runner treats every task as
"implement" and pushes. Upgrade with
`POST /api/v1/repos/{owner}/{repo}/runner/install` (`upgrade: true`) or
`install-runner.sh --upgrade`.

## Verify the install without spending tokens

The `mock` provider exercises the whole loop — dispatch, prepare, collect, upload,
comment — and makes no repository changes:

```bash
gh workflow run tamma-agent.yml --ref <your-branch> \
  -f issue_number=1 -f task=implement -f plan_json='{}' \
  -f branch_name=<your-branch> -f tamma_session_id=selftest-1 \
  -f agent_provider=mock -f agent_config_json='{}'
gh run download --name tamma-result   # expect a schema-valid result.json
```

A `mock` run reports `success: true` with `files_changed: []`. If it fails, the
reason is in `result.json` — that is the same path Tamma reads.

## The contract (do not drift)

Tamma sends exactly seven `workflow_dispatch` inputs — `issue_number`, `task`,
`plan_json`, `branch_name`, `tamma_session_id`, `agent_provider`,
`agent_config_json` — and reads back exactly one artifact, `tamma-result`, whose
`result.json` matches `result.schema.json`.

Three copies of that key set exist: this schema, `TAMMA_RESULT_KEYS` in
`collect-results.sh`, and the `AgentResultArtifact` record in C#.
`RunnerContractTests` (`Tamma.Activities.Tests/AgentDispatch/`) asserts all three
agree, plus that the workflow's declared inputs equal what
`AgentDispatchService.BuildDispatchInputs` sends and that the installed copies are
byte-identical to the files here. Changing one side alone fails Tamma's build.

## Security posture

- Agent keys are repo secrets: they never leave the runner, and Tamma never sees them.
- The artifact is **metadata only** — paths, counts, a log tail. Never source.
- Tamma's inputs (`plan_json` above all) are attacker-shaped text and are passed to
  every `run:` block through `env:`, never interpolated into a shell body.
- Job permissions are `contents: write`, `pull-requests: write`, `issues: write` —
  nothing else. A review job gets `contents: read`, `pull-requests: read`,
  `issues: write`.

## History

Story 19-1 wrote this contract and left it `ready-for-dev`; the files were never
authored, so every hosted dispatch hit `WorkflowNotFound`. Story 40-1 ships them.
19-1 is delivered by 40-1.
