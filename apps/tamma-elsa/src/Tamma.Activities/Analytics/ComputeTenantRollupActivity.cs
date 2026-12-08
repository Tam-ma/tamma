using System.Globalization;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;

namespace Tamma.Activities.Analytics;

/// <summary>
/// Story 28-10 — per-tenant hourly rollup step. Reads one tenant's
/// <c>domain_events</c> (via <see cref="ITenantDbContextFactory"/>) for
/// the target hour, aggregates into a
/// <see cref="PlatformAnalyticsHourly"/> row on the control-plane DB, and
/// upserts on the <c>(Hour, TenantId)</c> unique index so a replay is a
/// no-op.
///
/// <para>Per-tenant failures are caught at the workflow layer (the parent
/// fan-out tolerates 5% per-bucket loss — matches Story 28-10 AC5) so
/// this activity always throws on error; it never swallows. Callers wrap
/// the invocation in a <c>try/catch</c> and emit
/// <c>ANALYTICS.ROLLUP.TENANT_FAILED</c> with the tenant id.</para>
///
/// <para>Idempotency strategy: the activity reads the existing row (if
/// any) for <c>(Hour, TenantId)</c> and updates it in place, otherwise
/// inserts. The unique partial index
/// <c>UX_platform_analytics_hourly_Hour_TenantId</c> is the backstop —
/// concurrent replays of the same bucket on the same tenant collapse to
/// one row.</para>
/// </summary>
[Activity(
    "Tamma.Analytics",
    "Compute Tenant Rollup",
    "Aggregate one tenant's domain_events for a single hour into platform_analytics_hourly.",
    Kind = ActivityKind.Task)]
public sealed class ComputeTenantRollupActivity : TammaAsyncActivity
{
    [Input(Description = "Tenant id to roll up.")]
    public Input<Guid> TenantId { get; set; } = default!;

    [Input(Description = "UTC top-of-hour bucket this rollup targets.")]
    public Input<DateTime> Hour { get; set; } = default!;

    public override string? EventType => "ANALYTICS.ROLLUP.TENANT";

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        var tenantId = TenantId.Get(context);
        var hour = AnalyticsRollupEvents.TruncateToHour(Hour.Get(context));

        Logger ??= context.GetService<ILogger<ComputeTenantRollupActivity>>();

        var cpFactory = context.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>();
        var tenantFactory = context.GetRequiredService<ITenantDbContextFactory>();
        var publisher = context.GetRequiredService<IPlatformEventPublisher>();

        await ComputeAsync(
            cpFactory,
            tenantFactory,
            publisher,
            tenantId,
            hour,
            Logger,
            context.CancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Pure-DI entry point — does the same read-compute-upsert cycle as
    /// <see cref="RunAsync"/> but takes its dependencies explicitly so
    /// callers outside the Elsa activity graph (the fan-out activity,
    /// unit tests, the admin "rerun one tenant" endpoint) can drive it
    /// without a fake <see cref="ActivityExecutionContext"/>.
    /// </summary>
    public static async Task ComputeAsync(
        IDbContextFactory<ControlPlaneDbContext> cpFactory,
        ITenantDbContextFactory tenantFactory,
        IPlatformEventPublisher publisher,
        Guid tenantId,
        DateTime hour,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cpFactory);
        ArgumentNullException.ThrowIfNull(tenantFactory);
        ArgumentNullException.ThrowIfNull(publisher);

        hour = AnalyticsRollupEvents.TruncateToHour(hour);
        var hourEnd = hour.AddHours(1);

        // ── Aggregate from the tenant's domain_events ──
        await using var tenantDb = await tenantFactory
            .CreateAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);

        var workflowsStarted = await tenantDb.WorkflowInstances
            .AsNoTracking()
            .CountAsync(w => w.CreatedAt >= hour && w.CreatedAt < hourEnd, cancellationToken)
            .ConfigureAwait(false);

        var workflowsCompleted = await tenantDb.WorkflowInstances
            .AsNoTracking()
            .CountAsync(
                w => w.CreatedAt >= hour && w.CreatedAt < hourEnd && w.Status == "completed",
                cancellationToken)
            .ConfigureAwait(false);

        var workflowsFailed = await tenantDb.WorkflowInstances
            .AsNoTracking()
            .CountAsync(
                w => w.CreatedAt >= hour && w.CreatedAt < hourEnd && w.Status == "failed",
                cancellationToken)
            .ConfigureAwait(false);

