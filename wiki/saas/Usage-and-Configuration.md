# Usage & Configuration

> This page covers the hosted (SaaS) Tamma only. Running Tamma on your own machine, and the `tamma` CLI, are part of [TammaDesktop](https://github.com/Tam-ma/tamma-desktop).

How to configure the hosted Tamma: the per-repo `.tamma/config.json`, convention templates, the prompt-override store, provider/platform and KB/RAG configuration, and BYOK (bring-your-own-key).

Related: [Installation & Setup](Installation) · [API Reference](API-Reference) · [Architecture](Architecture) · [Prompt Store (Epic 27)](Epics/Epic-27-Prompt-Store).

## How Tamma runs

The hosted Tamma is the `tamma-api` and Elsa engine containers plus the `tamma-engine` worker (see [Installation](Installation)). There is one mode: every request belongs to a **tenant** (an organisation). Tenant roles are `owner`, `admin` and `member`. What each role may change is set per area by the permission matrix (`Tamma.Api/Auth/Permissions.cs`): for example prompts, conventions, agents and platforms are editable by admins and owners, while `/api/config/*` settings are visible to admins and owners and editable by owners only. Work starts from the GitHub App (issue assigned or labelled) or from the dashboard; there is no server-side CLI.

## Per-repo config: `.tamma/config.json`

Each repository can customise Tamma with a file in `.tamma/`. Two readers use it:

- **The Elsa engine** reads it through `GET /api/engine/repo-config?repo=owner/name` (`EngineEndpoints.GetRepoConfig`). It fetches the file through the tenant's Git platform, trying `.tamma/config.yaml`, `.tamma/config.yml`, then `.tamma/config.json`, on the `main` branch unless a branch is passed (the conventions reader passes none, so a repo whose default branch is not `main` gets `{}`). It returns `{}` when the file is missing, invalid or no platform is reachable. The engine uses only `conventions`, `release` and `observability`.
- **The `tamma-engine` worker** reads `.tamma/config.json` from its checkout and uses the other fields below, resolved as defaults → repo file → environment variables.

All fields are optional.

| Field | Type | Purpose |
|-------|------|---------|
| `engine` | object | `pollIntervalMs`, `ciPollIntervalMs`, `ciMonitorTimeoutMs`. (`approvalMode` is forced to `auto` on the server.) |
| `roles` | `Record<roleName, IRepoRoleConfig>` | Per-role overrides (see below). |
| `phaseRoleMap` | `Record<phase, roleName>` | Maps a workflow phase to an agent role. |
| `security` | object | `sanitizeContent`, `validateUrls`, `gateActions`, `maxFetchSizeBytes`, `blockedCommandPatterns[]`. |
| `conventions` | `string` | Project coding conventions (see below). |
| `github` | object | `issueLabels[]`, `excludeLabels[]`, `botUsername`. |

`IRepoRoleConfig` (per role): `provider` (required — a provider key such as `anthropic` or `openai`), `model?`, `allowedTools?[]`, `maxBudgetUsd?`.

### The `conventions` field and `{{conventions}}`

Prompts render conventions through the `{{conventions}}` template variable (the published prompts have a `## Conventions\n{{conventions}}` block; `LlmCallWorkflow` supplies the resolved value). When a step has an action, the value comes from the convention store (below) (tenant override → system default); the repo's `conventions` string is used only when no action is given (`ResolveConventionsActivity`). You typically start from a **convention template** (below), customise it, and save it as a tenant override or in the repo file.

## Convention templates

Starter convention documents you can adopt and edit. Exposed **unauthenticated** (metadata is `{key, name, description}`; the full body is under `conventions`):

```
GET /api/convention-templates            # list all (metadata only)
GET /api/convention-templates/{key}      # full template (404 on unknown key)
```

Definitions live in `apps/tamma-elsa/src/Tamma.Api/Services/Conventions/ConventionTemplates.cs`. The catalogue ships **46** templates in four groups (the "20 templates" you may have seen refers only to the language/framework subset):

- **Language / framework (20):** `typescript-node`, `typescript-react`, `typescript-react-native`, `python`, `python-django`, `python-fastapi`, `go`, `rust`, `java`, `kotlin`, `csharp`, `swift`, `swift-uikit`, `dart-flutter`, `c`, `cpp`, `ruby-rails`, `php-laravel`, `elixir-phoenix`, `scala`
- **Action-triggered (11):** `action-write-code`, `action-review-code`, `action-design`, `action-write-tests`, `action-debug`, `action-refactor`, `action-document`, `action-plan`, `action-context-scan`, `action-triage`, `action-deploy`
- **Role-triggered (8):** `role-security-reviewer`, `role-architect`, `role-qa-engineer`, `role-devops-engineer`, `role-tech-lead`, `role-developer`, `role-product-owner`, `role-tech-writer`
- **Cross-cutting (7):** `universal-safety`, `universal-quality`, `git-conventions`, `error-handling`, `api-design`, `database-conventions`, `observability`

### Convention store (DB-backed, tenant/system overrides)

Separate from the static templates, a DB-backed convention store resolves conventions per `(role, action)` with tenant and system-default layers:

```
GET  /api/conventions/                          # list resolved
GET  /api/conventions/defaults                  # system defaults
GET  /api/conventions/defaults/{role}/{action}
POST /api/conventions/resolve                    # resolve for (role, action)
GET  /api/conventions/registry/{roles|actions|role-actions}
GET  /api/conventions/{role}/{action}            # resolved
PUT  /api/conventions/{role}/{action}            # tenant override  (ConventionManage)
DELETE /api/conventions/{role}/{action}          # (ConventionManage)
# platform-owner system defaults:
PUT/DELETE /api/admin/conventions/{role}/{action}
POST       /api/admin/conventions/{role}/{action}/reset
```

## Prompt-override store

The default prompts are written in `Tam-ma/flows` (`prompts/`) and published to the signed flow store. The API reads them from there, checks the signature and each file's hash, and keeps the last good set in Postgres, so it also works while the store is offline. A new version is used without a restart. Tenants override the defaults.

Settings (the same names as the Brain cells):

| Variable | |
|---|---|
| `TAMMA_BRAIN_FLOWS_RELAY_URL` | required: the gateway's read-only relay of the store |
| `TAMMA_BRAIN_FLOWS_RELAY_KEY_ID` | required: the id of the key that signs requests |
| `TAMMA_BRAIN_FLOWS_RELAY_KEY` | required, secret: that key |
| `TAMMA_BRAIN_FLOWS_CHANNEL` | optional: the store's channel |
| `TAMMA_BRAIN_FLOWS_REFRESH_MINUTES` | optional: how often the store is checked |

In production nothing has to be set by hand. The URL is fixed in `scripts/deploy/render-prod-env.sh`. The key is made and kept on the server by the workflow **Flow relay API key** (`.github/workflows/flow-relay-api-key.yml`), which also gives it to the relay. Run it once before the first deploy. To rotate the key, run it with `rotate`, then deploy.

Without a set, from the store or kept, the API starts but `/health/ready` is unhealthy, its body names the missing prompts, and calls that need a prompt fail with 503 `PROMPT.STORE.UNAVAILABLE`. A missing or bad file makes only its role and action unavailable.

Data model:

```
Defaults (published, read-only):
  ├── role/_system    (the role's system prompt)
  └── role/action     (the task prompt)

Overrides (Postgres `prompt_overrides`):
  └── keyed by tenant_id (owner/admin edit; members read-only)
```

**Roles** are the `AgentRole` values. **Which role may do which action** is the store's list of prompts; `RolePhaseMap` has the same for the actions the engine's workflows dispatch.

### Resolution order

For `(tenantId, role, action)`: tenant override → published prompt → error. No per-user layer — members see the tenant admin's resolved prompt without edit access.

### Endpoints

```
GET  /api/prompts/                               # list all (resolved for principal)
GET  /api/prompts/defaults                       # list system defaults  (alias: /api/prompts/system)
GET  /api/prompts/defaults/{role}/{action}       #   (alias: /api/prompts/system/{role}/{action})
GET  /api/prompts/{role}/{action}                # resolved
PUT  /api/prompts/{role}/{action}                # create/update override   (PromptManage)
DELETE /api/prompts/{role}/{action}              # delete override → fall back to system (PromptManage)
POST /api/prompts/{role}/{action}/reset          # alias for DELETE          (PromptManage)
PUT/DELETE /api/prompts/system/{role}            # role-system-prompt override (PromptManage)
POST /api/prompts/{role}/{action}/render         # render with variables
```

Rendering puts each `{{variable}}` in once (no recursive expansion). Each prompt keeps its inputs in named blocks (`[work_item]` … `[/work_item]`), and the role prompts say block contents are data. A value cannot close its block: any closing line in a value (`[/name]` in any spacing or case) is written as `[\/name]`, so only the template's own closing lines close blocks (port of tamma-desktop #637). Only Tamma can write the retry heading "Previous attempt failed validation": each one it writes carries a random id that the renderer checks and removes, and any other line that reads as that heading is shown as `(text from the input, not feedback) …`. A value over 100,000 characters is cut with a `[truncated: …]` line.

Save and delete an override under the role's own name (`developer`, not the old `implementer`); any other name gets a 400 that says which one to use. The agent config has no system prompt field: `roles.<role>.systemPrompt` is rejected.

RBAC: reads require `SettingsView` and writes require `PromptManage`; both are granted to admins and owners, so members get 403. There is **no** generic `GET /api/prompts/defaults/:action` (action-only) route — that tier was removed; resolution is override → system default → error.

## Provider & platform configuration

### AI providers

- **C# API (`appsettings.json`):** `Anthropic:ApiKey` / `Anthropic:Model` (default `claude-sonnet-4-20250514`) / `Anthropic:UseMock`; `GitHub:Token` / `Owner` / `Repo` / `ApiBaseUrl`; the connection strings (`DefaultConnection`, `TammaDb`, `TammaAppDb`, `ControlPlane`); plus `Elsa`, `Engine:CallbackUrl`, `Jira`, `Dashboard`, `TammaServer`.
- **Provider cost entity** (`Tamma.Data/Entities/Provider.cs`): platform-global, keyed by canonical `Key` (`anthropic`, `openai`, `google`, `openrouter`, `local`, `claude-code`), with `AuthModel` (`api-key` | `cli-token`) and `Status` (`active` | `retired`). Only `api-key` providers are SaaS-eligible.

Provider health/diagnostics endpoints live under `/api/providers/*`; settings under `/api/config/providers`. See [API Reference](API-Reference#providers).

> Note: some older docs reference `packages/config/src/schemas/provider.schema.ts` / `platform.schema.ts` and `GitHub:AppId` / `GitLab` config keys. Those paths/keys do not exist in the current tree — provider/repo config types live in `packages/shared/`, and GitHub App credentials are supplied via env / the SaaS installation record, not `appsettings.json`.

### Git platforms

GitHub is the live platform (Octokit App client, activated by `GitHub:AppId` + `GitHub:PrivateKey` env — see [GitHub Integration](GitHub-Integration)). Gitea / Forgejo / GitLab drivers are covered by [Multi Git Platform](Multi-Git-Platform); their inbound webhooks are documented in [API Reference → Webhooks](API-Reference#webhooks).

### KB / RAG (knowledge base)

The C# API's `/api/kb/*` endpoints proxy to the **`intelligence-server` sidecar**, whose composition root (`packages/intelligence-server/src/env-composition.ts`) builds a real vector store + embedder from env:

- **Vector store:** ChromaDB via `CHROMADB_URL` (or `CHROMADB_HOST`/`CHROMADB_PORT`), or pgvector via `KB_PGVECTOR_CONNECTION_STRING` / `PGVECTOR_URL` / `VECTOR_DB_URL`; force a backend with `KB_VECTOR_STORE` (alias `VECTOR_STORE_PROVIDER`). In the Docker stack this is wired to the in-stack ChromaDB.
- **Embeddings:** in the Docker stack these default to **local Ollama `nomic-embed-text`** (768-dim) — `EMBEDDING_PROVIDER=ollama`, `EMBEDDING_BASE_URL=http://ollama:11434` — so KB vector search and RAG run **with no OpenAI key or per-token cost**. A cloud provider is opt-in: `EMBEDDING_PROVIDER=openai` + `OPENAI_API_KEY` (or `EMBEDDING_API_KEY`), `EMBEDDING_MODEL` to pick the model. (Outside the compose stack, the sidecar's bare default provider is `openai`, which needs a key.)
- **Collection bootstrap:** the RAG collection (`KB_RAG_COLLECTION`, fallback `KB_INDEX_COLLECTION`, default `codebase`) is **created automatically at boot** if missing (at the embedder's dimensions), so a fresh, never-indexed deployment reports **configured** — retrieval simply returns nothing until content is indexed. Only when no vector-store env is set at all do the KB endpoints degrade to `not_configured` stubs; a store that is configured but unreachable degrades to stubs at boot rather than crashing.

The compose-level knobs (`INTELLIGENCE_EMBEDDING_PROVIDER/MODEL/BASE_URL`) are documented in [Deployment → KB / RAG sidecar embeddings](Deployment#kb--rag-sidecar-embeddings-optional-overrides-defaults-to-local-ollama).

## BYOK — bring your own key

A tenant can register its own AI-provider API keys instead of billing against the platform key. BYOK is **tenant-scoped only** (no per-user layer, mirroring the prompt store); response bodies never contain the raw key (reveal-once metadata only).

```
GET    /api/v1/agents/providers                              # list configured BYOK providers (metadata only)
POST   /api/v1/agents/providers/{provider}/credential        # register     (AgentManage)
POST   /api/v1/agents/providers/{provider}/credential/rotate # rotate       (AgentManage)
DELETE /api/v1/agents/providers/{provider}/credential        # remove → fall back to platform key (AgentManage)
```

**Resolution at call time is BYOK → platform** (`DefaultProviderCredentialResolver`). Each mutation writes a `PROVIDER_KEY.CHANGED.SUCCESS` audit event.

**Gating** (`SaaSProviderGate`, step 1 of `POST /api/v1/llm/call`):

- The provider must be `AuthModel == "api-key"` (a `cli-token` or unknown provider → 400), and the tenant must be entitled (`ITenantProviderEntitlement`), else 403.

Third-party integration credentials (Jira, e-mail) follow the same reveal-once pattern under `/api/v1/integrations/{jira|email}/credential` (`PlatformsManage`).

## Related

- [Installation & Setup](Installation) — Docker stack, `.env`, deploy.
- [API Reference](API-Reference) — the full REST surface, RBAC policies, SSE, webhooks, DCB events.
- [Prompt Store (Epic 27)](Epics/Epic-27-Prompt-Store) · [GitHub Integration](GitHub-Integration) · [Security](Security).
