using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Tamma.Api.Services.Agents;

namespace Tamma.Api.Services.PromptStore.Published;

/// <summary>
/// Not ready while no prompts were read, neither from the store nor from the kept copy. Degraded, which still takes
/// requests, while single prompts are missing: only their role and action fail. Names prompts, never their text.
/// </summary>
public sealed class PublishedPromptsHealthCheck(PublishedPromptState state) : IHealthCheck
{
    public const string Name = "prompts";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (state.Active is not { } set)
            return Task.FromResult(new HealthCheckResult(context.Registration?.FailureStatus ?? HealthStatus.Unhealthy,
                $"Prompts are missing: none were read from the prompt store ({state.LastFailure ?? "not checked yet"}).",
                data: new Dictionary<string, object> { ["lastFailure"] = state.LastFailure ?? "not checked yet" }));

        var missing = RolePhaseMap.EligibleActions
            .SelectMany(role => role.Value.Select(action => $"{role.Key.ToWire()}/{action.ToWire()}").Append($"{role.Key.ToWire()}/{PublishedPrompt.SystemName}"))
            .Concat(set.Unavailable)
            .Where(name => set.Find(name) is null)
            .Distinct().Order(StringComparer.Ordinal).ToList();
        var data = new Dictionary<string, object> { ["index"] = set.Seq, ["missing"] = missing };
        if (state.LastFailure is { } failure) data["lastFailure"] = failure;
        return Task.FromResult(missing.Count == 0
            ? HealthCheckResult.Healthy($"Prompts of index {set.Seq} in use.", data)
            : HealthCheckResult.Degraded($"Prompts missing or bad in index {set.Seq}: {string.Join(", ", missing)}", data: data));
    }

    /// <summary>
    /// <c>/health/ready</c>: the checks tagged <c>ready</c>. The body has the overall status and, of this check only, its
    /// status, index number, missing prompt names and last failure reason.
    /// </summary>
    public static readonly HealthCheckOptions Ready = new()
    {
        Predicate = check => check.Tags.Contains("ready"),
        ResponseWriter = (context, report) => context.Response.WriteAsJsonAsync(new
        {
            status = report.Status.ToString(),
            prompts = report.Entries.TryGetValue(Name, out var entry) ? new { status = entry.Status.ToString(), details = entry.Data } : null,
        }),
    };
}
