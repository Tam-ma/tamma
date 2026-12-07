using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.ADL;
using Tamma.Activities.LlmCall;

namespace Tamma.Activities.Release;

/// <summary>
/// The release flow's first read (through the API): the latest published release, the
/// commits on the base branch since it, and what blocks a release now (open
/// <c>tamma:release-blocker</c> issues, a red main).
/// </summary>
[Activity("Tamma.Release", "Collect Release Changes",
    "Read the last release, the commits since it and the release blockers",
    Kind = ActivityKind.Task)]
[FlowNode("Done", "Error")]
public class CollectReleaseChangesActivity : Activity
{
    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Branch releases are cut from")]
    public Input<string> BaseBranch { get; set; } = new("main");

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "Tag of the latest release (empty when there is none)")]
    public Output<string> LastTag { get; set; } = default!;

    [Output(Description = "JSON array of {sha, message} for the commits since the last release")]
    public Output<string> CommitsJson { get; set; } = default!;

    [Output(Description = "Number of commits since the last release")]
    public Output<int> CommitCount { get; set; } = default!;

    [Output(Description = "JSON array of release blockers (strings)")]
    public Output<string> BlockersJson { get; set; } = default!;

    [Output(Description = "Why the read failed (Error outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public CollectReleaseChangesActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<CollectReleaseChangesActivity>>();
        var repository = Repository.Get(context);
        var baseBranch = BaseBranch.GetOrDefault(context) ?? "main";
        var tenantId = CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context));
        var api = context.GetRequiredService<TammaApiClient>();

        var response = await api.GetReleaseChangesAsync(
            repository, baseBranch, context.WorkflowExecutionContext.Id, tenantId, context.CancellationToken).ConfigureAwait(false);
        var read = Read(response);
        if (read.Error is not null)
        {
            logger?.LogError("Could not read release changes on {Repository}: {Why}", repository, read.Error);
            LastTag.Set(context, "");
            CommitsJson.Set(context, "[]");
            CommitCount.Set(context, 0);
            BlockersJson.Set(context, "[]");
            Error.Set(context, read.Error);
            await context.CompleteActivityWithOutcomesAsync("Error");
            return;
        }

        LastTag.Set(context, read.LastTag);
        CommitsJson.Set(context, read.CommitsJson);
        CommitCount.Set(context, read.CommitCount);
        BlockersJson.Set(context, read.BlockersJson);
        Error.Set(context, (string?)null);
        await context.CompleteActivityWithOutcomesAsync("Done");
    }

    public sealed record ReadResult(string LastTag, string CommitsJson, int CommitCount, string BlockersJson, string? Error);

    /// <summary>Maps the API answer. No answer or a failed one is an error (fail closed).</summary>
    public static ReadResult Read(Tamma.Activities.LlmCall.Models.GitCallResponse? response)
    {
        if (response is not { Success: true })
            return new ReadResult("", "[]", 0, "[]",
                response?.FailureReason ?? response?.FailureCode ?? "the git mediation endpoint did not answer");

        var commits = (response.Commits ?? Array.Empty<Tamma.Activities.LlmCall.Models.GitCommitSummaryDto>())
            .Select(c => new { sha = c.Sha, message = c.Message })
            .ToList();
        return new ReadResult(
            response.LastReleaseTag ?? "",
            JsonSerializer.Serialize(commits),
            commits.Count,
            JsonSerializer.Serialize(response.ReleaseBlockers ?? Array.Empty<string>()),
            null);
    }
}
