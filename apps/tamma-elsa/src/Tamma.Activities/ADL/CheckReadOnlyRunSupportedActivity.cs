using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.ADL;

/// <summary>
/// The is-supported check before a read-only runner task (a review or a security scan).
/// Some platforms' runners have no read-only mode: a review dispatched there is refused by
/// the API. This step asks first, so the workflow can take its defined alternative
/// (skip with an audit event) instead of failing on the refusal.
///
/// <para>Same probe and same semantics as <see cref="CheckPlatformCapabilityActivity"/>:
/// only a successful probe that names a platform without the mode answers
/// <c>Unsupported</c>. An unreachable probe answers <c>Supported</c>, and the dispatch
/// itself then decides.</para>
/// </summary>
[Activity("Tamma.ADL", "Check Read-Only Run Supported",
    "Does this platform's runner have a read-only mode (review / security scan)?",
    Kind = ActivityKind.Task)]
[FlowNode("Supported", "Unsupported")]
public class CheckReadOnlyRunSupportedActivity : Activity
{
    /// <summary>
    /// Platform kinds whose runner has no read-only mode. Must match the refusal in
    /// <c>AgentDispatchMediationService.TriggerRunCoreAsync</c> (pinned by test).
    /// </summary>
    public static readonly IReadOnlyCollection<string> PlatformsWithoutReadOnlyRuns = new[] { "gitlab" };

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string) for driver resolution; empty = single-user/platform")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "The resolved platform kind (github/gitlab/...), when the probe answered")]
    public Output<string?> PlatformKind { get; set; } = default!;

    [JsonConstructor]
    public CheckReadOnlyRunSupportedActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repository = Repository.Get(context) ?? "";
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var logger = context.GetService<ILogger<CheckReadOnlyRunSupportedActivity>>();

        GitCapabilitiesResponse? response = null;
        try
        {
            response = await context.GetRequiredService<TammaApiClient>()
                .GetGitPlatformCapabilitiesAsync(repository, tenantId, context.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Capability probe threw for {Repository}; treating read-only run support as unknown (proceed)", repository);
        }

        var supported = Evaluate(response, out var platformKind);
        PlatformKind.Set(context, platformKind);
        if (!supported)
            logger?.LogInformation("Platform {PlatformKind} has no read-only runner mode for {Repository}", platformKind, repository);
        await context.CompleteActivityWithOutcomesAsync(supported ? "Supported" : "Unsupported");
    }

    /// <summary>Pure decision: unsupported only on a successful probe naming a platform without the mode.</summary>
    public static bool Evaluate(GitCapabilitiesResponse? response, out string? platformKind)
    {
        platformKind = response?.PlatformKind;
        if (response is not { Success: true } || string.IsNullOrWhiteSpace(platformKind)) return true;
        return !PlatformsWithoutReadOnlyRuns.Contains(platformKind.Trim(), StringComparer.OrdinalIgnoreCase);
    }
}
