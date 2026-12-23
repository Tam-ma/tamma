# GitHub integration

Tamma SaaS is coming soon. The backend uses a GitHub App to connect repositories. Coding agents run in GitHub Actions using the team’s own AI keys. See the [pull request workflow](Workflow-Pull-Request).

## Connecting the GitHub App

An owner or admin starts the install from Tamma. The installation is linked to their organization when all of this is true:

- The person comes back from GitHub with the install link Tamma made for them and this organization. It works once, for ten minutes.
- They are still an owner or admin of the organization.
- GitHub confirms them by their GitHub id: the signed `installation` webhook names them as the person who installed the app, or the app is installed on their own GitHub account. They sign in to Tamma with that GitHub account.
- The installation is not linked to another organization. To move one, uninstall the app on GitHub and install it again.

The installation's key and the repository secrets are issued after that. Otherwise a page says what is missing and what to do.

An install made without being signed in to Tamma stays unlinked. The person who made it connects it from the page they land on, with the same checks. A suspended installation stays suspended until GitHub says it is active again.

A GitHub connection made with a personal access token takes the owner's name. A number there has to be a GitHub App installation of the same organization.

## Connected repositories

A repository is registered for access rules when it is connected through the GitHub App. New ones are open to the whole organization until an admin restricts them.

Tamma knows a repository by GitHub's id. After a rename or a transfer within the same organization's installations it keeps its visibility and its grants. Documents, tasks and runs saved under an earlier name follow the same rules. If another repository takes that earlier name, records that hold only the name are shown to people who may read both.

Every webhook GitHub sends about a repository (an issue, a pull request, a push, a workflow run) carries that id and the current name, so Tamma follows a new name from the first one that arrives. It also registers a repository whose registration failed. A name the repository had before is never put back by an old or repeated webhook.

**Optional setting:** in the GitHub App's settings, under "Subscribe to events", tick **Repository**. A new name then arrives right away instead of with the next webhook, and a repository that takes back a name it had before is shown under it.

## Issue comments

When a request is unclear, the [Single Issue Cycle](Workflow-Single-Issue-Cycle) asks clarifying questions on the issue and waits. A reply on the issue resumes the wait right away only if GitHub delivers issue comment events to Tamma.

**One-time setting:** in the GitHub App's settings, under "Subscribe to events", tick **Issue comment**. This setting lives in the App's settings on GitHub, not in this repository. Without it, replies on the issue don't resume the wait. If a reply doesn't resume the wait and the wait times out, re-queueing the issue reads the replies posted since the questions, including that one.

