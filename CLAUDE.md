# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

How changes are reviewed and documented: see "Reviews, documentation and choices" in [`AGENTS.md`](AGENTS.md).

## Project Status

**Active Development**: C#/.NET 8 backend — 30+ Elsa workflows + the `Tamma.Api` (ASP.NET Core Minimal API) on PostgreSQL, deployed on a Hetzner VPS via Docker Compose (qa-tag–gated). A TypeScript `intelligence-server` sidecar (KB/RAG) + React dashboards run alongside. Wiki site live at wiki.tamma.dev.

## Project Overview

**Tamma** is an AI-powered autonomous development orchestration platform that manages complete development workflows from GitHub/GitLab issue assignment to production deployment. The system operates as a "self-maintaining" platform capable of autonomously developing features for itself.

**Core Goal**: Achieve 70%+ autonomous issue completion rate with full audit trail and time-travel debugging capabilities.

**Key Architecture Patterns**:
- **DCB (Dynamic Consistency Boundary) Event Sourcing**: Single event stream with JSONB tags for 100% audit trail
- **Multi-Provider AI Abstraction**: Supports 8+ AI providers (Anthropic Claude, OpenAI, GitHub Copilot, Google Gemini, OpenCode, z.ai, Zen MCP, OpenRouter, local LLMs)
- **Multi-Platform Git Support**: 7 Git platforms (GitHub, GitLab, Gitea, Forgejo, Bitbucket, Azure DevOps, plain Git)
- **Hybrid Architecture**: Runs tenant-scoped workflows with distributed workers

## Technology Stack

> **Stack reality — read this first.** The **active backend is C#/.NET 8**, NOT TypeScript. The old TS toolchain (Fastify/Ink/Vitest/Pino/dayjs) describes the **legacy `packages/*`**, most of which has been superseded by / extracted into the C# app. The only TS that runs in production is the **`intelligence-server` sidecar** (KB/RAG) and the **React dashboards**. Do not cite the TS stack as the primary runtime.

**Active backend — C#/.NET (`apps/tamma-elsa`)**
- **Language/Runtime**: C# 13 on **.NET 8** (`LangVersion=latest`)
- **Workflow engine**: **Elsa 3** (`Elsa.*`, EF Core Postgres persistence); **Elsa.Studio** (Blazor WASM) for the studio UI
- **API**: **ASP.NET Core Minimal APIs** (`Tamma.Api`)
- **Data/ORM**: **EF Core** + Npgsql on **PostgreSQL 17**
- **Event store**: a **custom `EventRepository` (EF Core)** over the `domain_events` table — DCB pattern, **no third-party event-store library** (not Emmett, not EventStoreDB, not Marten)
- **Messaging**: RabbitMQ
- **Testing**: **NUnit** + FluentAssertions + Moq + Testcontainers (`dotnet test`)

**Sidecar & frontend (TypeScript — still live)**
- **`intelligence-server`**: Fastify sidecar bridging `@tamma/intelligence` (vector store: ChromaDB/pgvector; embeddings via **local Ollama**, `nomic-embed-text`). The C# API proxies `/api/kb/*` here.
- **Dashboards**: React + Vite (`packages/dashboard`, `packages/dashboard-user`), Vitest
- **Package manager**: pnpm 9 (monorepo)

**Legacy TS (`packages/*` — largely superseded/extracted):** Ink CLI, provider/platform/orchestrator packages, Pino, dayjs. Historical — verify against the C# app before treating any of it as current.

## Repository Structure

