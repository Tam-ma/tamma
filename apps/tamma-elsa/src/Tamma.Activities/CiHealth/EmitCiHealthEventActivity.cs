using System.Globalization;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.CiHealth;

namespace Tamma.Activities.CiHealth;

/// <summary>
/// Emits one <c>CI.HEALTH.*</c> event through the engine event drain. The API's ci-health
/// ledger reads these back (issues filed, revert and quarantine pull requests), so the
/// repository goes in <c>Tags.repository</c> and the fields in <c>Data</c>.
/// </summary>
[Activity("Tamma.CiHealth", "Emit CI Health Event", "Emit a CI.HEALTH.* audit event", Kind = ActivityKind.Task)]
public class EmitCiHealthEventActivity : Activity
{
    [Input(Description = "Event type (CiHealthEvents)")]
    public Input<string> EventType { get; set; } = default!;

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "CI run id")]
    public Input<string?> RunId { get; set; } = new((string?)null);

    [Input(Description = "Failing commit")]
    public Input<string?> Sha { get; set; } = new((string?)null);

    [Input(Description = "CI job (quarantine)")]
    public Input<string?> Job { get; set; } = new((string?)null);

    [Input(Description = "Issue number, 0 for none")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Issue kind: ci-broken or flaky")]
    public Input<string?> Kind { get; set; } = new((string?)null);

    [Input(Description = "Pull request number, 0 for none")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Plain-language detail (never a secret)")]
    public Input<string?> Detail { get; set; } = new((string?)null);

    [JsonConstructor]
    public EmitCiHealthEventActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var evt = Build(
            EventType.GetOrDefault(context) ?? CiHealthEvents.Failed,
            Repository.GetOrDefault(context), TenantId.GetOrDefault(context),
            RunId.GetOrDefault(context), Sha.GetOrDefault(context), Job.GetOrDefault(context),
            IssueNumber.GetOrDefault(context), Kind.GetOrDefault(context), PrNumber.GetOrDefault(context),
            Detail.GetOrDefault(context));
        TammaEventEmitter.Emit(context, this, context.GetService<ILogger<EmitCiHealthEventActivity>>(), evt);
        await context.CompleteActivityAsync();
    }

    public const int MaxDetailChars = 4000;

    /// <summary>Pure mapping to the engine event (exposed for tests).</summary>
    public static TammaEvent Build(
        string type, string? repository, string? tenantId, string? runId, string? sha, string? job,
        int issueNumber, string? kind, int prNumber, string? detail)
    {
        var tags = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(repository))
        {
            tags["repository"] = repository;
            tags["correlationId"] = CiHealthEvents.LedgerKey(repository);
        }
        if (Guid.TryParse(tenantId, out var tid) && tid != Guid.Empty) tags["tenantId"] = tid.ToString("D");
        if (issueNumber > 0)
        {
            tags["issueId"] = issueNumber.ToString(CultureInfo.InvariantCulture);
            tags["issueNumber"] = issueNumber.ToString(CultureInfo.InvariantCulture);
        }
        if (prNumber > 0) tags["prId"] = prNumber.ToString(CultureInfo.InvariantCulture);

        var data = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(runId)) data["runId"] = runId;
        if (!string.IsNullOrWhiteSpace(sha)) data["sha"] = sha;
        if (!string.IsNullOrWhiteSpace(job)) data["job"] = job;
        if (issueNumber > 0) data["issueNumber"] = issueNumber;
        if (!string.IsNullOrWhiteSpace(kind)) data["kind"] = kind;
        if (prNumber > 0) data["prNumber"] = prNumber;
        if (!string.IsNullOrWhiteSpace(detail))
            data["detail"] = detail.Length <= MaxDetailChars ? detail : detail[..MaxDetailChars];

        return new TammaEvent
        {
            EventType = type,
            Status = type == CiHealthEvents.Failed ? "error" : "success",
            Tags = tags,
            Data = data,
        };
    }
}