Only the issue author, the repository owner, or someone with write access can answer. See [Who may answer](Workflow-Clarifying-Questions#who-may-answer).

## The Tamma agent runner

The coding agent, the code review and the security scan run in the team's own GitHub Actions, through a workflow Tamma installs in the repository: `.github/workflows/tamma-agent.yml` and the scripts under `.github/tamma/scripts/`. Agent keys are repository secrets. They stay on the runner; Tamma never sees them, and the agent gets only the address of a proxy that holds the key.

### Upgrading to runner 1.28.0

**Existing installations must upgrade.** Tamma no longer starts a run on an older runner: the dispatch is refused with `RUNNER_OUTDATED`.

From 1.26.0 the run has [two jobs](Agent-Dispatch#two-jobs-one-works-one-delivers-runner-1260). The agent's job can only read the repository. A second job, on a clean checkout, commits and pushes the agent's changes and writes the result.

From 1.27.0 the agent runs as a user of its own and [cannot read the model provider's key](Agent-Dispatch#two-jobs-one-works-one-delivers-runner-1260). Tests that need `sudo` or Docker do not work in the agent's job; they still run in CI on the pushed commit.

From 1.28.0 the agent's job reaches only [listed addresses](Agent-Dispatch#two-jobs-one-works-one-delivers-runner-1260). If the project needs others (a database, a private registry, a test service), set `TAMMA_ALLOWED_HOSTS` before you upgrade.

How to upgrade:

1. Install the files (they change as a set; `deliver-changes.sh`, `agent-user.sh` and `agent-network.sh` are new):
   - With the GitHub App: `POST /api/v1/repos/{owner}/{repo}/runner/install` with the body `{"upgrade": true}`. It opens a pull request.
   - Without the App: run `apps/tamma-elsa/runner/github-actions/install-runner.sh --repo <path> --upgrade` from a Tamma checkout and commit the files.
2. Merge them into the **default branch**. The second job takes its scripts from there.
3. Merge the default branch into the other branches pull requests target, and into open work branches.

If the default branch has other delivery scripts than the dispatched branch, the run stops before the agent starts and says so.

**Open work branches.** A person has to merge the default branch into each work branch that is still open, so that it gets the new workflow file. Tamma starts no run on a branch with the old runner.

**Self-hosted runners.** The two jobs need separate machines, or machines made new for each job. On a shared machine, something the agent leaves behind could still be there when the second job starts. So the second job runs on GitHub's `ubuntu-latest`, also when `TAMMA_RUNNER_LABEL` is set for the agent's job. To use your own machines for it, set the repository or organization variable `TAMMA_PUSH_RUNNER_LABEL` to their label. They need Git 2.38 or newer, `jq` and `gh`. The machines of the agent's job need Linux, `python3`, `iptables`, `setfacl` and passwordless `sudo` for the runner's user; without them the run stops before the agent starts and says so. They must reach the model provider directly (`HTTPS_PROXY` is not used). A run removes other users' write access from the machine's program folders and leaves it that way.

**Database secrets.** The runner knows one secret per environment and an optional read-only one, for example `TAMMA_DB_PROD` and `TAMMA_DB_PROD_RO`. Rename a secret with any other ending. See [Database](Workflow-Database).

### Runner 1.4.0: conflict resolution

Runner 1.4.0 adds the `resolve-conflicts` task used by [Branch Sync](Workflow-Branch-Sync). The runner stops before starting the agent if a migration or CI configuration file conflicts. For other files, it checks the agent's resolution report and the staged changes before pushing. An incomplete resolution goes to a person.

### Reviews and scans

The [Code Review Panel](Workflow-Code-Review-Panel) and the [Security Scan](Workflow-Security-Scan) run the copy of the runner on the pull request's **base branch**, so that branch needs the current runner too.

- Review and scan runs take the workflow and the scripts from the base branch. The branch they judge is checked out only to be read.
- The workflow file pins the SHA-256 of every runner script. A review or scan job checks the base branch's scripts against those hashes first. If one does not match, nothing runs: the review is unreadable and the scan is unavailable. If you change a script on purpose, update its hash in `tamma-agent.yml` in the same commit.
- A review reads only the checkout. It needs claude-code 2.1.257 or newer; with an older CLI the review fails.
- Before the result leaves the runner, the values of secret environment variables (names containing KEY, TOKEN, SECRET, PASSWORD, PASSWD or CREDENTIAL) are removed from it. A review in which one was found becomes `request_changes`.

**Protect the base branch.** The delivery job's token can write to the repository. Add a branch protection rule or ruleset on every branch that pull requests target, so that `github-actions[bot]` cannot push to it. The hash check stops a changed script from running; branch protection stops the push.
- Review and scan runs hold a read-only token and no longer comment on the issue. Tamma posts their results on the pull request.
- The run title ends with the Tamma session id, so Tamma can match a finished run to the right pull request.

Until the base branch has the current runner, Tamma does not review or scan pull requests there. The cycle comments "Upgrade the Tamma runner to 1.28.0 to enable code review and security scan" on the issue and the pull request and hands the issue to a person. It does not end in an error.

Optional repository variables for the scan:

| Variable | Meaning |
|----------|---------|
| `TAMMA_SCAN_DOTNET` | `true` turns on the .NET dependency check. It is off by default because `dotnet restore` runs code from the branch under scan. A repository with a `.csproj`, this left off and no GitHub dependency graph always gets `unavailable` from the scan |
| `TAMMA_SCAN_NPM_REGISTRY` | The registry `npm audit` asks (default: the public npm registry) |
| `TAMMA_GITLEAKS_VERSION` | The gitleaks release the scan downloads when the runner has none |
| `TAMMA_SEMGREP_CONFIG` | The semgrep rules to use, when semgrep is installed |