```
tamma/
├── .dev/                      # Development knowledge base (READ THIS FIRST!)
│   ├── README.md             # Knowledge base guide
│   ├── spikes/               # Research and prototyping
│   ├── bugs/                 # Bug reports and resolutions
│   ├── findings/             # Pitfalls, best practices, lessons learned
│   ├── decisions/            # Architecture Decision Records (ADRs)
│   └── templates/            # Document templates
├── docs/                      # All planning and specification documents
│   ├── architecture.md        # Complete technical architecture (1900+ lines)
│   ├── PRD.md                # Product requirements document
│   ├── epics.md              # Epic breakdown with 58 stories
│   ├── tech-spec-epic-*.md   # Detailed technical specs per epic
│   ├── stories/              # Individual story implementation plans
│   │   ├── 1-0-ai-provider-strategy-research.md
│   │   ├── 1-1-ai-provider-interface-definition.md
│   │   └── ... (13 stories for Epic 1)
│   └── ...
├── wiki/                      # GitHub wiki pages
├── packages/                  # Monorepo packages (initialized)
│   ├── worker-runner/        # SaaS worker entry points
│   ├── orchestrator/         # 14-step autonomous loop engine
│   ├── workers/              # Background job workers
│   ├── gates/                # Quality gates (build, test, security)
│   ├── intelligence/         # Research & ambiguity detection
│   ├── events/               # DCB event sourcing
│   ├── providers/            # AI provider abstraction
│   ├── platforms/            # Git platform abstraction
│   ├── api/                  # Fastify REST API + SSE
│   ├── dashboard/            # React observability dashboard
│   ├── observability/        # Logging & metrics (Pino)
│   └── shared/               # Shared utilities and types
├── database/                  # Future database migrations
└── pnpm-workspace.yaml       # Workspace configuration (to be created)
```

## ⚠️ IMPORTANT: Read Before Coding

**MANDATORY**: Before writing ANY code, read these documents in order:

1. **`BEFORE_YOU_CODE.md`** - Mandatory process guide (MUST READ FIRST!)
2. **`.dev/README.md`** - Development knowledge base guide
3. **`CLAUDE.md`** - This file (project guidelines)
4. **`docs/architecture.md`** - Technical architecture
5. **Story file** - Your specific task in `docs/stories/`

**Check these folders BEFORE coding:**
- `.dev/spikes/` - Existing research
- `.dev/bugs/` - Known bugs
- `.dev/findings/` - Pitfalls and best practices
- `.dev/decisions/` - Architecture decisions

**Failure to follow this process may result in wasted work!**

## Development Commands

```bash
# Package management
pnpm install                   # Install all dependencies
pnpm build                     # Build all packages
pnpm test                      # Run all tests with Vitest
pnpm lint                      # Run ESLint
pnpm format                    # Run Prettier

# Development
pnpm dev                       # Run in development mode
pnpm --filter @tamma/dashboard dev  # Run specific package

# Testing
pnpm test:unit                 # Unit tests only
pnpm test:integration          # Integration tests (requires credentials)
pnpm test:coverage             # Generate coverage report

# Database (orchestrator mode)
pnpm migrate:latest            # Run database migrations
pnpm migrate:rollback          # Rollback last migration
```

## Architecture Principles

### 1. Event Sourcing (DCB Pattern)

All system actions are captured as immutable events in a single PostgreSQL stream:

```typescript
interface DomainEvent {
  id: string;                    // UUID v7 (time-sortable)
  type: string;                  // "CODE.GENERATED.SUCCESS"
  timestamp: string;             // ISO 8601 millisecond precision
  tags: {                        // JSONB for flexible queries
    issueId?: string;
    prId?: string;
    userId?: string;
    mode?: 'dev' | 'business';
    provider?: string;
    [key: string]: string | undefined;
  };
  metadata: {
    workflowVersion: string;
    eventSource: 'system' | 'plugin';
  };
  data: Record<string, unknown>;
}
```

**Key Benefits**:
- Complete audit trail (compliance: SOC2, ISO27001, GDPR)
- Time-travel debugging (replay any workflow state)
- Black-box testing (reproduce issues with exact context)

### 2. Naming Conventions

**Files & Directories**:
- Files: kebab-case (`event-store.ts`, `plugin-manager.ts`)
- Test files: `*.test.ts` (colocated with source)
- Type definitions: `*.types.ts`

**Code**:
- Interfaces: `I` prefix (`IPluginManifest`, `IEventStore`)
- Classes: PascalCase (`PluginManager`, `EventStore`)
- Functions: camelCase (`evaluateCondition()`, `appendEvent()`)
- Boolean functions: `is/has/should` prefix (`isRetryable()`, `hasCapability()`)
- Private functions: `_` prefix (`_validateSchema()`)
- Constants: SCREAMING_SNAKE_CASE (`MAX_RETRY_ATTEMPTS`, `DEFAULT_TIMEOUT_MS`)

**API Endpoints**:
```
GET    /api/v1/issues/:issueId
POST   /api/v1/issues
PATCH  /api/v1/issues/:issueId
DELETE /api/v1/issues/:issueId
GET    /api/v1/issues/:issueId/events
POST   /api/v1/plugins/:pluginName/install
SSE    /api/v1/events/stream
```