        // Agent-dispatch events come in TWO real families: the Story 38-2
        // mediation events are underscore-prefixed
        // (AGENT_DISPATCH.RUN_TRIGGERED.*) and the legacy alert/analytics
        // family is dotted (AGENT.DISPATCH.*). A dotted LIKE pattern would
        // NEVER match the underscore family (and worse, '_' is a LIKE
        // single-char wildcard), so we use StartsWith — EF escapes the '_'
        // and it translates on both Postgres and the InMemory provider, so
        // unit tests and production share the same predicate. Only the
        // RUN_TRIGGERED terminal (one per dispatch) counts; RUN_POLLED /
        // RESULTS_COLLECTED are follow-up ops, not dispatches. Mirrors
        // ComputeTenantDimensionalRollupActivity.
        var agentDispatches = await tenantDb.DomainEvents
            .AsNoTracking()
            .CountAsync(
                e => e.CreatedAt >= hour && e.CreatedAt < hourEnd
                     && (e.Type.StartsWith("AGENT.DISPATCH.")
                         || e.Type.StartsWith("AGENT_DISPATCH.RUN_TRIGGERED.")),
                cancellationToken)
            .ConfigureAwait(false);

        // LLM.CALL.SUCCESS data column carries { costUsd, inputTokens,
        // outputTokens } per Story 9-2, and Tags carries { billing_mode } per
        // Story 35-2. Pull rows (bounded by the hour window) and aggregate in
        // memory so we share the same JSON parsing logic and split tokens by
        // billing_mode for Story 35-3.
        var llmRows = await tenantDb.DomainEvents
            .AsNoTracking()
            .Where(e => e.CreatedAt >= hour && e.CreatedAt < hourEnd
                        && e.Type == "LLM.CALL.SUCCESS")
            .Select(e => new { e.Data, e.Tags })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var (costUsd, tokensIn, tokensOut, platformTokensIn, platformTokensOut, byokTokensIn, byokTokensOut) =
            AggregateLlmUsageByBillingMode(llmRows.Select(r =>
                ((string?)Tamma.Data.Crypto.DomainEventCipherInterceptor.Open(tenantDb, r.Data), (string?)r.Tags)));

        // ── Upsert into the CP fact table ──
        await using var cp = await cpFactory
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        var existing = await cp.PlatformAnalyticsHourly
            .FirstOrDefaultAsync(
                r => r.Hour == hour && r.TenantId == tenantId,
                cancellationToken)
            .ConfigureAwait(false);

        var now = DateTime.UtcNow;
        if (existing is null)
        {
            cp.PlatformAnalyticsHourly.Add(new PlatformAnalyticsHourly
            {
                Id = Guid.NewGuid(),
                Hour = hour,
                TenantId = tenantId,
                WorkflowsStarted = workflowsStarted,
                WorkflowsCompleted = workflowsCompleted,
                WorkflowsFailed = workflowsFailed,
                AgentDispatches = agentDispatches,
                TokensIn = tokensIn,
                TokensOut = tokensOut,
                PlatformTokensIn = platformTokensIn,
                PlatformTokensOut = platformTokensOut,
                ByokTokensIn = byokTokensIn,
                ByokTokensOut = byokTokensOut,
                CostUsd = costUsd,
                ActiveTenantsAtHourEnd = 0,
                ComputedAt = now,
            });
        }
        else
        {
            existing.WorkflowsStarted = workflowsStarted;
            existing.WorkflowsCompleted = workflowsCompleted;
            existing.WorkflowsFailed = workflowsFailed;
            existing.AgentDispatches = agentDispatches;
            existing.TokensIn = tokensIn;
            existing.TokensOut = tokensOut;
            existing.PlatformTokensIn = platformTokensIn;
            existing.PlatformTokensOut = platformTokensOut;
            existing.ByokTokensIn = byokTokensIn;
            existing.ByokTokensOut = byokTokensOut;
            existing.CostUsd = costUsd;
            existing.ComputedAt = now;
        }

        await cp.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Emit a durable completion event so the runbook can see exactly
        // which tenant×hour tuples have been rolled up.
        await publisher.AppendAndPublishAsync(
            AnalyticsRollupEvents.BuildEvent(
                AnalyticsRollupEvents.TenantRollupCompleted,
                hour,
                tenantId,
                data: new Dictionary<string, object?>
                {
                    ["workflowsStarted"] = workflowsStarted,
                    ["workflowsCompleted"] = workflowsCompleted,
                    ["workflowsFailed"] = workflowsFailed,
                    ["agentDispatches"] = agentDispatches,
                    ["tokensIn"] = tokensIn,
                    ["tokensOut"] = tokensOut,
                    ["costUsd"] = costUsd,
                }),
            cancellationToken).ConfigureAwait(false);

