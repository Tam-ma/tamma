# Tamma agent runner — setup

This directory is the **canonical source** of the CI-side coding-agent runner that
Tamma dispatches. It is a template Tamma ships to *your* repository; it is not a
workflow that runs on Tamma's own CI (Tamma's own copy under
`.github/workflows/tamma-agent.yml` is just the first install of it).

| File | Installs to | Purpose |
|---|---|---|
| `tamma-agent.yml` | `.github/workflows/tamma-agent.yml` | The `workflow_dispatch` runner Tamma triggers |
| `scripts/run-claude-code.sh` | `.github/tamma/scripts/run-claude-code.sh` | claude-code provider: install → run |
| `scripts/run-security-scan.sh` | `.github/tamma/scripts/run-security-scan.sh` | The deterministic security scan (`task=security-scan`) |
| `scripts/collect-results.sh` | `.github/tamma/scripts/collect-results.sh` | Hands the agent's changes (a patch) and its own report to the delivery job |
| `scripts/deliver-changes.sh` | `.github/tamma/scripts/deliver-changes.sh` | The delivery job: applies the patch, commits, pushes and writes `result.json` |
| `scripts/check-secret-paths.sh` | `.github/tamma/scripts/check-secret-paths.sh` | Blocks the commit when a secret file is staged |
| `scripts/secret-paths.v1.json` | `.github/tamma/scripts/secret-paths.v1.json` | Shared secret-file list, copied from tamma-desktop |
| `tests/check-secret-paths.test.sh` | *(not installed)* | Shell tests for the secret check (run in CI) |
| `tests/deliver-changes.test.sh` | *(not installed)* | Shell tests for the two jobs, with a scripted agent (run in CI) |
| `tests/secret-write-guard.test.sh` | *(not installed)* | Shell tests for the agent's secret-file write guard (run in CI) |
| `result.schema.json` | *(not installed)* | The result contract, pinned to Tamma's parser |
| `result.example.json` | *(not installed)* | Golden fixture used by `RunnerContractTests` |
| `install-runner.sh` | *(not installed)* | Installs the workflow and scripts above into a repo |

The workflow, the scripts and the installer carry a `# tamma-runner-version:` marker. The
workflow refuses to run if the scripts' marker differs from its own — a
half-upgraded install fails loud instead of running a mismatched contract.

## Two jobs: one works, one pushes (runner 1.26.0+)

| | `tamma-agent` | `tamma-deliver` |
|---|---|---|
| Runs | the agent, the tests, the scan | `deliver-changes.sh` only |
| Token | `contents: read`; it is not stored in the checkout, and the agent's step does not get it | `contents`, `issues` and `pull-requests: write` |
| Scripts from | the dispatched commit, checked against the pinned hashes | the **default branch**, checked against the pinned hashes |
| Hands on | `changes.patch` and `agent-report.json` (artifact `tamma-agent-output`, 1 day) | `result.json` (artifact `tamma-result`) |

The delivery job runs no code, script, filter or Git hook of the branch or of
the patch. It applies the patch to the index of a repository without a working
tree, checks it for secret files, commits it on the commit the run started
from, and pushes it. It never forces a push: if the branch moved, nothing is
delivered. When this job alone is run again after it pushed, it finds its own
commit and reports the same result.

Before it pushes it also checks that:

- every field of the agent's report has the shape Tamma reads;
- the run changes at most 2000 files, the most Tamma reads from one run. A
  larger one fails and says how many files it changes.

The agent's error text is passed on as one line of plain text, at most 2000
characters, and shown as code in the issue comment.

**The result comes from facts.** The delivery job takes the changed files, the
commit and the branch from Git, the pull request from GitHub, and the outcome
from the agent's job. `success` is true only when that job and its agent step
succeeded and the changes were delivered. The agent's report can make a run
fail; it can never make one pass. Its log, token count and version are passed
on as what the agent said about itself. Tamma counts the run as successful only
when `success` and the workflow run's conclusion both say so, and CI decides
about the code after that. On a platform that lists a run's artifacts by name
(GitHub, Gitea and Forgejo 1.22+), a run with no `tamma-result` artifact, with two,
or with one that cannot be read is not a success. GitLab has no named
artifacts, so there the pipeline's conclusion decides.

The delivery job runs even when the agent's job failed, was cancelled or ran
out of time, so such a run still reports a result.

**Upgrade.** Every installation must move to 1.28.0: Tamma refuses to dispatch
any task to an older runner (`RUNNER_OUTDATED`). Install it with
`POST /api/v1/repos/{owner}/{repo}/runner/install` (`upgrade: true`) or
`install-runner.sh --upgrade`, merge it into the default branch, and merge the
default branch into work branches that are still open. Until the default branch
has the same version as the work branch, the delivery job delivers nothing and
says so. **A person has to merge the default branch into each open work branch**
to get the new workflow file there: Tamma starts no run on a branch with the old
runner, and its token may not push workflow files. On self-hosted runners read "Self-hosted runners" below first.

## The provider key stays outside the agent's reach (runner 1.27.0+)

The agent's job uses these users on its machine:

| User | Runs | Can read the key |
|---|---|---|
| the runner's | the steps that prepare the run and upload its output; no code of the branch | yes, in one step |
| `tamma-proxy-<id>` | the key proxy, a small program in `agent-user.sh` | yes, in its memory |
| `tamma-agent-<id>` | the agent, the project's tests, the scan, saving the changes, the report | no |
| `tamma-net-<id>` | the gate that limits the agent's network (next section) | no |

The step "Give the agent its own user" makes the last three, hands the checkout to
the agent's user and starts the proxy. The proxy listens on `127.0.0.1` and the
agent gets that address (`TAMMA_PROVIDER_ADDRESS`), never the key. The proxy

- passes on only calls to the model: `POST /v1/messages`,
  `POST /v1/messages/count_tokens` and `GET /v1/models`. Everything else is refused;
- drops any key or `Authorization` the caller sends and adds the real key;
- sends to one address only, `TAMMA_ANTHROPIC_ADDRESS` in `tamma-agent.yml` **on the
  default branch**. The value on a working branch is not used. It must be `https`,
  or a server on the runner itself (`http://127.0.0.1:PORT`), for tests;
- answers only this run's agent: every call must carry a random value made for the run
  (`TAMMA_PROXY_TOKEN`), which the agent's CLI sends as its key;
- refuses a call that asks the provider to open an address: web fetch tools,
  `mcp_servers`, and images or documents given by URL. The provider's web search works;
- logs nothing, stops as soon as the agent's step ends, and ends by itself after the
  job's time limit. The step fails when a process of its user is left.

Only the key of the provider in use is given to the run: a scan and a `mock` run
get none. While the agent runs it can use the model through the proxy, so its use
still counts on your key.

Before the agent starts, the same step takes other users' write access away from
`/usr`, `/opt`, `/etc`, the runner's home, its programs, actions and tool cache, and
every folder on the `PATH`, with what is in them and what their links lead to. It then
checks as the agent's user that none of them can be written, and stops the run if one
can. On GitHub's own machines `/usr` and `/opt` are made read-only for the rest of the
job instead: they hold hundreds of thousands of such files. So a run cannot install programs for the whole machine: the agent installs into
the checkout or its home. The runner's own scripts find programs only in `/usr/sbin`,
`/usr/bin`, `/sbin` and `/bin`.