**Event Types** (Pattern: `AGGREGATE.ACTION.STATUS`):
```
ISSUE.ASSIGNED.SUCCESS
CODE.GENERATED.SUCCESS
CODE.GENERATED.FAILED
PLUGIN.DEBUG_SNAPSHOT.SUCCESS
TRIGGER.ACTIVATED
WORKFLOW.STEP_COMPLETED
GATE.REVIEW_REQUESTED
```

### 3. TypeScript Strict Mode

All code must compile with strict TypeScript settings:

```json
{
  "compilerOptions": {
    "strict": true,
    "noImplicitAny": true,
    "noImplicitReturns": true,
    "noFallthroughCasesInSwitch": true
  }
}
```

**Import Order**:
```typescript
// 1. Node.js built-ins
import { readFile } from 'fs/promises';

// 2. External dependencies
import dayjs from 'dayjs';

// 3. Internal packages
import type { IEventStore } from '@tamma/shared/contracts';

// 4. Relative imports
import { PluginManager } from '../plugin-manager';
```

**Async/Await** (ALWAYS use, NEVER .then()/.catch()):
```typescript
// ✅ GOOD
async function getUser(id: string): Promise<User> {
  try {
    const rows = await db.query('SELECT * FROM users WHERE id = ?', [id]);
    return rows[0];
  } catch (error) {
    logger.error('Failed to get user', { error, userId: id });
    throw error;
  }
}

// ❌ BAD
function getUser(id: string): Promise<User> {
  return db.query('SELECT * FROM users WHERE id = ?', [id])
    .then(rows => rows[0])
    .catch(error => {
      logger.error('Failed to get user', { error, userId: id });
      throw error;
    });
}
```

### 4. Error Handling

Use custom error class with structured context:

```typescript
class TammaError extends Error {
  constructor(
    public code: string,
    message: string,
    public context: Record<string, unknown> = {},
    public retryable: boolean = false,
    public severity: 'low' | 'medium' | 'high' | 'critical' = 'medium'
  ) {
    super(message);
    this.name = 'TammaError';
  }
}
```

**Retry Pattern** (All async operations):
```typescript
async function retryWithBackoff<T>(
  fn: () => Promise<T>,
  options: {
    maxAttempts: number;
    baseDelay: number;
    maxDelay: number;
  }
): Promise<T> {
  let attempt = 0;

  while (true) {
    try {
      return await fn();
    } catch (error) {
      attempt++;
      if (attempt >= options.maxAttempts) throw error;

      const delay = Math.min(
        options.baseDelay * Math.pow(2, attempt),
        options.maxDelay
      );

      await sleep(delay);
    }
  }
}
```

### 5. Logging (Pino)

All logs use structured JSON format:

```typescript
{
  "level": 30,
  "time": 1698483296789,
  "service": "orchestrator",
  "issueId": "uuid-v7",
  "eventType": "CODE.GENERATED.SUCCESS",
  "msg": "Code generated successfully"
}
```

**Log Levels**:
- DEBUG: Verbose details for development
- INFO: Key milestones (workflow steps, API calls)
- WARN: Recoverable issues (retry attempts, degraded mode)
- ERROR: Failures requiring attention

**Sensitive Data**: ALWAYS redact API keys, tokens, passwords from logs.

### 6. State Management

**NEVER mutate state** - Always create new objects:

```typescript
// ❌ BAD
context.step = 'CODE_GENERATION';

// ✅ GOOD
const updatedContext = {
  ...context,
  step: 'CODE_GENERATION',
  updatedAt: dayjs.utc().toISOString()
};
```

### 7. Date/Time Handling

**ALWAYS use ISO 8601 with millisecond precision**:

```typescript
import dayjs from 'dayjs';
import utc from 'dayjs/plugin/utc';
dayjs.extend(utc);

const now = dayjs.utc().toISOString(); // "2025-10-28T12:34:56.789Z"
```

## Implementation Guidelines

### Epic 1: Foundation & Core Infrastructure (Current Focus)

**Goal**: Establish multi-provider AI abstraction, multi-platform Git integration, and hybrid orchestrator/worker architecture.

