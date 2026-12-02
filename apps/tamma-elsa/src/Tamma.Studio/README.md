# Tamma Studio (Internal Platform Admin Tool)

`Tamma.Studio` is the Blazor WebAssembly UI for inspecting and editing Elsa workflows. It is an **internal Tamma platform-team tool** (never customer-facing; there are no per-tenant workflow copies).

## Connecting to Elsa Cell Pools

Desktop and SaaS cells run in strictly isolated pools, each with its own Postgres database, HMAC service key, and Elsa Identity signing key (`Elsa__Identity__SigningKey`). Run **separate Studio instances** per pool rather than pointing one Studio at both:

| Pool | Hostname (behind Cloudflare Access) | Studio container | `/elsa/*` upstream (h2c, `http2Origin: true`) |
|---|---|---|---|
| Desktop | `https://elsa-desktop.tamma.dev` | `studio-desktop` (`ELSASERVER__URL=https://elsa-desktop.tamma.dev/elsa/api`) | `http://desktop-cell-1:8080` |
| SaaS | `https://elsa-saas.tamma.dev` | `studio-saas` (`ELSASERVER__URL=https://elsa-saas.tamma.dev/elsa/api`) | `http://saas-cell-1:8080` |

### Key operational rules

1. **Admin-only access:** Put both Studio hostnames behind Cloudflare Access (platform-team SSO) using separate per-pool tunnels (`cloudflared-studio-desktop` on `cells-desktop`, `cloudflared-studio-saas` on `cells-saas`) so neither tunnel crosses pool networks. Every `/elsa/api/*` endpoint on the cell additionally requires Elsa Identity auth (`/elsa/api/identity/login`) using the pool's configured `Elsa__Identity__AdminPassword` (default `admin`/`password` and the default all-zeros API key are disabled and rejected at startup); unauthenticated requests return `401 Unauthorized`.
2. **Pool isolation:** Use distinct `Elsa__Identity__SigningKey` and `Elsa__Identity__AdminPassword` values for Desktop and SaaS cells so a token issued for one pool cannot be used against the other. Cells refuse to start if a signing key or admin password is missing, weak, or matches a committed dev placeholder.
3. **Versioning & restarts:** Desktop workflows (`desktop-issue-cycle`, `desktop-subtask`) are seeded into Postgres by `WorkflowSeeder` as editable JSON definitions (`IsReadonly = false`). Publishing a change in Studio creates a new version in that pool's database:
   - In-flight runs stay pinned to the version they started on.
   - New runs start on the latest published version (`VersionOptions.Published`).
   - Subsequent server restarts preserve Studio edits (via `Tamma:SeedHash` comparison) instead of overwriting them.
4. **Local development:** Set `ELSASERVER__URL=http://localhost:5000/elsa/api` (or an SSH-forwarded HTTP/1.1 admin port when connecting to an h2c cell).