        logger?.LogInformation(
            "analytics.rollup.tenant_completed tenantId={TenantId} hour={Hour} workflowsStarted={Started} workflowsCompleted={Completed} workflowsFailed={Failed} tokensIn={In} tokensOut={Out} costUsd={Cost}",
            tenantId, hour, workflowsStarted, workflowsCompleted, workflowsFailed, tokensIn, tokensOut, costUsd);
    }

    /// <summary>
    /// Sums <c>costUsd</c>, <c>inputTokens</c>, <c>outputTokens</c> from
    /// a batch of <c>LLM.CALL.SUCCESS</c> data-column JSON blobs.
    /// Malformed rows are skipped (same tolerance as the live
    /// <c>PlatformAnalyticsService</c> so historical events predating
    /// Story 9-2 don't break the rollup).
    /// </summary>
    internal static (decimal CostUsd, long TokensIn, long TokensOut) AggregateLlmUsage(
        IEnumerable<string?> dataBlobs)
    {
        var cost = 0m;
        var tokensIn = 0L;
        var tokensOut = 0L;

        foreach (var blob in dataBlobs)
        {
            var (c, ti, to) = ExtractLlmUsage(blob);
            cost += c;
            tokensIn += ti;
            tokensOut += to;
        }

        return (Math.Round(cost, 4, MidpointRounding.AwayFromZero), tokensIn, tokensOut);
    }

    /// <summary>
    /// Story 35-3 — sums <c>costUsd</c>, total <c>inputTokens</c>/<c>outputTokens</c>,
    /// and the <c>billing_mode</c>-split counters (<c>platform</c> vs <c>byok</c>)
    /// from <c>LLM.CALL.SUCCESS</c> rows. Missing or unknown <c>billing_mode</c>
    /// tags default to <c>platform</c> so a tagging gap is never silently free.
    /// </summary>
    public static (
        decimal CostUsd,
        long TokensIn,
        long TokensOut,
        long PlatformTokensIn,
        long PlatformTokensOut,
        long ByokTokensIn,
        long ByokTokensOut) AggregateLlmUsageByBillingMode(
        IEnumerable<(string? Data, string? Tags)> rows)
    {
        var cost = 0m;
        var tokensIn = 0L;
        var tokensOut = 0L;
        var platformIn = 0L;
        var platformOut = 0L;
        var byokIn = 0L;
        var byokOut = 0L;

        foreach (var (data, tags) in rows)
        {
            var (c, ti, to) = ExtractLlmUsage(data);
            cost += c;
            tokensIn += ti;
            tokensOut += to;

            if (IsByokBillingMode(tags))
            {
                byokIn += ti;
                byokOut += to;
            }
            else
            {
                platformIn += ti;
                platformOut += to;
            }
        }

        return (
            Math.Round(cost, 4, MidpointRounding.AwayFromZero),
            tokensIn,
            tokensOut,
            platformIn,
            platformOut,
            byokIn,
            byokOut);
    }

    private static bool IsByokBillingMode(string? tags)
    {
        if (string.IsNullOrWhiteSpace(tags)) return false;
        try
        {
            using var doc = JsonDocument.Parse(tags);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("billing_mode", out var el) ||
                doc.RootElement.TryGetProperty("billingMode", out el))
            {
                var raw = el.ValueKind == JsonValueKind.String ? el.GetString() : null;
                return string.Equals(raw, "byok", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts <c>costUsd</c>, <c>inputTokens</c>, <c>outputTokens</c> from a
    /// single <c>LLM.CALL.SUCCESS</c> data-column JSON blob. Malformed / empty
    /// / non-object blobs contribute zero (same tolerance as
    /// <see cref="AggregateLlmUsage"/>). Shared by the Story 36-2 dimensional
    /// rollup so per-event measure extraction never drifts from the tenant
    /// rollup. Cost is NOT rounded here — callers round the aggregate.
    /// </summary>
    internal static (decimal CostUsd, long TokensIn, long TokensOut) ExtractLlmUsage(string? blob)
    {
        if (string.IsNullOrWhiteSpace(blob)) return (0m, 0L, 0L);
        try
        {
            using var doc = JsonDocument.Parse(blob);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (0m, 0L, 0L);

            var cost = root.TryGetProperty("costUsd", out var costEl) ? ReadDecimal(costEl) : 0m;
            var tokensIn = root.TryGetProperty("inputTokens", out var inEl) ? ReadLong(inEl) : 0L;
            var tokensOut = root.TryGetProperty("outputTokens", out var outEl) ? ReadLong(outEl) : 0L;
            return (cost, tokensIn, tokensOut);
        }
        catch (JsonException)
        {
            // Skip malformed rows — see method doc-comment.
            return (0m, 0L, 0L);
        }
    }

    private static decimal ReadDecimal(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number => el.TryGetDecimal(out var d) ? d : 0m,
        JsonValueKind.String => decimal.TryParse(
            el.GetString(),
            NumberStyles.Any,
            CultureInfo.InvariantCulture,
            out var d) ? d : 0m,
        _ => 0m,
    };

    private static long ReadLong(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Number => el.TryGetInt64(out var n) ? n : 0L,
        JsonValueKind.String => long.TryParse(
            el.GetString(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var n) ? n : 0L,
        _ => 0L,
    };
}