**Stories (12 total)**:
1. **Story 1-0**: AI Provider Strategy Research - Document comparing 8+ AI providers with cost analysis and recommendations
2. **Story 1-1**: AI Provider Interface Definition - Define `IAIProvider` interface with streaming, context management, error handling
3. **Story 1-2**: Anthropic Claude Provider Implementation - Reference implementation using `@anthropic-ai/sdk`
4. **Story 1-3**: Provider Configuration Management - Multi-provider config with environment variable overrides
5. **Story 1-4**: Git Platform Interface Definition - Define `IGitPlatform` interface for PR, issue, branch operations
6. **Story 1-5**: GitHub Platform Implementation - GitHub API integration using Octokit
7. **Story 1-6**: GitLab Platform Implementation - GitLab API integration
8. **Story 1-7**: Git Platform Configuration Management - Multi-platform config with credential handling
9. **Story 1-8**: Hybrid Orchestrator/Worker Architecture Design - Architecture document with sequence diagrams
10. **Story 1-9**: Basic CLI Scaffolding - CLI with mode selection (orchestrator/worker/standalone)
11. **Story 1-10**: Additional AI Provider Implementations - OpenAI, GitHub Copilot, Gemini, OpenCode, z.ai, Zen MCP, OpenRouter, local LLMs
12. **Story 1-11**: Additional Git Platform Implementations - Gitea, Forgejo, Bitbucket, Azure DevOps, plain Git

**Starting Point**: Begin with Story 1-0 (research) or Story 1-1 (interface definition). All story documentation is in `docs/stories/`.

### Key Design Patterns

**1. Interface-Based Design** (Dependency Inversion):
```typescript
// Define interface first
interface IAIProvider {
  initialize(config: ProviderConfig): Promise<void>;
  sendMessage(request: MessageRequest): Promise<AsyncIterable<MessageChunk>>;
  getCapabilities(): ProviderCapabilities;
  dispose(): Promise<void>;
}

// Implementations depend on interface
class AnthropicClaudeProvider implements IAIProvider { /* ... */ }
class OpenAIProvider implements IAIProvider { /* ... */ }
```

**2. Plugin Architecture** (Dynamic Provider Registration):
```typescript
class ProviderRegistry {
  register(plugin: ProviderPlugin): void;
  getProvider(name: string): IAIProvider;
  listProviders(): string[];
}
```

**3. Circuit Breaker Pattern** (API Resilience):
```typescript
// Provider API failures: 5 failures in 60s → open for 300s
// Platform API failures: 5 failures in 60s → open for 300s
```

### Testing Strategy

**Unit Tests** (Jest → Vitest 3.x):
- Coverage targets: 80% line, 75% branch, 85% function
- Critical paths (error handling, retry logic): 100%
- Mock external APIs using MSW (Mock Service Worker)
- Mock database using in-memory SQLite

**Integration Tests**:
- Real API calls to test providers and platforms
- Requires test credentials: `ANTHROPIC_API_KEY_TEST`, `GITHUB_TOKEN_TEST`, `GITLAB_TOKEN_TEST`
- Test repositories: `tamma-test-github`, `tamma-test-gitlab`

**Performance Tests** (Artillery.io):
- Provider API: 100 concurrent requests, p95 < 500ms
- Platform API: 500 concurrent requests, p95 < 1000ms
- Orchestrator: 5 tasks/second sustained throughput
- CLI startup: p95 < 1000ms cold start

### Security Requirements

**Credential Management**:
- API keys encrypted at rest (AES-256)
- OS-specific secure storage: Windows Credential Manager, macOS Keychain, Linux Secret Service API
- Config files: chmod 600 (owner read/write only)
- NO credentials in logs, error messages, or debug output

**Network Security**:
- All API calls over HTTPS/TLS 1.3+
- Certificate validation enabled
- Webhook signature verification for platform events

**Input Validation**:
- Sanitize all user inputs against injection attacks
- Validate provider messages against schema
- Validate platform API parameters
- File path validation to prevent directory traversal

## Common Development Tasks

### Adding a New AI Provider

1. Create provider class implementing `IAIProvider` in `packages/providers/src/`
2. Add provider config schema to `packages/config/src/schemas/provider.schema.ts`
3. Register provider in `ProviderRegistry`
4. Add unit tests covering happy path, error cases, retry logic
5. Add integration test with real API (requires test credentials)
6. Update documentation with setup instructions

### Adding a New Git Platform

