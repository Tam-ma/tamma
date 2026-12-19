using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Dtos.Providers;
using Tamma.Api.Dtos.Settings;
using Tamma.Api.Services.Diagnostics;
using Tamma.Api.Services.Diagnostics.Models;
using Tamma.Api.Services.Providers;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using BudgetConfigModel = Tamma.Api.Services.Diagnostics.Models.BudgetConfig;

namespace Tamma.Api.Endpoints;

public static class ProviderEndpoints
{
    // ── Health / circuit-breaker endpoints ───────────────────────────────────

    public static async Task<IResult> GetHealthSummary(
        [FromServices] ICircuitBreakerService breaker,
        [FromServices] ITenantContext tc)
    {
        var all = await breaker.ListAsync(tc.TenantId);
        // Dual-shape response per finding 012 — TS dashboards consumed a keyed
        // map (Object.entries(response)); the C# API returns the array under
        // `providers` for forward-compat AND mirrors the map under `byKey`.
        var entries = all.Select(s => new
        {
            providerKey = s.ProviderKey,
            state = s.State.ToString(),
            status = MapLegacyStatus(s.State),
            failureCount = s.FailureCount,
            lastSuccess = s.LastSuccess,
            lastFailure = s.LastFailure,
            circuitOpenUntil = s.CircuitOpenUntil,
            halfOpenInProgress = s.HalfOpenInProgress,
            healthy = s.State == CircuitBreakerState.Closed,
            circuitOpen = s.State == CircuitBreakerState.Open,
            halfOpen = s.State == CircuitBreakerState.HalfOpen,
            failures = s.FailureCount,
        }).ToList();
        return Results.Ok(new
        {
            providers = entries,
            byKey = entries.ToDictionary(e => e.providerKey, e => (object)e),
        });
    }

    public static async Task<IResult> ListProviderHealth(
        [FromServices] ICircuitBreakerService breaker,
        [FromServices] ITenantContext tc,
        [FromServices] ProviderProblemReporter? problems = null)
    {
        var all = await breaker.ListAsync(tc.TenantId);
        // Port of tamma-desktop #630: each provider's open problem (out of usage, needs its
        // key, not responding) for the dashboard's provider-health list; null when none.
        IReadOnlyDictionary<string, ProviderProblemReporter.OpenProblem> open =
            problems is not null && tc.TenantId is { } tenantId
                ? await problems.CurrentProblemsAsync(tenantId, all)
                : new Dictionary<string, ProviderProblemReporter.OpenProblem>();
        var keys = all.Select(s => s.ProviderKey).ToHashSet(StringComparer.Ordinal);
        var rows = all.ToList();
        foreach (var p in open.Values.Where(p => !keys.Contains(p.Provider)))
            rows.Add(new CircuitBreakerStatus(p.Provider, CircuitBreakerState.Closed, 0, null, null, null, false));
        return Results.Ok(rows.Select(s => new
        {
            problem = open.TryGetValue(s.ProviderKey, out var p)
                ? new { kind = p.Problem, fallback = p.Fallback, until = p.Until, since = p.Since }
                : null,
            providerKey = s.ProviderKey,
            state = s.State.ToString(),
            status = MapLegacyStatus(s.State),
            failureCount = s.FailureCount,
            lastSuccess = s.LastSuccess,
            lastFailure = s.LastFailure,
            circuitOpenUntil = s.CircuitOpenUntil,
            halfOpenInProgress = s.HalfOpenInProgress,
        }));
    }

    public static async Task<IResult> GetProviderHealth(
        string key,
        [FromServices] ICircuitBreakerService breaker,
        [FromServices] ITenantContext tc)
    {
        // Validate the key shape (finding 013) before doing any I/O.
        if (!IsValidProviderKey(key, out var validationError))
        {
            return Results.BadRequest(new { error = validationError });
        }

        // Unknown keys synthesise a healthy response (200) — matches TS
        // GET /health/providers/:key behaviour. Finding 012 reverses the
        // earlier 404 regression so dashboards can poll without branch logic.
        var s = await breaker.GetStateAsync(key, tc.TenantId);
        return Results.Ok(new
        {
            providerKey = s.ProviderKey,
            state = s.State.ToString(),
            status = MapLegacyStatus(s.State),
            failureCount = s.FailureCount,
            lastSuccess = s.LastSuccess,
            lastFailure = s.LastFailure,
            circuitOpenUntil = s.CircuitOpenUntil,
            halfOpenInProgress = s.HalfOpenInProgress,
            // TS-compat scalar — boolean shorthand for "circuit-closed".
            healthy = s.State == CircuitBreakerState.Closed,
            circuitOpen = s.State == CircuitBreakerState.Open,
            halfOpen = s.State == CircuitBreakerState.HalfOpen,
            failures = s.FailureCount,
        });
    }