The agent's user has its own home and temp folder, no `sudo` and no Docker. The
job's last step ends whatever it left running, removes these users, their `cron` and `at`
jobs and the firewall rules, and gives the checkout back. When a job was killed before that, the first step of the next job on
the machine does it. **What changes for your project:** tests and setup that need
`sudo`, `apt` or Docker (Testcontainers, for example) do not work in the agent's
job. They still run in your CI on the pushed commit.

A test that fails only because of that is counted as neither passed nor failed.
The run names it: "needs Docker, which is not available in the agent's job; CI
runs it". It never causes another turn or a failed run, also when the whole test
command needs Docker: the red and green checks then say `unverified`, and your CI
decides. The runner recognises it by the test's own error in the report, never by what
the test printed; for the whole command it takes a failed exit and the last error line.
A test that passed at the start commit and now fails this way counts as failed.
`result.json` `unavailable` lists each one (`name`, `needs`: `docker` or `sudo`), Tamma
records it on the `AGENT_RUN.RECEIVED` event, and the issue comment names the first five.
When the agent itself says it needs Docker or `sudo` (`MISSING_TOOL`), the run goes on
and the list says so too.

`tests/agent-user.test.sh` checks this with a made-up provider and key.

## The agent's job reaches only listed addresses (runner 1.28.0+)

`agent-network.sh` limits what the agent's user can reach: the agent, the
project's tests and the scan. The runner's own steps are not limited. The limit is
on before anything runs as that user; if it cannot be set, the run stops and says why.

| Allowed | Which |
|---|---|
| The model provider | through the key proxy only |
| GitHub | `github.com`, `api.github.com`, `codeload.github.com`, `*.githubusercontent.com`, `ghcr.io`, `*.pkg.github.com`, and your GitHub server if it is another one |
| Package registries | Always npm, Yarn and `nodejs.org`. With a `package.json` also the browser downloads of Playwright and Cypress. NuGet, PyPI, crates.io, Go, Maven and Gradle, RubyGems, Packagist, pub.dev and Hex when the repository has their package files |
| Tamma | the server of the run's live channel |
| The machine itself | every address and name of its own: dev servers and test databases |
| What you add | the repository or organization variable `TAMMA_ALLOWED_HOSTS` |

`TAMMA_ALLOWED_HOSTS` is a list separated by spaces, commas or new lines. An entry
is `name`, `name:port`, `*.name` (every name below it) or an IPv4 address. Without
a port it means 443 and 80. An entry that cannot be read, or that is the runner
machine itself (`localhost`, `127.x`, `0.0.0.0`), stops the run before the
agent starts. **A `db-*` run needs its database here**, for example
`db.example.com:5432`, and so does a private package registry. A name that the
machine's `/etc/hosts` gives an address needs that address here.

The list is made once, at the start of the run: a package file the agent adds
does not change it. A working branch cannot change it either: it is a variable, and
the fixed names are in the pinned script. The branch's package files only choose
among the public registries above.

How it works: the machine's firewall (iptables) sends every connection of the
agent's user to a small program, the gate, which a user of its own runs
(`tamma-net-<id>`). The gate connects it when the name is on the list and otherwise
ends it. Name look-ups are answered on the machine and never sent on. Everything that
is not TCP, and IPv6, is refused, except to the machine itself.

A connection must also ask for the name that was looked up: the server name of TLS on
port 443, the `Host` of HTTP on port 80. On another port they are checked when TLS or
HTTP is used there; any other protocol passes. An entry that is an IPv4 address is not
checked this way. TLS is passed on unopened, so the gate sees names, not contents.

- Plain HTTP gets one answer per connection, and no WebSocket. Use `https` and `wss`.
- TLS with an encrypted server name (ECH) is refused, since the name cannot be read.
  Chrome and Firefox send that part to every site, so a browser test of a site outside
  the machine must run without it: `--ssl-version-max=tls1.2` for Chrome.

Refused addresses are shown as a warning in the run, in the run's summary and in the
issue comment, are in `result.json` as `refused_addresses`, and Tamma records them on
the `AGENT_RUN.RECEIVED` event. The 20 most tried are kept. Of a longer name only the
last three parts are shown, and at most 60 characters. An address that is on the
list appears there when a connection to it named no site, or hid the name.

**Go.** Go's module proxy sends large modules from `storage.googleapis.com`, where
anybody can keep files, so it is not on the list. The agent's job sets `GOPROXY` to
`https://proxy.golang.org|direct` unless you set it: Go then takes such a module from
its source, still checked against `sum.golang.org`. A module whose source is on another
host needs that host, or `storage.googleapis.com`, in `TAMMA_ALLOWED_HOSTS`.

What it does not do: a listed address is allowed whatever is sent to it, GitHub and
the public registries included.

## Secret files are never committed

Before the delivery job commits, `check-secret-paths.sh` checks every staged
path (`git diff --cached --name-only -z`, deletions excluded) against
`secret-paths.v1.json`. It matches path and file name only and never reads a
file. If a secret file is staged, nothing is committed or pushed, the run
fails, and `result.json` reports `success: false` with
`hygiene.workflow_outcome: "blocked-secret"` (step `hygiene-check`, outcome
`secret-staged`). A blocked run reports counts and omits the changed-file list
and agent log summary. The contract is tamma-desktop
`docs/spec/REPO-HYGIENE-CONTRACT.md`.

The agent never writes one either (runner 1.25.0+, port of tamma-desktop
#1021). `tamma-channel.sh` refuses a file edit (Write, Edit, MultiEdit,
NotebookEdit) when any path it names, or that path with every link resolved
(a link to `.env`, a folder link into `.kube`, a dangling link), is on the
same list. The check runs before Tamma is asked (`hook`), and on its own when
the run has no channel (`guard`, a PreToolUse hook for those four tools), so
no answer from Tamma, grant or dial lets the write run. The server's tool-loop
gate refuses the same writes (reason `secret-file`) and asks no person.
`tests/secret-write-guard.test.sh` covers it.

`secret-paths.v1.json` is a byte copy of tamma-desktop's file at the commit in
`SECRET_PATHS_PIN` (top of `check-secret-paths.sh`). CI compares the two. To
update it, copy the new file, change the pin, update the workflow's hashes for
the checker and list, and re-run
`tests/check-secret-paths.test.sh` with `TAMMA_CHECK_PIN=1`.

## Install (SaaS / GitHub App)

Tamma can install it for you through the GitHub App (story 40-1 AC7):

```
GET  /api/v1/repos/{owner}/{repo}/runner           # state: absent | current | drifted | customized
POST /api/v1/repos/{owner}/{repo}/runner/install   # body: { "upgrade"?: bool, "force"?: bool }
```