1. Create platform class implementing `IGitPlatform` in `packages/platforms/src/`
2. Add platform config schema to `packages/config/src/schemas/platform.schema.ts`
3. Implement platform-specific API client
4. Map platform models to normalized interfaces (PR, Issue, Branch)
5. Add unit tests covering API operations, pagination, rate limiting
6. Add integration test with real API
7. Update documentation with setup instructions

### Emitting Events for Audit Trail

All operations must emit events for DCB event sourcing:

```typescript
await eventStore.append({
  type: 'CODE.GENERATED.SUCCESS',
  tags: {
    issueId: context.issueId,
    userId: context.userId,
    provider: 'anthropic-claude',
    mode: context.mode
  },
  metadata: {
    workflowVersion: '1.0.0',
    eventSource: 'system'
  },
  data: {
    filesChanged: ['src/foo.ts'],
    duration: 1234
  }
});
```

## Documentation References

- **Architecture**: `docs/architecture.md` - Complete technical architecture (1900+ lines)
- **PRD**: `docs/PRD.md` - Product requirements and acceptance criteria
- **Epics**: `docs/epics.md` - Epic breakdown with 50+ stories
- **Tech Specs**: `docs/tech-spec-epic-*.md` - Detailed specs per epic
- **Stories**: `docs/stories/` - Individual story implementation plans

## Key Architectural Decisions

> **Historical (TypeScript-era) rationale.** These record WHY early choices were made. The active stack is now **C#/.NET 8 + Elsa + EF Core/Postgres** (see Technology Stack) — where a decision names a TS tool, it applies only to the legacy `packages/*` + the TS sidecar/dashboards, **not** the C# backend. The current equivalent is noted in **bold** where it differs.

