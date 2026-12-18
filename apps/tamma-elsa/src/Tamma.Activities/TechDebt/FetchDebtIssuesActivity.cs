using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.Core.TechDebt;

namespace Tamma.Activities.TechDebt;

/// <summary>
/// Story 41-11 — the open issues of one repository that carry a given label. A failed or
/// unreadable read throws <see cref="DebtIssueSourceException"/>; it never returns an empty
/// list in place of an error.
/// </summary>
public interface IDebtIssueSource
{
    Task<DebtIssueListing> ListOpenAsync(
        string repository, string? tenantId, string label, CancellationToken ct);
}

/// <summary>
/// The issues read for one label. <see cref="Truncated"/> is true when the read stopped at its
/// page limit with the last page full, so there may be more issues it did not read.
/// </summary>
public sealed record DebtIssueListing(IReadOnlyList<DebtIssue> Issues, bool Truncated);

/// <summary>A debt-issue read failed. The message names the status, never a secret.</summary>
public sealed class DebtIssueSourceException(string message) : Exception(message);

/// <summary>
/// <see cref="IDebtIssueSource"/> over the engine callback <c>GET /api/engine/issues</c>, which
/// reads the tenant's own tracker through its platform connection. Pages until an empty page, up
/// to <see cref="MaxPages"/> pages of <see cref="PageSize"/>. A short page is not the end: the
/// platform client drops pull requests from each page, and unreadable entries are dropped too.
/// A read that reaches the page limit on a non-empty page is reported as
/// <see cref="DebtIssueListing.Truncated"/>, never silently.
/// </summary>
public sealed class EngineDebtIssueSource(HttpClient http, string baseUrl) : IDebtIssueSource
{
    public const int PageSize = 100;
    public const int MaxPages = 10;

    public async Task<DebtIssueListing> ListOpenAsync(
        string repository, string? tenantId, string label, CancellationToken ct)
    {
        var all = new List<DebtIssue>();
        var lastPageHadIssues = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var url = $"{baseUrl}/api/engine/issues?repo={Uri.EscapeDataString(repository)}&state=open"
                      + $"&labels={Uri.EscapeDataString(label)}&per_page={PageSize}&page={page}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (CreateBranchActivity.NormalizeTenant(tenantId) is { } tenant)
                request.Headers.Add("X-Tenant-Id", tenant);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new DebtIssueSourceException(
                    $"Listing '{label}' issues failed with status {(int)response.StatusCode}.");
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var issues = TechDebtTriage.ParseIssuePage(body)
                ?? throw new DebtIssueSourceException($"The '{label}' issue list could not be read.");
            all.AddRange(issues);
            lastPageHadIssues = issues.Count > 0;
            if (!lastPageHadIssues) break;
        }
        return new DebtIssueListing(all, lastPageHadIssues);
    }
}

/// <summary>
/// Story 41-11 — reads the open issues labelled <c>tech-debt</c> or <c>known-issue</c> for the
/// sweep. <b>Fail loud</b>: any failed or unreadable read completes the <c>Failure</c> outcome
/// with <see cref="FailureReason"/>, so the sweep records <c>TECH_DEBT.SWEEP.FAILED</c> instead of
/// reporting that there is no debt. No source configured is also a failure. A read that stopped
/// at its page limit succeeds with <see cref="Truncated"/> set, and the sweep reports it.
/// </summary>
[Activity("Tamma.TechDebt", "Fetch Debt Issues",
    "Read the open tech-debt and known-issue issues of a repository",
    Kind = ActivityKind.Task)]
[FlowNode("Success", "Failure")]
public class FetchDebtIssuesActivity : TammaOutcomeActivity
{
    [Input(Description = "Repository (owner/repo)")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id for the engine callback")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "The issues (JSON array of DebtIssue), one per issue number")]
    public Output<string> IssuesJson { get; set; } = default!;

    [Output(Description = "Why the read failed; empty on success")]
    public Output<string> FailureReason { get; set; } = default!;

    [Output(Description = "True when a read stopped at its page limit, so some issues may not have been read")]
    public Output<bool> Truncated { get; set; } = default!;

    [JsonConstructor]
    public FetchDebtIssuesActivity() { }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        var repo = Repository.GetOrDefault(context) ?? "";
        var tenant = TenantId.GetOrDefault(context);
        Logger ??= context.GetService<ILogger<FetchDebtIssuesActivity>>();

        var source = context.GetService<IDebtIssueSource>() ?? EngineSource(context);
        if (source is null)
        {
            await FailAsync(context, "No issue source is configured (Engine:CallbackUrl is not set).");
            return;
        }

        try
        {
            var all = new List<DebtIssue>();
            var truncated = false;
            foreach (var label in TechDebtTriage.SourceLabels)
            {
                var listing = await source.ListOpenAsync(repo, tenant, label, context.CancellationToken);
                all.AddRange(listing.Issues);
                truncated |= listing.Truncated;
            }
            if (truncated)
                Logger?.LogWarning("The debt issue read for {Repo} stopped at its page limit; some issues were not read", repo);
            var unique = all.GroupBy(i => i.Number).Select(g => g.OrderByDescending(i => i.Labels.Count).First()).ToList();
            IssuesJson.Set(context, JsonSerializer.Serialize(unique));
            FailureReason.Set(context, "");
            Truncated.Set(context, truncated);
            await context.CompleteActivityWithOutcomesAsync("Success");
        }
        catch (Exception ex) when (ex is DebtIssueSourceException or HttpRequestException or TaskCanceledException)
        {
            Logger?.LogError(ex, "Reading debt issues failed for {Repo}", repo);
            await FailAsync(context, ex is DebtIssueSourceException ? ex.Message : "The issue list could not be reached.");
        }
    }

    private async Task FailAsync(ActivityExecutionContext context, string reason)
    {
        IssuesJson.Set(context, "[]");
        FailureReason.Set(context, reason);
        Truncated.Set(context, false);
        await context.CompleteActivityWithOutcomesAsync("Failure");
    }

    private static IDebtIssueSource? EngineSource(ActivityExecutionContext context)
    {
        var callbackUrl = context.GetService<IConfiguration>()?["Engine:CallbackUrl"];
        var factory = context.GetService<IHttpClientFactory>();
        return string.IsNullOrWhiteSpace(callbackUrl) || factory is null
            ? null
            : new EngineDebtIssueSource(factory.CreateClient("tamma-engine"), callbackUrl.TrimEnd('/'));
    }

    /// <summary>Read the <see cref="IssuesJson"/> output back; an unreadable value is an empty list.</summary>
    public static IReadOnlyList<DebtIssue> ReadIssues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<DebtIssue>();
        try
        {
            return JsonSerializer.Deserialize<List<DebtIssue>>(json) ?? new List<DebtIssue>();
        }
        catch (JsonException)
        {
            return Array.Empty<DebtIssue>();
        }
    }
}