The install never pushes to your default branch. It commits the files as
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
| `ANTHROPIC_API_KEY` | secret | yes, for `claude-code` | The provider's key. Only the key proxy on your runner holds it: the agent cannot read it, and Tamma never sends, receives, or logs it |
| `TAMMA_ALLOWED_HOSTS` | variable | no | Addresses the agent's job may reach besides the standard ones, for example `db.example.com:5432 *.example.org`. See above |
| `TAMMA_RUNNER_LABEL` | variable | no | `runs-on` label of the agent's job, for self-hosted runners (default `ubuntu-latest`) |
| `TAMMA_PUSH_RUNNER_LABEL` | variable | no | `runs-on` label of the delivery job (default `ubuntu-latest`, whatever `TAMMA_RUNNER_LABEL` says). See below |
| `TAMMA_RUNNER_TIMEOUT_MINUTES` | variable | no | Budget of the agent's job (default `30`). The delivery job has its own 15 minutes |
| `TAMMA_AGENT_TIMEOUT_MINUTES` | variable | no | Agent-step budget (default `25`; keep it below the job budget so collect still runs) |
| `TAMMA_CLAUDE_CODE_VERSION` | variable | no | Pin the agent CLI (default `latest`; pinning is recommended for reproducible runs) |
| `TAMMA_CLAUDE_EXTRA_ARGS` | variable | no | Extra `claude` flags, added to the defaults (for example `--model …`). Setting the permission mode or `--settings` here fails the run: the agent must be able to run the app and its tests unattended |
| `TAMMA_GITLEAKS_VERSION` | variable | no | gitleaks release the scan downloads when the runner has none (default `8.30.1`, checksum pinned) |
| `TAMMA_SEMGREP_CONFIG` | variable | no | semgrep rules for the scan, used only when semgrep is installed (default `p/security-audit`) |
| `TAMMA_SCAN_DOTNET` | variable | no | `true` turns on `dotnet restore` / `dotnet list package --vulnerable` in the scan. Off by default: `dotnet restore` runs code from the branch under scan. A repository with a `.csproj`, this left off and no GitHub dependency graph always gets `unavailable` from the scan |
| `TAMMA_SCAN_NPM_REGISTRY` | variable | no | Registry `npm audit` asks in the scan (default `https://registry.npmjs.org/`). The branch's `.npmrc` is never used |

A missing `ANTHROPIC_API_KEY` is a **loud** failure: the run still uploads a
`result.json` with `success:false` and that reason, so Tamma reports it instead of
timing out on a silent run.

### Self-hosted runners

**The two jobs need separate machines, or machines made new for each job.** The
delivery job holds a token that can push. On a machine the agent used before,
something the agent left running or changed could read that token.

So the delivery job runs on GitHub's own `ubuntu-latest`, which is new for every
job, also when `TAMMA_RUNNER_LABEL` is set. It needs no access to your network
beyond GitHub. If your organization cannot use GitHub's runners, set
`TAMMA_PUSH_RUNNER_LABEL` to a label that only the delivery job's machines have,
or to ephemeral runners, which take one job and are then thrown away.

**The agent's machine needs Linux, `python3`, `jq`, `git`, `iptables`, `setfacl` (package `acl`)
and passwordless `sudo` for the runner's user** (runner 1.28.0+), to make the
agent's own user and limit its network. Without them the
run stops before the agent starts and says so. Docker's socket must not be open
to every user. Tools the project needs must be installed for every user of the
machine, not in the runner user's home. The run takes other users' write access away
from the machine's program folders (see above) and leaves it that way. The machine must
reach the provider directly: the proxy does not use `HTTPS_PROXY`.

**What the network limit does not cover on your machine.** The agent's job may use
everything the machine itself offers. So a proxy on the machine that forwards for
others, Docker listening on a TCP port, or a name service that looks names up for every
user (`nscd`, `sssd`) is a way around the list: do not run them there. A machine that
reaches the internet only through `HTTPS_PROXY` cannot run the agent's job.

