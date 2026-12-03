---
title: "Workflow: Project Setup"
---

**Definition ID:** `project-setup`
**Class:** `ProjectSetupWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ProjectSetupWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/ProjectSetup/ProjectSetup.cs`
**Platform steps:** `apps/tamma-elsa/src/Tamma.Api/Services/ProjectSetup/ProjectSetupService.cs`

## Purpose

Project setup gets an existing repository ready for Tamma. It writes the project's conventions and environment list to `.tamma/config.json`, installs the Tamma agent runner, and checks that the project has CI and a sound `.gitignore`. Everything lands in one pull request that a person merges.

- **Setup is not required before work.** Tamma works on a repository with defaults until setup runs. Setup adds the conventions every prompt uses and the runner the coding agent needs.
- **v1 attaches existing repositories.** It does not create repositories.
- **A person picks the conventions.** The flow suggests a template from the files at the repository root. The person picks one, edits its text, and lists the environments.
- **Tamma never merges the setup pull request.** A person does.
- **Tamma does not add CI or `.gitignore` itself.** When either is missing, setup files an issue. That issue goes through the normal issue cycle like any other work, with the tools the project already uses.
- **Tamma never reads the agent key.** The runner uses the `ANTHROPIC_API_KEY` repository secret, which the person adds in GitHub.

## Who starts it

A tenant owner or admin starts it from the dashboard's "add project" (`POST /api/project-setup/start` with `{ "repository": "owner/name" }`). A repository the tenant cannot reach is refused (403) before anything starts. One run per repository; a start while a run is going is ignored. Run it again to repair a setup.

## Inputs and outputs

| Input | Meaning |
|---|---|
| `repository` | `owner/name` |
| `tenantId` | Tenant GUID (from the caller, never the body) |

Outputs: `outcome` (`ready`, `cancelled`, `needs-human`, `failed`), `detail`, `prNumber`.

## Flow

```
Check inputs -> PROJECT.SETUP.STARTED
Scan the repository (default branch, root files, existing .tamma/config.json, runner state)
  scan fails -> failed
Suggest a convention template from the root files (StackDetector)
PROJECT.CONVENTIONS.REQUESTED (requestId, suggestion, current choices)
HUMAN: pick conventions                       no answer -> stays pending, nothing written
  cancel -> cancelled; an unusable answer -> failed
PROJECT.CONVENTIONS.SELECTED
Bootstrap pull request from tamma/project-setup      (effect:git.project-setup.bootstrap, level 35)
  .tamma/config.json (conventions, conventionTemplate, environments; other fields kept)
  + the agent runner files that are missing or at another version
  nothing to change -> no pull request, go to the check
  could not open -> failed
PROJECT.BOOTSTRAP_PR.OPENED
HUMAN: merge the pull request on the platform
  not merged within the merge SLA -> needs-human (merge it, then run setup again)
Read-only agent run on the default branch: devops / check-project-setup, task investigate
  "does the project run CI on pull requests? does .gitignore cover the stack?"
  no report (for example the agent key secret is missing) -> needs-human
CI or .gitignore missing -> file an issue for each (create-issues, label tamma:setup)
  issues not filed -> needs-human
PROJECT.CI.CONFIGURED -> PROJECT.SETUP.READY (ready)
```

Every other ending emits `PROJECT.SETUP.FAILED` with the outcome and the reason.

## Picking the conventions

The flow emits `PROJECT.CONVENTIONS.REQUESTED` with a `requestId`, the suggested template, and the template and environments an existing config already holds. The dashboard form shows the templates from `GET /api/convention-templates`, preselects the suggestion, and lets the person edit the text. It answers with:

```
POST /api/project-setup/conventions          (tenant owner or admin)
{ "repository": "owner/name", "requestId": "...",
  "decision": "select",                      // or "cancel"
  "templateKey": "go", "conventions": "<edited text>",
  "environments": ["local", "prod"] }        // optional; default local, prod
```

The conventions text is at most 20,000 characters: later flows pass it into every agent dispatch, whose input is capped at 64 KB. The answer reaches only a wait in the caller's own tenant, for that repository and request id. There is no timeout.

### Environments

`environments` is a list of lowercase names, up to 10. Gates read it through the access table: `local`, `dev`, `qa` and `staging` are labels it knows; any other name counts as **prod**. The hosting flow uses the same list.

### The config file

```json
{ "conventions": "<edited template text>",
  "conventionTemplate": "go",
  "environments": ["local", "prod"] }
```

Other fields in an existing file (for example `release`) are kept. A file that is not a JSON object is not overwritten: setup fails and a person fixes it.

## The bootstrap pull request

- Branch `tamma/project-setup`, into the default branch. Never a direct push.
- An open setup pull request is reused on a re-run. The new answer is merged into the config already on that pull request's branch, so edits made on the pull request are kept.
- If `tamma/project-setup` exists with no open pull request, setup stops (`SETUP_BRANCH_EXISTS`) and never deletes it. A person deletes or renames it, then runs setup again.
- Runner files edited locally are kept and listed in the pull request. Files at another version are replaced.
- Writing `.github/workflows/` needs the GitHub App's `workflows: write` permission.
- GitLab and platforms without file commits are refused: the runner is a GitHub Actions workflow.

## Webhooks

The SaaS GitHub App already delivers the repository's events (the merge that resumes this flow arrives that way), so setup registers nothing.

## Events

| Event | Data |
|---|---|
| `PROJECT.SETUP.STARTED` | — |
| `PROJECT.CONVENTIONS.REQUESTED` | `requestId`, `suggestedTemplate`, `currentTemplate`, `currentEnvironments`, `runnerState` |
| `PROJECT.CONVENTIONS.SELECTED` | `template`, `suggested`, `environments`, `conventionsChars`, `approver` |
| `PROJECT.BOOTSTRAP_PR.OPENED` | `changed`, `files`, `kept`, `prUrl` (tag `prId`) |
| `PROJECT.CI.CONFIGURED` | `ci`, `ciFiles` (count), `gitignore`, `issuesFiled` |
| `PROJECT.SETUP.READY` | `template`, `environments`, `detail` |
| `PROJECT.SETUP.FAILED` | `outcome`, `detail` |

The conventions text is never put in an event.

## Governance

| Key | Kind | Where |
|---|---|---|
| `effect:git.project-setup.bootstrap` | dial, level 35 (like the runner install) | `POST /api/v1/git/{owner}/{repo}/project-setup/bootstrap`, engine only, bound and enforced |
| `effect:project.setup.start` | machinery (a person's command) | `POST /api/project-setup/start` |
| `effect:project.setup.conventions` | machinery (a person's answer) | `POST /api/project-setup/conventions` |

The scan (`GET /api/v1/git/{owner}/{repo}/project-setup/scan`, engine only) is a read and has no key.

## Not in this version

- Creating new repositories.
- A Desktop version. Desktop sets up a project on the user's machine (`git init` or attach, a local first commit); that belongs to Tamma Desktop.
- The dashboard form itself; the API above is its contract.

---

_See also: [Workflows](Workflows) · [Release](Workflow-Release) · [SaaS home](Home)_