    /// <summary>
    /// Validate a provider key shape — non-empty, ≤ 256 chars, matching the
    /// TS regex <c>^[a-zA-Z0-9._\-:/]+$</c>. Finding 013.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex KeyPattern =
        new("^[a-zA-Z0-9._\\-:/]+$",
            System.Text.RegularExpressions.RegexOptions.Compiled |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static bool IsValidProviderKey(string key, out string error)
    {
        if (string.IsNullOrEmpty(key))
        {
            error = "key must not be empty";
            return false;
        }
        if (key.Length > 256)
        {
            error = "key too long (max 256)";
            return false;
        }
        if (!KeyPattern.IsMatch(key))
        {
            error = "key contains invalid characters";
            return false;
        }
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// What the engine says about a failed call (all optional). <c>fallback</c> is the provider
    /// the work moves to next, or absent when none is left (tamma-desktop #630).
    /// </summary>
    public sealed record ProviderFailureBody(
        [property: System.Text.Json.Serialization.JsonPropertyName("error")] string? Error,
        [property: System.Text.Json.Serialization.JsonPropertyName("failureCode")] string? FailureCode,
        [property: System.Text.Json.Serialization.JsonPropertyName("httpStatus")] int? HttpStatus,
        [property: System.Text.Json.Serialization.JsonPropertyName("fallback")] string? Fallback,
        [property: System.Text.Json.Serialization.JsonPropertyName("held")] bool? Held = null,
        [property: System.Text.Json.Serialization.JsonPropertyName("chain")] string[]? Chain = null);

    public static async Task<IResult> RecordFailure(
        string key,
        [FromBody] ProviderFailureBody? body,
        [FromServices] ICircuitBreakerService breaker,
        [FromServices] ITenantContext tc,
        [FromServices] ProviderProblemReporter? problems = null)
    {
        if (!IsValidProviderKey(key, out var err)) return Results.BadRequest(new { error = err });
        var fallback = body?.Fallback is { } f && IsValidProviderKey(f, out _) ? f : null;
        var chain = body?.Chain?.Where(c => IsValidProviderKey(c, out _)).Take(32).ToArray();
        var report = new ProviderFailureReport(
            body?.FailureCode, body?.HttpStatus, body?.Error, fallback, body?.Held ?? false, chain);
        // Port of tamma-desktop #897: a provider that refused the account (a payment past due,
        // an unusable subscription, a lost sign-in, its key) fails every call the same way, so
        // it is out of rotation at once, for a bounded time. After the hold the breaker is
        // half-open: calls reach the provider again, and a refused one holds it again at once.
        var s = ProviderProblemReporter.IsAccountRefusal(report)
            ? await breaker.OpenForAsync(key, tc.TenantId, Tamma.Core.Text.AccountRefusal.Hold)
            : await breaker.RecordFailureAsync(key, tc.TenantId);
        // Port of tamma-desktop #630: a problem is told by the Orchestrator in the chat.
        if (problems is not null && tc.TenantId is { } tenantId)
        {
            await problems.ReportFailureAsync(tenantId, key, report, s,
                health: ct => breaker.ListAsync(tenantId, ct));
        }
        return Results.Ok(new
        {
            message = "Failure recorded",
            state = s.State.ToString(),
            failureCount = s.FailureCount,
            circuitOpenUntil = s.CircuitOpenUntil,
        });
    }

    public static async Task<IResult> RecordSuccess(
        string key,
        [FromServices] ICircuitBreakerService breaker,
        [FromServices] ITenantContext tc,
        [FromServices] ProviderProblemReporter? problems = null)
    {
        if (!IsValidProviderKey(key, out var err)) return Results.BadRequest(new { error = err });
        var s = await breaker.RecordSuccessAsync(key, tc.TenantId);
        if (problems is not null && tc.TenantId is { } tenantId)
            await problems.ReportSuccessAsync(tenantId, key, s.FailedSinceSuccess);
        return Results.Ok(new
        {
            message = "Success recorded",
            state = s.State.ToString(),
            failureCount = s.FailureCount,
        });
    }

    public static async Task<IResult> ResetProvider(
        string key,
        [FromServices] ICircuitBreakerService breaker,
        [FromServices] ITenantContext tc,
        [FromServices] ProviderProblemReporter? problems = null)
    {
        if (!IsValidProviderKey(key, out var err)) return Results.BadRequest(new { error = err });
        var s = await breaker.ResetAsync(key, tc.TenantId);
        // The person reset it: its open problem ends without a chat notice (tamma-desktop #630).
        if (problems is not null && tc.TenantId is { } resetTenant)
            await problems.ReportResetAsync(resetTenant, key);
        return Results.Ok(new
        {
            message = "Provider health reset",
            state = s.State.ToString(),
        });
    }

    /// <summary>
    /// Resolve a provider chain for the caller's tenant (or an explicit
    /// <c>accountId</c> override) given a role / action pair. Story 9-5 —
    /// returns ordered entries with health and budget status per entry plus
    /// the recommended first-available provider.
    /// </summary>
    public static async Task<IResult> ResolveChain(
        ResolveChainRequest req,
        [FromServices] IProviderChainResolver resolver,
        [FromServices] ITenantContext tc)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Role) || string.IsNullOrWhiteSpace(req.Action))
        {
            return Results.BadRequest(new { error = "role and action are required" });
        }