Set `TAMMA_RUNNER_LABEL`, and make sure the runner images have `git` (2.38 or
newer for the delivery job), `jq`, `node` (22+, agent's job only), and ideally `gh`. Without `jq` the run still produces a schema-complete
`result.json`, but it reports failure with "jq is not installed on this runner".
Without `gh` the issue comment is skipped (never fatal).

Each run gives the agent CLI its own folder under the runner temp directory
(`CLAUDE_CONFIG_DIR`, plus `CLAUDE_CODE_TMPDIR` and `XDG_CACHE_HOME` inside it) and
deletes it when the agent step ends. The CLI keeps its session transcripts, file
history, shell snapshots and temp files there, so a run cannot read what earlier
runs left and leaves nothing behind for later ones. A step killed on timeout skips
the cleanup; the runner wipes its temp directory at the next job.

- Runners that ran Tamma before 1.9.2 kept all of that in the runner user's
  `~/.claude` and `~/.claude.json`: remove them once, or use ephemeral runners.
- The runner user's own `~/.claude` settings, `CLAUDE.md` and MCP servers no
  longer apply to Tamma runs. Use repo variables (`TAMMA_CLAUDE_EXTRA_ARGS`) instead.
- Files that every user of the machine can read, the agent can read too.

## What a run does

1. Checks out `branch_name` (Tamma created it, and usually the PR, beforehand).
2. Verifies the install is a matched set.
3. Writes `.tamma/plan.json` and `.tamma/INSTRUCTIONS.md` (plan slice + issue/branch
   context + your `CLAUDE.md`, truncated). `.tamma/*` is added to `.git/info/exclude`
   so scratch files are never committed; `.tamma/config.json` (the repo's own Tamma config) is not
   excluded, so an agent that creates it commits it.
4. Runs the agent for `agent_provider` — `claude-code` today, `mock` for smoke
   tests, and a documented `case` seam for adding others.
5. Hands the changes over as a patch, with the agent's own report.
6. The delivery job commits the patch and pushes it to `branch_name`. **It does not
   open a pull request**: in a Tamma cycle the PR already exists, so a per-task run
   only adds commits. The work of an agent that stopped at a provider limit is
   still pushed (below).
7. The delivery job always writes `result.json`, uploads it as the `tamma-result`
   artifact (1-day retention), comments on the issue (not for a review or a scan),
   and fails the run if the agent failed.

## Review runs (`task=review`, runner 1.2.0+)

A review runs in the agent's job, which can only read, and the delivery job
commits nothing for it. The agent gets only the Read, Grep and Glob
tools, and they read only the checkout.

- **The branch under review is data only.** Tamma dispatches a review (and a
  security scan) on the pull request's **base branch**, so the workflow file is
  the base branch's copy. The job checks out the branch under review, then takes
  the runner scripts from the dispatched commit into a directory outside the
  checkout and runs those. A branch cannot change the workflow or the scripts
  that judge it. Tamma refuses to dispatch a review on the branch it reviews, and
  the job refuses to run if it is.
- **The scripts must be the pinned ones.** `tamma-agent.yml` pins the SHA-256
  of the runner files. A review or scan job compares the base branch's scripts
  with those hashes before it runs anything. On a mismatch nothing runs: the
  review is unreadable and the scan is unavailable. If you change a script on
  purpose, put its new hash in `tamma-agent.yml` in the same commit.
- **Protect the base branch.** The delivery job's token can write to the
  repository. It cannot change workflow files, so it cannot change the pinned
  hashes, but on an unprotected base branch it could push other files. Add a
  branch protection rule or ruleset on every branch pull requests target, so
  that `github-actions[bot]` cannot push to it and changes arrive by pull
  request only. The hash check stops a changed script from running; branch
  protection stops the push in the first place.
- **Reads stay inside the checkout.** The reviewed branch is text an attacker
  can write, and it can ask the model to read files outside the
  checkout. The review turns on claude-code's
  `blockReadsOutsideWorkingDirectories` (claude-code 2.1.257 or newer; an older
  CLI fails the review), gives no blanket read approval, and denies `/proc`,
  the home directory's dot-directories and the runner temp directory by rule.
- **Secrets are removed from the report.** Before the agent's job hands its report over,
  `collect-results.sh` removes the value of every environment variable whose
  name contains KEY, TOKEN, SECRET, PASSWORD, PASSWD or CREDENTIAL (8
  characters or longer; also its base64 form) from the verdict, the scan
  report, the log tail and the error text. A review in which a secret was found
  becomes REQUEST_CHANGES and says the secret should be rotated.
- **Run title.** The run's title ends with `[<tamma_session_id>]`. Tamma reads it
  to match a finished run to the right wait, because the reviews and scans of
  several issues run on the same base branch.

- **Diff.** The branch is diffed against `origin/<baseBranch>`. A missing base, a
  failed diff or an empty diff fails the run. A diff over 200 KB is cut, the
  instructions say `TRUNCATED`, and an APPROVE of a cut diff fails the run.
- **Verdict.** The answer must end with the JSON object from the
  `senior_developer/code-review` prompt:
  `{"issues":[…],"summary":{"decision":"APPROVE|REQUEST_CHANGES","text":"…"}}`.
  `run-claude-code.sh` reads every JSON object in the answer that has
  `summary.decision`, ignores braces in prose, and compares the decision without
  case. When they agree, the last one is the verdict. When they disagree (for
  example a real REQUEST_CHANGES followed by a quoted APPROVE), the answer is
  read as REQUEST_CHANGES, never APPROVE. COMMENT counts as REQUEST_CHANGES. No
  readable verdict fails the run.
- **Read-only proof.** The run fails if `HEAD` moved, the working tree changed, or
  the branch head on GitHub is no longer the commit the review started from.

## Review panel

Tamma's cycle runs one review run per panel member, one after the other:
`senior_developer` (code-review), `security` (code-review-security), `tester`
(code-review-coverage) and `architect` (code-review-architecture) by default. Each
is an ordinary `task=review` run with that role's prompt. Tamma posts the result
on the pull request; the runner does not comment for a review.

## Security scan runs (`task=security-scan`, runner 1.2.0+)

A scan runs in the agent's job, which can only read. No agent runs and no agent key
is in the scan step's environment. `run-security-scan.sh` scans what the branch
adds on top of `origin/<baseBranch>`:

| Kind | Scanner | Runs when |
|---|---|---|
| secrets | `gitleaks` over the branch's commits | always; downloaded (checksum checked) on Linux when missing |
| dependencies | the platform's dependency review | the repository has the dependency graph |
| dependencies | `npm audit --package-lock-only` | a `package-lock.json` is tracked and `npm` is installed |
| dependencies | `dotnet list package --vulnerable` | a solution or project is tracked, the .NET SDK is installed, and `TAMMA_SCAN_DOTNET` is `true` |
| sast | `semgrep` over the changed files | `semgrep` is installed on the runner |

Each scanner reports `ran`, `unavailable` (with the reason) or `not_applicable`.
A scanner that could not run is never reported as clean.

Tamma, not the runner, decides the result:

- **blocked**: the branch adds a finding of severity high or critical. Tamma posts
  the findings on the pull request and hands the issue to a person. It never
  reaches the merge gate.
- **unavailable**: the secrets scanner did not run, or the dependencies were not
  covered (the dependency review did not run and a local scanner could not).
  This counts as not passed; the person at the merge gate decides.
- **passed**: everything else. A missing semgrep is named but does not change it.

npm, dotnet and semgrep findings that the base branch already has **in the same
file** are listed with `preexisting: true` and do not block. A vulnerable
dependency in a new lockfile is new, and blocks.

The branch is untrusted, and nothing it carries configures the scan:

- **Scripts and workflow** come from the base branch (see Review runs above).
- **gitleaks** takes its rules and ignore file from the base branch and ignores
  `gitleaks:allow` comments.
- **npm audit** runs on copies of the lockfiles in an empty directory, against
  the public registry (or `TAMMA_SCAN_NPM_REGISTRY`). The branch's `.npmrc` is
  never read, so it cannot point the audit at another server.
- **semgrep** scans copies of the changed files with the base branch's
  `.semgrepignore` (or none) and ignores `nosemgrep` comments.
- **dotnet is off by default.** `dotnet restore` runs code from the branch's
  project files. When you turn it on, it runs without the token and without the
  Actions command files, but still as the job's user: a hostile project file
  could tamper with the scan itself. Turn it on only where you trust who writes
  the branch. While it is off, .NET dependencies are covered only by the
  platform's dependency review; without that, the scan is unavailable.

A scanner that had to cut its input (more lockfiles, projects or changed files
than it checks) reports `unavailable`, not a partial result.

The report carries the rule, file and line of a secret, never the secret. It
also names the commit that was scanned. The runner and Tamma both check that the
branch is still at that commit; a report for another commit is not used, and the
scan is unavailable.

**When the base branch's runner is older than 1.28.0** Tamma cannot scan or
review. It does not treat that as a failed cycle: it comments "Upgrade the Tamma
runner to 1.28.0 to enable code review and security scan" with the upgrade
command on the issue and the pull request, records the outcome, and hands the
issue to a person.

## Coding roles and actions

A reproduction run in the debug flows (`tester / write-regression-test` and `tester / generate-test-data`, dispatched as `task=implement`) gets its own instructions: reproduce the defect, change only tests and test data, and leave the new test failing. The generic "run the repo's tests and make them pass" step does not apply to it.

Runner 1.8.0 adds `task=investigate`, a read-only run for the debug flows (`debug-by-environment`, `debug-without-data`). Nothing is committed or pushed; the agent's answer is `.tamma/report.json`.

Runner 1.7.0 can review the repository's default branch itself (`branch_name` equal to the base branch). There is no diff, so the agent reads the checkout. Final acceptance on a split parent uses this; the API allows it only when the platform confirms the ref is the default branch.

For a dispatch that specifies a coding role and action, the API renders the tenant's prompt and sends it inside the existing plan input.

## Dependency runs (`task=deps-scan` / `deps-apply`, runner 1.6.0+)

The `dependency-updates` flow asks the agent for a structured report at
`.tamma/report.json`. `collect-results.sh` passes it back as `report`: only from a
successful run, only when the file is exactly one JSON object of at most 64 KB
(compact), and never when it holds a runner secret anywhere (keys included).
`deps-scan` only reads: nothing it changed is committed or pushed.

## Database runs (`task=db-read` / `db-dry-run` / `db-write` / `db-apply`, runner 1.9.0+)

The `db` flow does every database step in this runner, because only the runner
can reach the project's database. `plan_json` carries `credentialName`: the
NAME of a repository secret. The workflow passes that secret to the agent as
`TAMMA_DB_CREDENTIAL`. Add one secret per environment under the repository's
Actions secrets:

| Environment | Secret | Read-only secret (optional) |
|---|---|---|
| local | `TAMMA_DB_LOCAL` | `TAMMA_DB_LOCAL_RO` |
| dev | `TAMMA_DB_DEV` | `TAMMA_DB_DEV_RO` |
| qa | `TAMMA_DB_QA` | `TAMMA_DB_QA_RO` |
| staging | `TAMMA_DB_STAGING` | `TAMMA_DB_STAGING_RO` |
| prod | `TAMMA_DB_PROD` | `TAMMA_DB_PROD_RO` |

These are the only names. The workflow lists them one by one, so that GitHub
gives the job only the secrets it names. Before 1.26.0 any name after
`TAMMA_DB_<ENVIRONMENT>_` worked; rename such a secret to one of these.

For these tasks, and `review-migration`, nothing is committed or pushed, and the
runner posts no issue comment. The agent writes counts to `.tamma/report.json`, never
row values. `TAMMA_DB_CREDENTIAL` is redacted from logs like every other
secret-named variable. The files of `write-migration` are pushed
to its `tamma/` branch. That run tests the migration up, down and up on an empty database
the agent starts as itself, with a database program that is on the machine (GitHub's
machines have PostgreSQL). Without one, the report says that the round trip was not
tried, and it counts as failed.

The project's database needs its own backups. Before a write or a migration in
staging or prod the agent reports the newest backup; without one from the last
24 hours Tamma stops and files an issue.

## Conflict resolution runs (`task=resolve-conflicts`, runner 1.4.0+)

Branch sync dispatches this task when a Tamma pull request conflicts with its
base. `plan_json` carries `resolvePrompt` and `baseBranch`. The run:

1. Runs the base branch's workflow and merges the dispatched base commit with
   `git merge --no-commit --no-ff`. Conflicts in migrations or CI configuration
   stop the run before the agent starts.
2. Starts the agent with the prompt and the list of other conflicted files. The agent resolves
   each file and writes `.tamma/conflicts.json`:
   `{"files":[{"path":"...","status":"resolved|unsure","reason":"..."}]}`.
3. Fails, and pushes nothing, when a conflicted file is missing from the report,
   is marked `unsure`, or still has conflict markers. The reason is in the run's
   `agent-error.txt`; Tamma hands the branch to a person.
4. Otherwise hands the changes over. The delivery job works out the conflicting files
   itself, checks the same things again, and pushes the merge commit. It also stops
   when a file without a conflict differs from what the merge gives, and when a
   conflict is one only a person resolves (migrations, CI, infrastructure, deployment).

When both branches changed a workflow file, GitHub refuses the merge commit: the
runner's token may not push a new version of a file in `.github/workflows`. The
result says so, and a person merges the base branch in. A workflow file that only
the base branch changed is accepted.

## The merge is for the commit that was judged

The scan report and every review name the commit they ran on. Tamma compares
them with the branch head when the merge gate is about to open, and the API
compares again right before it merges (on GitHub the merge call itself carries
the commit, so the platform refuses a branch that moved). If the branch moved,
or its head cannot be read, nothing is merged and the issue goes to a person: a
head nobody scanned or reviewed is never merged on an older result.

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
`agent_config_json` — and reads back one artifact, `tamma-result`, whose
`result.json` matches `result.schema.json`. A review that checked exact
strings also uploads `tamma-exact-check` (see "Exact strings").

Three copies of that key set exist: this schema, `TAMMA_RESULT_KEYS` in
`deliver-changes.sh`, and the `AgentResultArtifact` record in C#.
`RunnerContractTests` (`Tamma.Activities.Tests/AgentDispatch/`) asserts all three
agree, plus that the workflow's declared inputs equal what
`AgentDispatchService.BuildDispatchInputs` sends and that the installed copies are
byte-identical to the files here. Changing one side alone fails Tamma's build.

## Security posture

- Agent keys are repo secrets: they never leave the runner, and Tamma never sees them.
  `collect-results.sh` removes secret values from the report before upload.
- The agent's job runs the dispatched commit's scripts and the delivery job the
  default branch's, both only when they match the hashes pinned in
  `tamma-agent.yml`. Protect the base branch from pushes by
  `github-actions[bot]` as well.
- The `tamma-result` artifact is **metadata only** — paths, counts, a log tail. Never
  source. The patch is in `tamma-agent-output`, which stays in your repository's own
  artifacts for a day; Tamma does not read it.
- Tamma's inputs (`plan_json` above all) are attacker-shaped text and are passed to
  every `run:` block through `env:`, never interpolated into a shell body.
- The agent's job gets `contents: read`. Only the delivery
  job gets `contents: write`, `pull-requests: write` and `issues: write`, and it runs
  nothing of the branch.
- Only the small `tamma-channel` job may request a GitHub OIDC token
  (`id-token: write`). It runs no repository code (it fetches only the pinned
  `tamma-channel.sh`) and hands the agent's job a single-use ticket that is good
  only for this run's channel. The agent and the branch's code never hold an
  OIDC token. See "The live channel to Tamma".

## A run stopped by a provider limit keeps its work (runner 1.10.0+)

When the agent fails, `run-claude-code.sh` reads the CLI's error text (the
error answer and the CLI's stderr, never a good answer) and writes one word to
`.tamma/failure-kind`:

| `failure_kind` | When | What is pushed |
|---|---|---|
| `quota_exhausted` | the usage limit or credits are used up | the work so far, as partial, if it passes the checks |
| `rate_limited` | a rate limit or an overloaded provider (429, 529) | the work so far, as partial, if it passes the checks |
| `model_unavailable` | the model is not available to the key | the work so far, as partial, if it passes the checks |
| `missing_tool` | the agent needed a program it could not install (below) | nothing |
| `waiting_on_person` | the agent asked the person a question (1.22.0+, "The agent's question") | the work so far, as partial, if it passes the checks |
| `agent_failed` | any other failure | nothing |

A partial commit is `tamma(<task>): issue #<n> (partial: stopped at <kind>)` with
the trailers `Tamma-Session` and `Tamma-Partial: <kind>`. It goes through the same
secret-file check as any commit, and a debug fix (`debug-fix` plan) that deleted
the plan's regression test is not pushed. A conflict resolution
(`task=resolve-conflicts`) that did not finish is never pushed. Only the script
writes `.tamma/failure-kind`: it removes whatever the agent left there. So
`failure_kind` says why the agent stopped, not that anything was pushed; when
the push fails, the error message says so. The run still fails, and `result.json`
carries `failure_kind` (null when the agent succeeded) so Tamma knows why.

A coding run that goes on from partial work (its tip is a `Tamma-Partial` commit)
starts red from the commit below those partial commits, so the tests an earlier
red wrote are still red's and green may not edit them.

### A missing program (port of tamma-desktop #538)

Every task but a review gets a section in its instructions: install a program
the work or its checks need into the checkout first (for npm,
`npm install --no-save --ignore-scripts <package>`), never for the whole machine
(no `-g`, `--global`, `sudo`, `brew` or `apt`; a self-hosted runner can be
reused). Only when it cannot, the agent makes the last line of its reply
`MISSING_TOOL: <program> — <why>`. The script then stops the run with
`missing_tool` and the error `missing-tool: <program> — <why>` (one line,
control characters as spaces, at most 500 characters). A closing code fence
after the line does not count; a `MISSING_TOOL:` line that is not the reply's
last line is not a stop. A review's reply never stops it. In a coding run,
red's stop ends the run before green.

Tamma asks the person once and sends the answer back in `plan.json`
(`missingTool`: `program`, `answer` = `skip` or `alternative`, `note`). The
script adds it to the instructions: for `skip`, report the checks that need the
program as not applicable and do not run, install or look for it again; for an
alternative, the person's words (one line, at most 1,000 characters).

## Where a run's time went (runner 1.11.0+)

Each step writes `<phase> <epoch ms>` to `$RUNNER_TEMP/tamma-phases` when it
starts: `setup` (the first step, before checkout and the install check),
`prepare`, `agent` and `scan`. `collect-results.sh` adds `collect`, and the delivery
job adds `push`, the time it measured itself, in the place before `collect`.
`result.json` reports them as `phases`: a phase lasts until the next mark,
and `collect` lasts until the result is assembled (its redaction pass is not counted). A skipped step has no entry; its
time is in the phase before it. The agent runs the tests inside `agent`. A mark
file that is missing, has an unknown line, or goes back in time gives `null`.
Tamma records the phases, the run's duration and the agent CLI's name and
version on the `AGENT_RUN.RECEIVED` event.
The agent runs on the same machine and can write `$RUNNER_TEMP`, so the
timings are advisory: only the seven names and whole numbers get through, never
other text.

## Which model ran (runner 1.12.0+)

`run-claude-code.sh` writes `.tamma/agent-model`: the model with the most
output tokens in the CLI's `modelUsage`, or else the model the review plan asked
for. `collect-results.sh` reports it as `agent_model`; anything that is not a
model id (letters, digits, `. _ : / -`, an optional `[suffix]`) reads as `null`.
A `task=review` plan may name a `model`. The script checks its shape, so it can
never be another flag, and passes it as `--model`. Tamma uses this to run each
reviewer on a different model than the author's. Other tasks ignore the key,
because their plans carry free text.

## Red, then green (runner 1.13.0+)

A coding run (`task=implement` with the `implement-feature` action, the
default) is two turns of the agent (port of tamma-desktop #553):

1. **Red.** The agent gets the instructions plus "Step 1 of 2: red": write the
   failing tests for the plan slice first, change only tests and the smallest
   stubs they need, and leave them failing.
2. **Green.** A fresh session (port of tamma-desktop #522) gets the whole
   instructions again plus "Step 2 of 2: green", which lists the test files red
   wrote. The agent makes them pass by changing the code. Resuming red's session
   would pile red's turns on top of green's own inputs until the session
   compacts and drops them. Red's second turn (after a refusal) is the same
   step, so it resumes red's session.

Between the turns, the runner lists the test files red added or changed (since
the commit the run started from) and hashes each one whole, with line ends made
LF, so a CRLF checkout is not an edit. A test file is named by the common
layouts (`test/`, `tests/`, `Tests/`, `__tests__/`, `spec/`, `e2e/`,
`testdata/`, `__mocks__/`, `__fixtures__/`, `Foo.Tests/`; `*.test.*`,
`*.spec.*`, `*_test.*`, `*_spec.*`, `*.cy.*`, `test_*.py`, `conftest.py`,
`*Test(s).cs/java/kt/swift`, `*Test.js/ts/php`, `*Spec.scala/kt`). Jest
`__snapshots__` and build or cache output (`bin/`, `obj/`, `__pycache__/`,
`TestResults/`, `coverage/`, `target/` ...) are not guarded, since a test run
rewrites them. The hashes stay
in the script's memory, so the agent cannot rewrite them.

After green, the runner checks each one: the working tree, the file as HEAD
holds it if green committed, and no skip-worktree or assume-unchanged bit that
would keep an edit out of `git add -A`. If one changed or was deleted, the run
fails with `red-tests-edited: <files>` and nothing is pushed, even when green
stopped at a provider limit (which would otherwise push partial work). The issue
cycle's debug retry gets that message. If the red tests cannot be listed (or a
name holds a line break), the run fails before green.

Not guarded: tests from earlier tasks (a later task may extend them in its own
red step) and tests green adds. Fixes, infrastructure actions and reviews run
once, as before.

## Measured tests (runner 1.14.0+)

In a red/green run the runner runs the project's tests itself after red and
after green (port of tamma-desktop #553/#574). It reads which tests ran, passed,
failed and were skipped from the test runner's own machine-readable report. It
never reads test sources.

| Project | Command | Report |
|---|---|---|
| `package.json` with vitest | `npx --no-install vitest run --reporter=json` | `jest-json` |
| `package.json` with jest | `npx --no-install jest --ci --json` | `jest-json` |
| `package.json` whose `test` script is `node --test` (runner 1.18.0+) | `node --test --test-reporter=junit` plus the script's own paths and flags | `junit-xml` |
| `go.mod` | `go test -json ./...` | `go-json` |
| `Cargo.toml` | `cargo nextest run --message-format libtest-json` when nextest is installed, else `cargo test` | `libtest-json` / `lines` |
| `pytest.ini`, `conftest.py`, or pytest in `pyproject.toml` / `setup.cfg` / `tox.ini` | `python3 -B -m pytest --junitxml` | `junit-xml` |
| `*.sln`, `*.slnx` or `*.csproj` at the root | `dotnet test --logger trx` | `trx` |

A repository can name its own command in `.tamma/config.json`:

```json
{ "testCommand": "pnpm vitest run --reporter=json --outputFile=\"$TAMMA_TEST_REPORT\"", "testReport": "jest-json" }
```

The command writes its report to `$TAMMA_TEST_REPORT` (a folder for `trx`).
`testReport` is one of the formats above; without it, the output lines are read.
The config is read from the commit the run started from, so the agent cannot
change which command measures it. Reading the output lines (`cargo test`,
`go test -v`, `pytest -rA` shapes) is only a fallback, recorded as `source:
"lines"`. A report that is missing or unreadable falls back to the lines. When nothing
is read, the phase is `source: "none"` with a `reason` (`no_test_command`,
`parser_unavailable` when there is no Python 3, `parser_failed`,
`nothing_readable`), and it never counts as a pass.

The tests run without the agent keys: every environment variable whose name
says it is a secret is removed first. A run is limited to the repository
variable `TAMMA_TEST_TIMEOUT_SECONDS` (default 900); a run that ignores the
stop signal is killed 10 seconds later. Measuring never fails a run.

Results are counted by each test's full name, and a retried test counts once,
by its last result. A `package.json` without vitest, jest or a `node --test`
script does not stop the other checks. `package.json` is read from the commit
the run started from, like the config; one the commit does not have (a branch
that adds it) is read from the working tree. A `node --test` script is used only
when the rest of it is paths and flags (letters, digits, spaces and
`_./:@,=*?+-`) without its own `--test-reporter` or `--watch`; otherwise set
`testCommand`. The runner names each node test `<file> > <describe> > <title>`
from the JUnit report (node 22 names no file: `<describe> > <title>`), so a
title built in a loop is read as it ran (port of tamma-desktop #508). A name a
JUnit report holds twice keeps its worse result. A TRX data-driven test counts its rows, and a test that could
not run counts as failed.

Each phase becomes one entry of `result.json` `tests`: `phase`, `source`,
`format`, `exit_code`, `timed_out`, `counts`, at most 100 names of at most 200
characters per list, and the last 2000 characters of the output. The tail is
redacted with the rest of the result, and `tests` is null when the workspace
details are withheld. The engine records each entry as an
`AGENT_RUN.TESTS.MEASURED` event. The agent's code runs inside the tests and the
agent can write the runner temp folder, so this is evidence, not a trusted
verdict.

## Red and green checks (runner 1.15.0+)

The runner judges red and green from the tests it measured, never from what the
agent says (port of tamma-desktop #553/#574). After red it measures a
**baseline**: red's work is set aside (`git stash -u`; ignored files such as
dependencies stay), the tests run at the commit the run started from, and red's
work is put back (the start commit exactly, then red's stash; a run stopped
during the baseline puts it back on exit). If it cannot be put back, the run
fails. Red's tests are then sorted. A test skipped (or absent) at the baseline
counts as new, so red may turn on a skipped test. A report that lists no tests
is a measured zero, so a project's first test is checked too:

| List | Meaning | Effect |
|---|---|---|
| `new_failing` | new tests that fail | at least one that is not a guard is required |
| `broken` | passed at the baseline, fail after red | refuses red: red changes tests and stubs only |
| `environment` | fail at the baseline too | recorded; not red's fault |
| `already_passing` | new tests that pass before the code exists | refuses red, unless a guard |
| `guards` | new tests with `[guard]` in their name | may pass at red: they check a constraint that is already true |

A refused red gets one more red turn (the same session) with a note naming the
tests. Refused again, the run fails with `red-refused: <reasons>` and nothing is
pushed. After green, every test red added (new failing tests and guards) must
pass, or the run fails with `green-tests-failing: <tests>`. When red's phase
read nothing (`source: "none"`), the check is `unverified`: it is never a pass,
and the run goes on without a refusal. Once red was measured, a later phase
that reads nothing (a build failure) does not make it unverified: a second red
stays refused, and a green leaves red's tests failing.

`result.json` `test_check` carries `red` (`outcome`, `attempts`, `reasons` and
the lists above) and `green` (`outcome`, `failing`), at most 100 names per
list. The runner writes it from memory after every verdict and on exit, so a
file an agent turn wrote there is replaced. The engine records it as one
`AGENT_RUN.TESTS.CHECKED` event: status `error` for a refused red or a failed
green, `success` only when both passed, and `partial` otherwise (unverified, or
a run that stopped before green was checked). TRX names carry the test's class.

## Exact strings (runner 1.16.0+)

Final acceptance's verify run (`task=review`) can carry `plan.json`
`exactStrings`: `[{id, item, text}]`, the quoted strings the request asks the
program to show exactly as written (port of tamma-desktop #574, round 5). The
verifier only reads the change, so the runner shows each string at runtime.

A review holds the agent key and reads untrusted code, so it runs nothing. The
check runs the branch's code, so it runs last in the agent's job, in the step `Check exact
strings` (`run-claude-code.sh --exact-check`): after the report is handed over and
after every step that holds a secret, with no secret in its environment. Its
tests cannot reach a key or change the review's result. It runs only when the
review succeeded and the plan has strings (at most 50). It:

1. installs dependencies when `node_modules` is missing (`npm ci`, or pnpm/yarn
   with a frozen lockfile), or runs `.tamma/config.json` `installCommand`;
2. finds each string in the lines the change added (from the merge base with
   `origin/<baseBranch>`), in regular files outside tests, snapshots and build or
   dependency output and prose documents (`.md`, `.rst`, `.adoc`), outside
   comments (when the branch adds no commit of its own, every tracked file of
   those counts). When none holds it (a string the code builds at run time),
   it finds the string as the expected value of an assertion in the test lines
   the change added instead (runner 1.24.0+, port of tamma-desktop #627):
   `assert.equal(got, "…")`, `expect(got).toBe("…")`, `assert_eq!`,
   `self.assertEqual`, `assert got == "…"` and the like. Only an expected value
   counts, and only when nothing else in the same test, or outside every test,
   writes it (an input, an `expected` constant, a stub); fixture, mock, data and
   helper files never count. The entry then has `in_tests: true`;
3. runs the tests once unchanged (the baseline, with the test command from the
   base commit's config);
4. changes one character of the string at the first, the last and an inner point
   (the first inner space, else the first inner symbol, else the middle), one at
   a time, runs the tests after each change, and puts the file back.

A string is `proven` when, at one place, a test that passed at the baseline
fails at every point. Up to three places are tried (`cap_hit` when there were
more). Otherwise it is `not_proven`, `no_literal` (not written in the added
code, nor as an expected value in the added tests), `baseline_failing` (no test passed at the baseline) or `not_measured`
(no test command, nothing readable, or a timeout). Only a test that passed at
the baseline counts, so an old failure neither proves nor hides anything.

A run counts as catching the change only when the test command exited with a
failure on its own (exit 1–125: not 0, not a timeout or a kill) and its output
shows no build, parse or collection error (`SyntaxError`, `error TS`,
`error CS`, `Test suite failed to run`, `ERROR collecting` and the like; runner
1.18.0+, port of tamma-desktop #574 round 6). A sign counts when it shows on
more lines than in the baseline's output (so a passing test named "throws
SyntaxError" does not), with colours removed, and not when the string itself
holds it (its failing assertion prints it). A changed character that breaks
the build is not a test noticing it.

The runner reads and writes only a regular file whose path is plain names
inside the checkout, with no link on the way (not the file, not a folder), and
checks it again before each change and before putting
it back. A test run that swaps the file, or its folder, for a link stops the
check: nothing is written through the link and no verdict is uploaded.

The step `Upload exact-string check` uploads `$RUNNER_TEMP/tamma-exact-check.json`
as the artifact `tamma-exact-check`: `{ms, exact_check: [...]}`, each string by
id with its outcome, the places tried and each run (`place`, `point`, `caught`,
the failing tests, at most 20 names, and `ms`). It never holds the string. The
branch's code ran before it was written, so Tamma reads it with the same caps
as the result, and a string is proven only by a run that caught the change.
The engine records one `AGENT_RUN.EXACT_STRING.CHECKED` event per string, and
final acceptance makes every entry with a string that is not proven `unmet`.
`ms` becomes the run's last phase, `exact`.

### Reuse (runner 1.17.0+)

Mutation runs happen once, not on every verify run (port of tamma-desktop #574).
Each entry also carries `text_sha256` (the string's SHA-256), `change_sha256`
(runner 1.18.0+: the SHA-256 of the test command and the whole diff from the
merge base, outside `.tamma/`; every tracked file when the branch adds no
commit of its own), `files` (every
file the change added or changed, tests included, that holds the string, as
`{path, sha256}`, at most 50) and `reused`. When Tamma dispatches a verify run,
it adds the last verdict recorded for that string on the same issue
(`AGENT_RUN.EXACT_STRING.CHECKED`, matched by the string's hash) as
`exactStrings[].previous`: `{outcome, places, cap_hit, change_sha256, files}`, if it still
fits GitHub's dispatch input limit, and only from this issue's events. The
runner keeps a `proven` or `not_proven` verdict, with `reused: true` and no
test run, only for the same `change_sha256` (another test command or any other
edit measures it again; a verdict without it is never kept) and when the files
holding the string now are exactly those files (at
least one) with the same hashes. Any change to one of them, or a new file
holding the string, measures it again, and so does a string held by more than
50 files or holders that could not be read (no files are recorded then).
`no_literal` runs no test, so it is looked up again; `baseline_failing` and
`not_measured` are always measured again. Tamma reads a reused proof only with
its hash, its change hash and files, and never a new proof without a run that caught the
change.

## The live channel to Tamma (runner 1.19.0+; tool approvals 1.20.0+)

A run talks to the tenant's Orchestrator on Tamma's server over one WebSocket
(`scripts/tamma-channel.sh`). The connection is outbound from the job only; the
runner needs no open port.

1. When the server has a public channel URL (`RunnerChannel:PublicUrl`), Tamma
   adds `channel: {url, tenantId, audience}` to `agent_config_json`. None of it is
   secret (public repositories show the inputs). Without it the channel is off:
   the `tamma-channel` job is skipped and the run goes on as before.
2. The `tamma-channel` job (`permissions: contents: read, id-token: write`) fetches
   only `tamma-channel.sh` from the dispatched commit, checks its pinned hash, and
   runs `tamma-channel.sh open`: it requests the job's GitHub OIDC token for the
   channel's audience and sends it to `POST /api/runner/channel/session` with the
   tenant and session ids. Tamma checks the token (GitHub's signature, issuer,
   audience, expiry), that a run for that session is pending in that tenant, and
   that the token's repository, workflow (the dispatched file on the dispatched
   branch) and event (`workflow_dispatch`) match it. That dispatch binds to that
   Actions run. Tamma answers with a ticket: the session signed by the server,
   single use, good for 15 minutes. It goes to the job output. Tamma records the
   run a moment after dispatching it, so `unknown_session` is retried for up to
   two minutes.
3. In the agent's job, `Open Tamma channel` starts the channel in the background
   with that ticket (passed in a private file the channel reads and deletes),
   and `Close Tamma channel` closes it after the report is handed over and waits
   until it has ended, before the exact-string check runs the branch's code.
4. The socket's first message is `auth` with the ticket (never in the URL).
   GitHub shows a step's inputs in the job log, so a ticket opens one socket
   only. The `welcome` answer carries a run token (good while the run is
   pending, at most 6 hours); the channel keeps it in memory to reconnect, and
   it is never in a log.
   Every message is `{"v":1,"id","type","replyTo","data"}`. A lost socket
   reconnects (1 s to 30 s apart) and resends unanswered messages with the same
   id; Tamma keeps its recent answers, so a resent message gets the same answer
   (or waits for it, if it is still being decided) and is never decided twice.
   A socket with no `welcome` within 15 s is dropped and tried again. Close code
   4401 (a bad or spent ticket or token, or the run has ended) is retried three
   times, then the channel stops; 4409 means a newer socket took over.
5. `tamma-channel.sh request TYPE JSON [TIMEOUT_MS]` sends one message and prints
   one typed result: `ok` with the reply (exit 0), `unreachable` (exit 3: never
   reached the server, or the channel is off) or `timeout` (exit 4: sent, no
   answer). A caller that needs an answer fails closed on 3 and 4.

The runner reports `run.progress` (`started`, `finished`), and from 1.20.0 the
agent asks Tamma before each tool call:

- When the run has a channel, `run-claude-code.sh` runs Claude Code with
  `--permission-mode default` and a `PreToolUse` hook for every tool
  (`tamma-channel.sh hook`) instead of `bypassPermissions`. The hook sends
  `tool.approval` (`tool`, and only the input fields Tamma reads: `command`,
  `subcommand`, `file_path`, `path`, `notebook_path`; file contents never leave
  the runner) and lets the call run only on Tamma's `allow`. A `deny`, no answer
  within `TAMMA_ASK_TIMEOUT_MS` (default 30 s, clamped to 0.1 s to 10 min), an
  unreachable or closed channel, a field over 64 KB, or any failure of the hook
  itself (it then exits 2, which blocks the call) refuses the call with the
  reason, and the agent goes on without it. Nothing falls back to
  `bypassPermissions`. The hook's timeout is 30 s past the wait, so Claude Code
  never kills it first. The run's settings set `disableAllHooks: false`, which
  outranks the repository's own `.claude` settings, and
  `TAMMA_CLAUDE_EXTRA_ARGS` cannot pass `--setting-sources`. From 1.21.0 every
  Claude Code tool maps to a Tamma action and goes to the hook, including web
  reads, the to-do and task lists, plan mode, skills, tool search and subagents
  (the levels are in the wiki's Runner-Channel page). From 1.22.0 no tool is
  turned off: the agent's question (`AskUserQuestion`) goes to the Orchestrator
  over the channel as `agent.question`.
- The agent's question (1.22.0+). The hook keeps the question as one line in
  `TAMMA_QUESTION_FILE` (in the private agent home) and stops the agent
  (`continue: false`). The run then ends cleanly: failure kind
  `waiting_on_person`, error `waiting-on-person: <question>`, and the work so
  far is committed as partial and pushed. The task waits on a durable bookmark,
  with no job held open and no deadline, until the person answers
  (`POST /api/adl/agent-run/rerun` with `answer: reply` and their words in
  `note`, or `stop`); the step then runs again on the same branch with every answer so far in
  `plan.json` (`agentAnswers`), which the runner puts in the instructions. No
  answer from the channel ends the run the same way: the question reaches
  Tamma in the run's result. A run with no channel still gets the hook, for
  `AskUserQuestion` only, so its question stops it the same way. A review never
  asks.
- Where a call runs (1.23.0+). With each tool approval the hook also sends
  `context`: the call's working folder (`cwd`), the workspace
  (`GITHUB_WORKSPACE`), the runner's temp folder (`RUNNER_TEMP`) and `HOME`,
  absolute folders only. The server's shell reader (Desktop's
  `tamma-shell-reader`, once pinned) reads a shell command against them, so a
  read or write outside the run is graded as one.
- A channel that is not connected when the agent starts stops the run (exit 70)
  before the agent runs.
- A run without a channel keeps `bypassPermissions`, as before.

The channel's folder (`$RUNNER_TEMP/tamma-channel`, mode 700) holds its local
socket and a log of message types and ids: no token, no message content, no
tenant id. Every message is a DCB event in the tenant's stream on Tamma's side
(`RUNNER.MESSAGE.RECEIVED` / `SENT`, `RUNNER.CHANNEL.CONNECTED` /
`DISCONNECTED`, `RUNNER.CHANNEL_SESSION.OPENED`), tagged with the tenant,
session, run and repository; a refused session request is a platform-scope
`RUNNER.CHANNEL_SESSION.REFUSED`. The channel needs Node.js 22 (the agent's job
sets it up).

## History

Story 19-1 wrote this contract and left it `ready-for-dev`; the files were never
authored, so every hosted dispatch hit `WorkflowNotFound`. Story 40-1 ships them.
19-1 is delivered by 40-1.