1. **Node.js 22 LTS** over Bun (legacy TS): production stability, crypto performance
2. **PostgreSQL** over EventStoreDB: unified storage, JSONB flexibility, lower operational complexity. **Current: a custom EF Core `EventRepository` over the `domain_events` table — Emmett (a Node library) was dropped in the C# port; there is no third-party event-store engine.**
3. **Fastify** over Express/Hono (legacy TS / the sidecar): fastest Node framework. **C# backend uses ASP.NET Core Minimal APIs.**
4. **Server-Sent Events** over WebSocket: simpler, unidirectional, HTTP/2 multiplexing, lower overhead (still current for streaming)
5. **Vitest** over Jest (legacy TS / sidecar / dashboards). **C# backend uses NUnit.**
6. **Pino** over Winston (legacy TS). **C# backend uses .NET's built-in `Microsoft.Extensions.Logging`.**
7. **pnpm** over npm/yarn: monorepo tooling for the TS packages/sidecar/dashboards
8. **DCB Pattern** over aggregate-per-stream: simpler cross-aggregate queries, flexible tagging, better audit trail (**still current** in the C# event store)

## Self-Maintenance Goal

Tamma is designed to autonomously develop features for itself. This means:
- The system must maintain 100% test coverage on critical paths
- All changes must pass automated quality gates (build, test, security scan)
- Breaking changes require mandatory human approval
- Complete audit trail enables time-travel debugging of self-made changes

**Validation Milestone**: Tamma successfully completes an Epic 2 story (autonomous development workflow) for Epic 3 (quality gates), demonstrating self-maintenance capability.

## Support and Resources

- **GitHub Repository**: https://github.com/meywd/tamma
- **Issues**: https://github.com/meywd/tamma/issues
- **Discussions**: https://github.com/meywd/tamma/discussions
- **Wiki**: https://github.com/meywd/tamma/wiki

## SaaS operation

Tenant-owned settings require verified membership. Preserve the GitHub App worker service and GitHub Actions dispatch paths. Local operation and the native CLI belong to [TammaDesktop](https://github.com/Tam-ma/tamma-desktop).

## Prompt Store Architecture

### Data Model

```
Defaults (published by Tam-ma/flows, read from the signed flow store):
  ├── role/_system   — the role's system prompt
  └── role/action    — the task prompt of a role and an action

Overrides (stored in Postgres `prompt_overrides`):
  └── keyed by tenant_id (tenant_admin owns the team's overrides; member users can't edit)
```

### Tenant resolution order

For a given `(tenantId, role, action)`:
1. Tenant's role+action override
2. The published prompt
3. Otherwise an error: `PROMPT.RESOLVE.NO_DEFAULT` (404) when the store does not list it, `PROMPT.STORE.UNAVAILABLE` (503) when no prompts were read yet or this file is missing or bad

For the system prompt `(tenantId, role)`:
1. Tenant's role system prompt override
2. The published `role/_system`
3. Otherwise an error that names the role. There is no built-in text. A caller that sends only a role uses `PromptStoreService.RequireRoleSystemAsync`, which also reads old role names through `RolePhaseMap`.

Overrides live only in `prompt_overrides`, under the role's own name; PUT, DELETE and reset answer 400 for an old or unknown role name. The agent config has no `systemPrompt` field.

**No per-user override layer in SaaS.** Member users see the tenant_admin's resolved prompt without edit access. Per-user personalization on top of tenant prompts is intentionally NOT a feature — keeps audit/compliance simple and avoids "one user's customization broke an agent run" support cases.

### RBAC

| Action | SaaS |
|---|---|
| GET resolved prompt | any tenant member |
| PUT/DELETE override | `tenant_owner` or `tenant_admin` only |
| GET system defaults | any tenant member |

In SaaS, the upsert/delete endpoints reject member-role users with 403.

### Storage

**No prompt text is written in this repo.** `NoPromptTextInSourceTests` fails when system prompt text is added under `apps/tamma-elsa/src`. It has no exceptions. The sources are in [Tam-ma/flows](https://github.com/Tam-ma/flows), folder `prompts/`; its CI publishes them to the signed flow store the Brain cells read.

- `Tamma.Api` checks the store on an interval (`Services/PromptStore/Published/`): the index's signature, then each file's path, size and SHA-256. The code shared with the engine is `Tamma.FlowStore`.
- The last good set is kept in `kept_prompt_sets`, `kept_system_prompts` and `kept_prompts` (control plane), so a restart works while the store is offline. A new set is used without a restart.
- A request uses one set. An LLM call is two requests (render, then call); the render returns `systemPromptSha256` and the engine sends it back, so both use the same system prompt.
- Without any set the API starts, `/health/ready` is unhealthy (check `prompts`), and calls that need a prompt fail. A missing or bad file affects only its role and action; the `/health/ready` body and the log name it.
- A prompt file can list `required:` variables (a part of its `variables:`). A call without a value for one of them fails before the model call with `PROMPT.RENDER.MISSING_VARIABLE` (422), and so does a placeholder the prompt does not declare and nobody filled. The error has names only. Other declared variables render empty when not sent.
- Which role may do which action comes from the store's list. `AgentAction` and `RolePhaseMap` stay typed for the engine's workflows, and answer in the API until a set was read.
- Roles `orchestrator`, `sre`, `reviewer`, `researcher`, `dba` and `support` have no typed actions: the store's list is all they have.
- A blank override is refused with 400, and so is one for a prompt the server itself calls without its value (`orchestrator/decide-acceptance`: `{{request}}`, `orchestrator/decide-escalation`: `{{lineage}}`, `orchestrator/summarize-conversation`: `{{messages}}`). A saved one like that, or a prompt that renders blank, counts as no prompt: the call fails.
- Settings: `TAMMA_BRAIN_FLOWS_RELAY_URL`, `TAMMA_BRAIN_FLOWS_RELAY_KEY_ID`, `TAMMA_BRAIN_FLOWS_RELAY_KEY` (required in production), and optionally `TAMMA_BRAIN_FLOWS_CHANNEL` and `TAMMA_BRAIN_FLOWS_REFRESH_MINUTES`.
- In production the API has its own relay key, made and kept on the server (`flow-relay-api-keys`) and set on the Lite Worker as `FLOW_RELAY_API_KEYS`. Only `.github/workflows/flow-relay-api-key.yml` makes or rotates it; run it once before the first deploy. Nothing is a GitHub secret or variable. Never write `FLOW_RELAY_KEYS`: tamma-brain owns it.
- `apps/tamma-elsa/contracts/reply-fields.v1.json` lists the fields and values the engine reads from each role and action's reply; the flows repo checks its prompts against it. When `ReplyFieldsFile` fails after a reader changed, run it with `TAMMA_UPDATE_REPLY_FIELDS=1`.
- A service that lives longer than one request (the Orchestrator Agent, the tool loop's summarizer) reads through `IStoredPromptReader`: a new scope per call, bound to the tenant, so a changed override or a new set reaches the next turn.
- Tests use a made-up set signed with a test key (`MadeUpPrompts`), never real prompt text.

### API

| Endpoint | SaaS |
|---|---|
| `GET /api/prompts` | list all (resolved for current tenant) |
| `GET /api/prompts/:role/:action` | get resolved |
| `PUT /api/prompts/:role/:action` | create/update tenant override (owner/admin only) |
| `DELETE /api/prompts/:role/:action` | delete tenant override → fall back to system (owner/admin only) |
| `POST /api/prompts/:role/:action/reset` | alias for DELETE |
| `GET /api/prompts/defaults` | list the published prompts |
| `GET /api/prompts/defaults/:role/:action` | get one published prompt |

Mutating tenant overrides requires an authorized tenant role.

### Convention Templates

20 language/framework convention templates available at:
```
GET /api/convention-templates          — list all (key, name, description)
GET /api/convention-templates/:key     — get full template with conventions string
```

User selects a starter, customizes it, saves to `.tamma/config.json` in their repo as `conventions` field. LlmCallWorkflow injects it into every prompt via `{{conventions}}`.

## Multi-tenant provisioning (Cranl)

The C# port uses one unified tenancy model, with Cranl as an optional hosting backend:

- **Unified schema-per-tenant (every tenant)**: each tenant gets a `t_<hex>` schema + a per-tenant Postgres role + an AES-GCM-encrypted connection string (`Search Path`-scoped). Placement is tier-driven via the `tenant_databases` pool — the central DB auto-bootstraps as pool member #1 ("central"); admin CRUD + move live at `/api/admin/tenant-databases` and `/api/admin/tenants/{id}/move`.
- **Cranl/V2 hosting backends (optional)**: a backend like Cranl can mint per-tenant hosting databases (and, for dedicated compute, a Cranl Project + Application running the Elsa engine) and register them into the pool. `ProviderKey` on the tenant is a backend LABEL — it records which provider minted the infrastructure; placement and schema lifecycle stay owned by the unified model. Central Tamma stays the control plane (auth, orgs, tenant registry, routing).

**Enable Cranl provisioning** by setting:
```
Cranl:ApiKey                — cranl_sk_<32 chars> (org-scoped)
Cranl:OrganizationId         — Cranl org id that owns Tamma's resources
Cranl:RepositoryId           — Cranl's id for the Tamma engine repo (registered via their GitHub App)
Cranl:DefaultRegion          — e.g. germany-1 (default)
Cranl:DefaultBuildType       — dockerfile (default) or nixpacks
Cranl:AppBuildPath           — /apps/tamma-elsa (default)
Cranl:EncryptionKey          — base64-encoded 32 random bytes (production: REQUIRED)
Tamma:ControlPlaneUrl        — https://api.tamma.dev (used as TAMMA_CONTROL_PLANE_URL on each engine)
Tamma:TenantSharedSecret     — HMAC secret pushed as TAMMA_SHARED_SECRET to each engine
```

When `Cranl:ApiKey` is unset the null seam wins (`NullTenantProvider` registered under key `"null"`) and no external resources are minted — tenant placement stays on the `tenant_databases` pool (central DB by default). The three admin provisioning endpoints route through `ProvisionTenantV2Dispatcher` / `TenantProviderRegistry` (the V1 `ITenantProvisioner` / `NullTenantProvisioner` surface was retired in Epic 30 Phase A, commits `c25cd980`–`c9f2c353`). Under the unified schema-per-tenant model the tenant schema is already minted at tenant creation, so a no-backend provision short-circuits to `Ready` immediately (detail `shared_infrastructure_no_backend_configured`) without enqueueing any task.

Deprovision follows the same pattern: the null seam returns `Deprovisioned` (no-op); for a Cranl-configured deployment the V2 task handler (task type `provisioning.tenant.v2`) branches on `Operation=Deprovision` and calls `CranlTenantProviderV2.DeprovisionAsync`, which enqueues a `provisioning.tenant.deprovision` task handled by `CranlDeprovisionPlatformTaskHandler` → `CranlProvisioningWorkflow` (the REST-walk engine, kept in Phase A to provide the Cranl teardown path).

**Admin endpoints** (platform-owner only — `PlatformOwnerAccess` policy):
```
POST  /api/admin/tenants/{tenantId}/provision     body: { region, customName? }
GET   /api/admin/tenants/{tenantId}/provisioning
POST  /api/admin/tenants/{tenantId}/deprovision
```

`POST /provision` returns `202 Accepted` immediately; for Cranl, the long-running poll (db ready ≈ 1–3 min, app deploy ≈ 3–8 min) runs via `CranlProvisionPlatformTaskHandler` → `CranlProvisioningWorkflow` on the `PlatformTaskWorker` thread. Subsequent `GET /provisioning` calls report state transitions: `pending → database_provisioning → database_ready → app_provisioning → app_deploying → ready`. Note: `PlatformTaskWorker.RunOnStartup` is `false` — provisioning tasks drain only when that worker is enabled.

**Known constraint — V2 Cranl saga requires ≥2 platform-worker processes (Phase-B fix pending):** `ProvisionTenantV2Workflow.ExecuteAsync` block-polls (up to ~30 min via `InitialProbe`/`ProbeUntilReadyAsync`) for an inner `provisioning.tenant` platform task that `CranlTenantProviderV2.ProvisionAsync` enqueues on the same queue. `PlatformTaskWorker` processes one task at a time per process — so on a single worker process the saga occupies the only slot, the inner task is never reserved, and the provision times out to `Failed`. The V2 Cranl path requires ≥2 platform-worker processes (or a Phase-B restructure so the saga does not block-poll a same-queue inner task). Not reachable today (`PlatformTaskWorker.RunOnStartup=false`; Cranl opt-in; null path unaffected), but noted here so "Cranl is functional" is not misread.

**Deferred to Phase B:** pool-row registration (`tenant_databases`) by the Cranl provider (the V2↔unified-model reconciliation — providers must mint pool rows rather than supplying raw `DATABASE_URL`); `provider_resource_ids`/`provider_key` DB persistence; `SqlTenantProviderKeyLookup` activation. **`RegisterSecrets` saga step:** needs Epic 29's `ISecretStore` — which **has landed** (Story 29-1: `ISecretStore`, `SecretRef`, `SecretScope`, `SecretPurpose`, `ISecretAccessAuditor`, and a Postgres envelope-encrypted backend under `Tamma.Api/Services/Secrets/`). This note previously said it did not exist; that was stale. The store's public API deliberately never returns plaintext, so a runtime consumer reads through one of the landed plaintext readers (e.g. `SecretStorePlatformCredentialReader`, `IProviderCredentialResolver`) rather than `ISecretStore` directly — see Epic 42's Dependencies for the two gaps that *are* real.

**Routing** (current state): per-request DB connection switching by tenant is unconditional — `LruPooledTenantConnectionResolver` is always wired (the old stub resolver is removed) and every tenant resolves through its own encrypted connection string against its assigned pool database. The `cranl_database_url_encrypted` column is still populated during Cranl provisioning, so a backend-minted hosting database joins the pool with no code change.

**Encryption**: tenant `DATABASE_URL` is AES-GCM-encrypted at rest via `TenantSecretProtector`. Key source: `Cranl:EncryptionKey` (base64, 32 bytes) — required in production. Without it, a key is derived from `Cranl:ApiKey` via HKDF and a warning logged. TODO: migrate to OpenBao via `IKeyProtector` once Story 28-13 lands.

## Notes for Claude Code

- **Be concise. No jargon.** Plain English, exact claims, short answers. Don't invent terms; don't pad.

- **Story-driven development**: Each story in `docs/stories/` has comprehensive technical context and acceptance criteria.
- **Test-first approach**: Write tests before implementation (TDD workflow).
- **Event emission**: Every operation must emit events for audit trail.
- **Strict TypeScript**: All code must compile with strict mode enabled.
- **Security-first**: Never commit secrets, always encrypt credentials, validate all inputs.
- **Documentation**: Update docs when adding new providers, platforms, or features.
- **No migration anxiety**: App is not in production with users. All data stores can be replaced without migration.

## Flows

Before you design, build, change or document a flow, read `docs/guides/flows.md`.

## Agent trail and benchmark rules

This repository keeps an agent trail (see `AGENTS.md` and `.trail.toml`): run
`trail recall "<topic>"` at the start of a session. Before any benchmark work, read
`docs/trail/events/d20261216-benchmark-rules.md`.