        // Body-supplied accountId is opt-in and must be a GUID; otherwise we
        // fall back to the ambient tenant. Bad GUIDs return 400 instead of
        // silently using the tenant — surfaces the typo to the caller.
        Guid? accountId = null;
        if (!string.IsNullOrWhiteSpace(req.AccountId))
        {
            if (!Guid.TryParse(req.AccountId, out var parsed))
            {
                return Results.BadRequest(new { error = "accountId must be a GUID." });
            }
            accountId = parsed;
        }

        var options = new ChainResolveOptions(AccountId: accountId);
        var result = await resolver.ResolveAsync(tc.TenantId, req.Role, req.Action, options);

        var orderedDtos = result.Ordered
            .Select(MapEntryToDto)
            .ToList();
        var skippedDtos = result.Skipped
            .Select(MapEntryToDto)
            .ToList();

        if (!result.HasCandidates)
        {
            return Results.Ok(new
            {
                ordered = Array.Empty<object>(),
                entries = orderedDtos,
                skipped = skippedDtos,
                recommendedProvider = (string?)null,
                allExhausted = true,
                error = result.ErrorCode,
                message = result.ErrorMessage,
            });
        }

        return Results.Ok(new
        {
            // `ordered` and `entries` are aliases — `entries` matches the
            // Story 9-5 spec, `ordered` is preserved for the existing TS /
            // C# integration tests.
            ordered = orderedDtos,
            entries = orderedDtos,
            skipped = skippedDtos,
            recommendedProvider = result.RecommendedProvider,
            allExhausted = result.AllExhausted,
        });
    }

    /// <summary>
    /// Project a <see cref="ChainEntry"/> into the wire DTO. Returned shape
    /// mirrors the Story 9-5 spec: <c>provider</c>, <c>model</c>, <c>key</c>,
    /// <c>reason</c>, <c>healthy</c>, <c>circuitOpen</c>,
    /// <c>circuitOpenUntil</c>, <c>budgetAllowed</c>, <c>budgetSpent</c>,
    /// <c>recommended</c>.
    /// </summary>
    private static object MapEntryToDto(ChainEntry e) => new
    {
        provider = e.Provider.Provider,
        model = e.Provider.Model,
        key = e.Provider.Key,
        reason = e.Reason.ToString(),
        healthy = e.Healthy,
        circuitOpen = e.CircuitOpen,
        circuitOpenUntil = e.CircuitOpenUntil,
        budgetAllowed = e.BudgetAllowed,
        budgetSpent = e.BudgetSpent,
        recommended = e.Recommended,
    };

    private static string MapLegacyStatus(CircuitBreakerState state) => state switch
    {
        CircuitBreakerState.Closed => "healthy",
        CircuitBreakerState.HalfOpen => "degraded",
        CircuitBreakerState.Open => "down",
        _ => "unknown",
    };

    // ── Diagnostics endpoints (owned by Agent 3 — do not modify) ─────────────

    /// <summary>
    /// Max half-open <c>[from,to)</c> window a diagnostics read may span. Guards
    /// against a caller (e.g. <c>from=1970&amp;to=2100</c>) forcing an unbounded
    /// in-memory materialization of the diagnostics table (Story 23-6 review,
    /// Fix 2 — DoS). Reads spanning more than this are rejected with 400.
    /// </summary>
    private static readonly TimeSpan MaxDiagnosticsWindow = TimeSpan.FromDays(90);

    /// <summary>
    /// Parse an ISO-8601 date-boundary query value to a <see cref="DateTimeKind.Utc"/>
    /// instant. Uses <see cref="DateTimeStyles.AssumeUniversal"/> (no-offset ⇒ UTC) +
    /// <see cref="DateTimeStyles.AdjustToUniversal"/> (offset/Z ⇒ CONVERT to UTC) so a
    /// client offset (e.g. <c>+02:00</c>) is converted, never relabeled — matching
    /// <c>AgentDispatchEndpoints.ParseCreatedAfterUtc</c> and the project's TZ rule.
    /// The default minimal-API <c>DateTime</c> query binding parses a value to
    /// Kind=Local on a non-UTC host, which a downstream <c>SpecifyKind(_, Utc)</c>
    /// then relabels — shifting the window. Binding as a raw string + this parse
    /// yields the correct instant with Kind=Utc regardless of host TZ (Story 23-6
    /// review, Fix 3). Callers pass only non-empty values here.
    /// </summary>
    internal static bool TryParseUtcBoundary(string raw, out DateTime value)
        => DateTime.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);

    public static async Task<IResult> GetDiagnostics(
        IDiagnosticsRepository repo,
        [FromServices] ITenantContext tc,
        int? limit,
        int? offset)
    {
        // Fail closed (Story 23-6 review, Fix 1): a null tenant on this
        // tenant-scoped SettingsView route must NOT fan out over every
        // tenant's diagnostics. Reject before touching the repository.
        if (tc.TenantId is null)
        {
            return Results.NotFound(new { error = "no_active_tenant" });
        }

        var (items, total) = await repo.QueryAsync(
            providerKey: null, from: null, to: null,
            limit: limit ?? 50, offset: offset ?? 0,
            tenantId: tc.TenantId, success: null, model: null);
        return Results.Ok(new { items = items.Select(d => new { d.Id, d.ProviderKey, d.RequestDurationMs, d.TokensUsed, d.Cost, d.Success, d.CreatedAt }), total });
    }

    /// <summary>
    /// Query diagnostics with support for provider, date-range, success, and
    /// paging filters. Tenant scoping is applied via the ambient
    /// <see cref="ITenantContext"/> (EF global query filter).
    /// </summary>
    public static async Task<IResult> QueryDiagnostics(
        [FromServices] IDiagnosticsService service,
        [FromServices] ITenantContext tc,
        string? providerKey,
        string? from,
        string? to,
        int? limit,
        int? offset,
        bool? success,
        string? model)
    {
        // Fail closed (Story 23-6 review, Fix 1): a null tenant on this
        // tenant-scoped SettingsView route must NOT fan out over every
        // tenant's diagnostics. Reject before the service reaches the
        // cross-tenant StreamAcrossTenantsAsync path.
        if (tc.TenantId is null)
        {
            return Results.NotFound(new { error = "no_active_tenant" });
        }

        // Fix 3 — CONVERT any client offset to UTC rather than relabel it.
        DateTime? fromDt = null;
        DateTime? toDt = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!TryParseUtcBoundary(from, out var f))
                return Results.BadRequest(new { error = "invalid_from" });
            fromDt = f;
        }
        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!TryParseUtcBoundary(to, out var t))
                return Results.BadRequest(new { error = "invalid_to" });
            toDt = t;
        }

        var filter = new DiagnosticsFilter
        {
            ProviderKey = providerKey,
            From = fromDt,
            To = toDt,
            Success = success,
            Model = model,
            Limit = Math.Clamp(limit ?? 50, 1, 500),
            Offset = Math.Max(0, offset ?? 0),
            TenantId = tc.TenantId
        };
        var (items, total) = await service.QueryAsync(filter);
        return Results.Ok(new
        {
            items = items.Select(d => new
            {
                d.Id,
                d.ProviderKey,
                d.RequestDurationMs,
                d.TokensUsed,
                d.Cost,
                d.Model,
                d.Success,
                d.ErrorMessage,
                d.TenantId,
                d.CreatedAt
            }),
            total
        });
    }

    /// <summary>
    /// Return a diagnostics report. Two aggregation modes:
    /// <list type="bullet">
    ///   <item><c>?groupBy=provider|model|agentType</c> — per-dimension report
    ///         (TS shape, restored by finding 009).</item>
    ///   <item><c>?bucketSize=5m|hour|day</c> — time-bucketed report
    ///         (current C# behaviour).</item>
    /// </list>
    /// If <c>groupBy</c> is supplied it takes precedence; otherwise the
    /// time-bucketed report runs.
    /// </summary>
    public static async Task<IResult> GetReport(
        [FromServices] IDiagnosticsService service,
        [FromServices] ITenantContext tc,
        string? from,
        string? to,
        string? bucketSize,
        string? groupBy)
    {
        // Fail closed (Story 23-6 review, Fix 1): a null tenant on this
        // tenant-scoped SettingsView route must NOT fan out over every
        // tenant's economics (GetReportAsync → AggregateAsync fans out on a
        // null tenant). Reject before the service call.
        if (tc.TenantId is null)
        {
            return Results.NotFound(new { error = "no_active_tenant" });
        }

        // Fix 3 — CONVERT any client offset to UTC rather than relabel it.
        var fromDt = DateTime.UtcNow.AddDays(-1);
        var toDt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(from) && !TryParseUtcBoundary(from, out fromDt))
            return Results.BadRequest(new { error = "invalid_from" });
        if (!string.IsNullOrWhiteSpace(to) && !TryParseUtcBoundary(to, out toDt))
            return Results.BadRequest(new { error = "invalid_to" });

        // Fix 2 — reject an over-wide window before AggregateAsync materializes
        // the whole range in memory.
        if (toDt - fromDt > MaxDiagnosticsWindow)
        {
            return Results.BadRequest(new { error = "window_too_large", maxDays = MaxDiagnosticsWindow.TotalDays });
        }

        if (!string.IsNullOrWhiteSpace(groupBy))
        {
            if (!TryParseGroupBy(groupBy, out var dim))
            {
                return Results.BadRequest(new
                {
                    error = $"Invalid groupBy value: {groupBy}. " +
                            "Must be one of: provider, model, agentType",
                });
            }
            var dimReport = await service.GetDimensionReportAsync(
                tc.TenantId, fromDt, toDt, dim);
            return Results.Ok(dimReport);
        }

        var parsedBucket = ParseBucketSize(bucketSize, BucketSize.Hour);
        var report = await service.GetReportAsync(tc.TenantId, fromDt, toDt, parsedBucket);
        return Results.Ok(report);
    }

    /// <summary>
    /// Story 23-6 — deep provider diagnostics: per-provider latency percentiles
    /// (p50/p95/p99), error-class breakdown, token/cost analytics and per-model
    /// usage over a time range. Tenant-scoped via the ambient
    /// <see cref="ITenantContext"/> — a tenant sees only its own diagnostics and
    /// its own recorded spend, never a platform margin (Story 34-5 rule). A
    /// cross-tenant platform view lives on the <c>/api/admin/analytics/*</c>
    /// (PlatformOwnerAccess) surface, not here.
    /// </summary>
    public static async Task<IResult> GetDeepDiagnostics(
        [FromServices] IDiagnosticsService service,
        [FromServices] ITenantContext tc,
        string? from,
        string? to,
        string? providerKey)
    {
        // Fail closed (Story 23-6 review, Fix 1): a null tenant on this
        // tenant-scoped SettingsView route must NOT fan out over every
        // tenant's per-model economics. FetchDetailAsync loops
        // ActiveTenantIdsAsync() on a null tenant — a cross-tenant economics
        // dump. Reject BEFORE the service call. The cross-tenant view lives on
        // PlatformOwnerAccess admin routes, never here.
        if (tc.TenantId is null)
        {
            return Results.NotFound(new { error = "no_active_tenant" });
        }

        // Fix 3 — CONVERT any client offset to UTC rather than relabel it.
        var fromDt = DateTime.UtcNow.AddDays(-1);
        var toDt = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(from) && !TryParseUtcBoundary(from, out fromDt))
            return Results.BadRequest(new { error = "invalid_from" });
        if (!string.IsNullOrWhiteSpace(to) && !TryParseUtcBoundary(to, out toDt))
            return Results.BadRequest(new { error = "invalid_to" });

        // Fix 2 — reject an over-wide window before FetchDetailAsync
        // materializes the whole range in memory to compute percentiles.
        if (toDt - fromDt > MaxDiagnosticsWindow)
        {
            return Results.BadRequest(new { error = "window_too_large", maxDays = MaxDiagnosticsWindow.TotalDays });
        }

        var report = await service.GetDeepReportAsync(
            tc.TenantId, fromDt, toDt, providerKey);
        return Results.Ok(report);
    }

    private static bool TryParseGroupBy(string raw, out DimensionGroup result)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "provider":
                result = DimensionGroup.Provider;
                return true;
            case "model":
                result = DimensionGroup.Model;
                return true;
            case "agenttype":
            case "agent_type":
            case "agent-type":
                result = DimensionGroup.AgentType;
                return true;
            default:
                result = default;
                return false;
        }
    }

    /// <summary>
    /// Return current-period budget status for the given account id. The
    /// <paramref name="accountId"/> route parameter must parse as a
    /// <see cref="Guid"/>; bad input yields <c>400 Bad Request</c>.
    /// </summary>
    public static async Task<IResult> GetBudget(string accountId, [FromServices] IDiagnosticsService service)
    {
        if (!Guid.TryParse(accountId, out var id))
            return Results.BadRequest(new { error = "accountId must be a GUID." });

        var status = await service.GetBudgetAsync(id);
        return Results.Ok(status);
    }

    /// <summary>
    /// Replace the budget configuration for an account. Implements the
    /// missing PUT side of finding 005 — without this endpoint there was no
    /// way for an admin to set <c>LimitUsd</c> on a per-tenant basis, so
    /// budget enforcement could never fire.
    /// </summary>
    /// <remarks>
    /// Persistence is in-memory in the current build; a multi-replica
    /// deployment requires the Postgres-backed provider tracked in the
    /// budget-persistence story. <c>SettingsManage</c> gated at the route.
    /// </remarks>
    public static IResult UpdateBudget(
        string accountId,
        UpdateBudgetRequest req,
        [FromServices] IBudgetConfigProvider provider)
    {
        if (!Guid.TryParse(accountId, out var id))
            return Results.BadRequest(new { error = "accountId must be a GUID." });
        if (req is null)
            return Results.BadRequest(new { error = "Request body required." });
        if (req.LimitUsd < 0)
            return Results.BadRequest(new { error = "limitUsd must be >= 0." });
        if (req.AlertThreshold is < 0 or > 1)
            return Results.BadRequest(new { error = "alertThreshold must be in [0,1]." });
        if (req.PeriodDays is < 1 or > 366)
            return Results.BadRequest(new { error = "periodDays must be in [1,366]." });

        var now = DateTime.UtcNow;
        var period = TimeSpan.FromDays(req.PeriodDays);
        var cfg = new BudgetConfigModel(
            LimitUsd: req.LimitUsd,
            AlertThreshold: req.AlertThreshold,
            PeriodStart: now - period,
            PeriodEnd: now + period);

        provider.SetConfig(id, cfg);
        return Results.Ok(new
        {
            accountId = id,
            limitUsd = cfg.LimitUsd,
            alertThreshold = cfg.AlertThreshold,
            periodDays = req.PeriodDays,
        });
    }

    /// <summary>
    /// Accept a new diagnostic event. Writes through
    /// <see cref="IDiagnosticsService.RecordEventAsync"/> so the recent-events
    /// cache is kept warm for the settings UI.
    /// </summary>
    public static async Task<IResult> IngestDiagnostic(
        IngestDiagnosticRequest req,
        [FromServices] IDiagnosticsService service,
        [FromServices] ITenantContext tc)
    {
        var id = await service.RecordEventAsync(MapDiagnostic(req, tc.TenantId));
        return Results.Created($"/api/providers/diagnostics/{id}", new { id });
    }

    /// <summary>
    /// Batch diagnostic ingest — accepts up to 100 records per call.
    /// Mirrors the TS <c>POST /diagnostics</c> array shape (finding 010).
    /// </summary>
    public static async Task<IResult> IngestDiagnosticBatch(
        IngestDiagnosticRequest[] reqs,
        [FromServices] IDiagnosticsService service,
        [FromServices] ITenantContext tc)
    {
        if (reqs is null || reqs.Length == 0)
            return Results.BadRequest(new { error = "At least one diagnostics record is required" });
        if (reqs.Length > 100)
            return Results.BadRequest(new
            {
                error = $"Batch size {reqs.Length} exceeds max 100"
            });

        var ids = new List<Guid>(reqs.Length);
        foreach (var req in reqs)
        {
            var id = await service.RecordEventAsync(MapDiagnostic(req, tc.TenantId));
            ids.Add(id);
        }
        return Results.Created($"/api/providers/diagnostics/batch", new
        {
            recorded = ids.Count,
            ids,
        });
    }

    private static ProviderDiagnostic MapDiagnostic(IngestDiagnosticRequest req, Guid? tenantId)
    {
        // Default the input/output split: if caller only sent TokensUsed,
        // attribute it all to input so per-token cost recomputation works.
        var inputTok = req.InputTokens ?? (req.OutputTokens is null ? req.TokensUsed : 0);
        var outputTok = req.OutputTokens ?? 0;

        return new ProviderDiagnostic
        {
            ProviderKey = req.ProviderKey,
            RequestDurationMs = req.DurationMs,
            TokensUsed = req.TokensUsed,
            InputTokens = inputTok,
            OutputTokens = outputTok,
            Cost = req.Cost,
            Model = req.Model,
            Success = req.Success,
            ErrorMessage = req.Error,
            ErrorCode = req.ErrorCode,
            CorrelationId = req.CorrelationId,
            AgentType = req.AgentType,
            ProjectId = req.ProjectId,
            EngineId = req.EngineId,
            TaskId = req.TaskId,
            TaskType = req.TaskType,
            // RequestType is the legacy field that mirrors EventType when
            // the caller doesn't set it explicitly.
            RequestType = req.EventType ?? req.TaskType,
            TenantId = tenantId,
        };
    }

    private static BucketSize ParseBucketSize(string? raw, BucketSize fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return raw.Trim().ToLowerInvariant() switch
        {
            "5m" or "5min" or "fiveminutes" or "5minutes" or "5-min" => BucketSize.FiveMinutes,
            "1h" or "hour" or "hourly" or "1hour" => BucketSize.Hour,
            "1d" or "day" or "daily" or "1day" => BucketSize.Day,
            _ => Enum.TryParse<BucketSize>(raw, ignoreCase: true, out var parsed) ? parsed : fallback
        };
    }

    // ── Provider session endpoints (Story 9-4 — ported from TS) ─────────────

    private static readonly System.Text.RegularExpressions.Regex HandleUuidRegex =
        new("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Create a provider session and return its handle. Mirrors the TS
    /// <c>POST /providers/create</c> contract.
    /// </summary>
    public static async Task<IResult> CreateProvider(
        CreateProviderSessionRequest req,
        [FromServices] IProviderSessionService sessions,
        [FromServices] ITenantContext tc)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Provider))
        {
            return Results.BadRequest(new { error = "provider is required" });
        }

        var model = string.IsNullOrWhiteSpace(req.Model) ? "default" : req.Model;
        var session = await sessions.CreateAsync(req.Provider, model, tc.TenantId);
        return Results.Created(
            $"/api/providers/providers/{session.Handle}",
            new CreateProviderSessionResponse(session.Handle, session.Provider, session.Model));
    }

    /// <summary>
    /// Execute an invocation against the session identified by
    /// <paramref name="handle"/>. Tenant-scoped — a handle created under
    /// tenant A is not executable by tenant B (returns 404).
    /// </summary>
    public static async Task<IResult> ExecuteProvider(
        string handle,
        ExecuteProviderSessionRequest req,
        [FromServices] IProviderSessionService sessions,
        [FromServices] ITenantContext tc)
    {
        if (!HandleUuidRegex.IsMatch(handle))
        {
            return Results.BadRequest(new { error = "Invalid session handle format" });
        }

        var prompt = req?.Input ?? req?.Prompt;
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return Results.BadRequest(new { error = "input (or legacy 'prompt') is required" });
        }

        try
        {
            var result = await sessions.ExecuteTenantScopedAsync(
                callerTenantId: tc.TenantId,
                handle: handle,
                req: new ExecuteRequest(
                    Handle: handle,
                    Input: prompt!,
                    MaxTokens: req?.MaxTokens,
                    Temperature: req?.Temperature));

            return Results.Ok(new ExecuteProviderSessionResponse(
                Content: result.Content,
                TokenUsage: result.TokenUsage,
                CostUsd: result.CostUsd,
                DurationMs: result.DurationMs));
        }
        catch (ProviderSessionNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (ProviderNotSupportedException ex)
        {
            // 501 (Not Implemented) is the most accurate code for "provider
            // is registered but the transport adapter isn't ported yet".
            return Results.Problem(
                title: "PROVIDER_NOT_SUPPORTED",
                detail: ex.Message,
                statusCode: 501);
        }
    }

    /// <summary>
    /// Dispose a session. Returns 404 if the handle does not belong to the
    /// caller's tenant.
    /// </summary>
    public static async Task<IResult> DeleteProvider(
        string handle,
        [FromServices] IProviderSessionService sessions,
        [FromServices] ITenantContext tc)
    {
        if (!HandleUuidRegex.IsMatch(handle))
        {
            return Results.BadRequest(new { error = "Invalid session handle format" });
        }

        var disposed = await sessions.DeleteTenantScopedAsync(tc.TenantId, handle);
        if (!disposed)
        {
            return Results.NotFound(new { error = $"Session not found: {handle}" });
        }
        return Results.Ok(new { disposed = true });
    }

    /// <summary>
    /// List active sessions scoped to the caller's tenant.
    /// </summary>
    public static async Task<IResult> ListSessions(
        [FromServices] IProviderSessionService sessions,
        [FromServices] ITenantContext tc)
    {
        var list = await sessions.ListAsync(tc.TenantId);
        var dto = list.Select(s => new ProviderSessionDto(
            s.Handle, s.Provider, s.Model, s.CreatedAt, s.LastUsed, s.TenantId)).ToList();
        return Results.Ok(new { sessions = dto, count = dto.Count });
    }
}

/// <summary>
/// Request body for <c>POST /api/providers/chain/resolve</c>. Story 9-5 added
/// the optional <see cref="AccountId"/> override; when omitted the resolver
/// uses the ambient <see cref="ITenantContext.TenantId"/> for budget lookup.
/// </summary>
/// <param name="Role">Agent role (e.g. <c>developer</c>, <c>tester</c>).</param>
/// <param name="Action">Action context (e.g. <c>code_generation</c>, <c>test</c>).</param>
/// <param name="AccountId">
/// Optional GUID overriding which account's budget is consulted. Useful for
/// admin tools that resolve chains on behalf of another tenant. Bad input
/// yields <c>400 Bad Request</c>.
/// </param>
public sealed record ResolveChainRequest(
    string Role,
    string Action,
    string? AccountId = null);

/// <summary>
/// Request body for <c>PUT /api/providers/diagnostics/budget/{accountId}</c>.
/// Limits cap the rolling-window USD spend for the tenant; alerts fire at
/// <c>AlertThreshold</c> (e.g. 0.8 = 80%).
/// </summary>
public sealed record UpdateBudgetRequest(
    decimal LimitUsd,
    double AlertThreshold = 0.8,
    int PeriodDays = 30);
