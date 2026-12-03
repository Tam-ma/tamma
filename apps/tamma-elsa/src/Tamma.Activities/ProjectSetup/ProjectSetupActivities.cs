using System.Security.Cryptography;
using System.Text;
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
using Tamma.Activities.LlmCall.Models;
using Tamma.Core.ProjectSetup;

namespace Tamma.Activities.ProjectSetup;

/// <summary>
/// project-setup's first read (through the API): the default branch, the root file names
/// (turned into a suggested convention template here), the choices an existing
/// <c>.tamma/config.json</c> holds, and the runner state.
/// </summary>
[Activity("Tamma.ProjectSetup", "Scan Project", "Read what the repository already has for Tamma setup", Kind = ActivityKind.Task)]
[FlowNode("Done", "Error")]
public class ScanProjectActivity : Activity
{
    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "The repository's default branch")]
    public Output<string> DefaultBranch { get; set; } = default!;

    [Output(Description = "Suggested convention template key (empty when no marker matched)")]
    public Output<string> SuggestedTemplate { get; set; } = default!;

    [Output(Description = "The template key the existing config names (empty when none)")]
    public Output<string> CurrentTemplate { get; set; } = default!;

    [Output(Description = "JSON array of the environments the existing config lists")]
    public Output<string> CurrentEnvironmentsJson { get; set; } = default!;

    [Output(Description = "current | absent | drifted | customized")]
    public Output<string> RunnerState { get; set; } = default!;

    [Output(Description = "Why the read failed (Error outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public ScanProjectActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repository = Repository.Get(context);
        var api = context.GetRequiredService<TammaApiClient>();
        var response = await api.ScanProjectSetupAsync(
            repository, CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context)), context.CancellationToken).ConfigureAwait(false);
        var read = Read(response);

        DefaultBranch.Set(context, read.DefaultBranch);
        SuggestedTemplate.Set(context, read.Suggested);
        CurrentTemplate.Set(context, read.Current);
        CurrentEnvironmentsJson.Set(context, read.CurrentEnvironmentsJson);
        RunnerState.Set(context, read.RunnerState);
        Error.Set(context, read.Error);
        if (read.Error is not null)
            context.GetService<ILogger<ScanProjectActivity>>()?.LogError("Project setup scan of {Repository} failed: {Why}", repository, read.Error);
        await context.CompleteActivityWithOutcomesAsync(read.Error is null ? "Done" : "Error");
    }

    public sealed record ReadResult(string DefaultBranch, string Suggested, string Current, string CurrentEnvironmentsJson, string RunnerState, string? Error);

    /// <summary>Maps the API answer. No answer or a failed one is an error (fail closed).</summary>
    public static ReadResult Read(ProjectScanApiResponse? response)
    {
        if (response is not { Success: true } || string.IsNullOrWhiteSpace(response.DefaultBranch))
            return new ReadResult("", "", "", "[]", "",
                response?.FailureReason ?? response?.FailureCode ?? "the project setup scan did not answer");
        return new ReadResult(
            response.DefaultBranch,
            StackDetector.Suggest(response.RootFiles) ?? "",
            response.CurrentTemplate ?? "",
            JsonSerializer.Serialize(response.CurrentEnvironments ?? []),
            response.RunnerState ?? "",
            null);
    }
}

/// <summary>
/// Opens project-setup's bootstrap pull request through the API (governed:
/// <c>effect:git.project-setup.bootstrap</c>). <c>Unchanged</c> when the default branch
/// already holds the same config and a runner.
/// </summary>
[Activity("Tamma.ProjectSetup", "Open Bootstrap PR", "Open the pull request with .tamma/config.json and the agent runner", Kind = ActivityKind.Task)]
[FlowNode(OutcomeOpened, OutcomeUnchanged, OutcomeError)]
public class OpenBootstrapPrActivity : Activity
{
    public const string OutcomeOpened = "Opened";
    public const string OutcomeUnchanged = "Unchanged";
    public const string OutcomeError = "Error";

    [Input(Description = "Repository in owner/repo format")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Convention template key")]
    public Input<string> TemplateKey { get; set; } = default!;

    [Input(Description = "The edited conventions text")]
    public Input<string> Conventions { get; set; } = default!;

    [Input(Description = "JSON array of environment names")]
    public Input<string> EnvironmentsJson { get; set; } = new("[]");

    [Output(Description = "Pull request number (0 when unchanged)")]
    public Output<int> PrNumber { get; set; } = default!;

    [Output(Description = "Pull request URL")]
    public Output<string?> PrUrl { get; set; } = default!;

    [Output(Description = "Number of files in the pull request")]
    public Output<int> FileCount { get; set; } = default!;

    [Output(Description = "Number of runner files kept because they were edited locally")]
    public Output<int> KeptCount { get; set; } = default!;

    [Output(Description = "Why it failed (Error outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public OpenBootstrapPrActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var repository = Repository.Get(context);
        var api = context.GetRequiredService<TammaApiClient>();
        var environments = ParseEnvironments(EnvironmentsJson.GetOrDefault(context));
        var response = await api.BootstrapProjectSetupAsync(
            repository,
            new ProjectBootstrapApiRequest(TemplateKey.Get(context) ?? "", Conventions.Get(context) ?? "", environments),
            CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context)),
            context.CancellationToken).ConfigureAwait(false);

        var (outcome, error) = Classify(response, api.LastGovernanceDenial is not null);
        PrNumber.Set(context, response?.PullRequestNumber ?? 0);
        PrUrl.Set(context, response?.PullRequestUrl);
        FileCount.Set(context, response?.Files?.Count ?? 0);
        KeptCount.Set(context, response?.KeptFiles?.Count ?? 0);
        Error.Set(context, error);
        if (error is not null)
            context.GetService<ILogger<OpenBootstrapPrActivity>>()?.LogError("Bootstrap PR for {Repository} failed: {Why}", repository, error);
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    /// <summary>The outcome for an API answer. Anything but a clear opened / unchanged is an error.</summary>
    public static (string Outcome, string? Error) Classify(ProjectBootstrapApiResponse? response, bool governanceDenied = false)
    {
        if (governanceDenied) return (OutcomeError, "the action level for effect:git.project-setup.bootstrap does not let Tamma open the pull request");
        if (response is not { Success: true })
            return (OutcomeError, response?.FailureReason ?? response?.FailureCode ?? "the bootstrap endpoint did not answer");
        return response.Outcome switch
        {
            "opened" when response.PullRequestNumber > 0 => (OutcomeOpened, null),
            "unchanged" => (OutcomeUnchanged, null),
            _ => (OutcomeError, $"unexpected bootstrap answer '{response.Outcome}'"),
        };
    }

    public static IReadOnlyList<string> ParseEnvironments(string? json)
    {
        try
        {
            return ProjectEnvironments.Normalize(JsonSerializer.Deserialize<List<string?>>(string.IsNullOrWhiteSpace(json) ? "[]" : json));
        }
        catch (JsonException)
        {
            return ProjectEnvironments.Default;
        }
    }
}

/// <summary>
/// project-setup's "pick conventions" wait. Suspends on a bookmark keyed by tenant +
/// repository + request id (fresh per run and carried in <c>PROJECT.CONVENTIONS.REQUESTED</c>),
/// resumed by <c>POST /elsa/api/adl/project-setup/conventions</c> (forwarded by Tamma.Api's
/// owner/admin-only <c>POST /api/project-setup/conventions</c>).
///
/// <para>No timeout: with no answer the setup stays pending and nothing is written. An answer
/// that is not a valid <c>select</c> or <c>cancel</c> takes <c>Invalid</c>.</para>
/// </summary>
[Activity("Tamma.ProjectSetup", "Wait For Project Conventions",
    "Suspend project setup until a person picks the conventions", Kind = ActivityKind.Task)]
[FlowNode(OutcomeSelected, OutcomeCancelled, OutcomeInvalid)]
public class WaitForProjectConventionsActivity : Activity
{
    public const string OutcomeSelected = "Selected";
    public const string OutcomeCancelled = "Cancelled";
    public const string OutcomeInvalid = "Invalid";

    [Input(Description = "Repository in owner/repo format")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Tenant id (folded into the bookmark name)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "This request's id (in PROJECT.CONVENTIONS.REQUESTED)")]
    public Input<string?> RequestId { get; set; } = new((string?)null);

    [Output(Description = "The picked template key")]
    public Output<string?> TemplateKey { get; set; } = default!;

    [Output(Description = "The edited conventions text")]
    public Output<string?> Conventions { get; set; } = default!;

    [Output(Description = "JSON array of environment names")]
    public Output<string?> EnvironmentsJson { get; set; } = default!;

    [Output(Description = "Who answered (derived server-side by Tamma.Api)")]
    public Output<string?> Approver { get; set; } = default!;

    [JsonConstructor]
    public WaitForProjectConventionsActivity() { }

    /// <summary>The bookmark name both sides compute.</summary>
    public static string BookmarkName(string? tenantId, string? repository, string? requestId)
    {
        var tenant = WaitForMergeApprovalActivity.NormalizeSegment(tenantId);
        var repo = WaitForMergeApprovalActivity.NormalizeSegment(repository);
        var exact = (repository ?? "").Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exact)), 0, 8).ToLowerInvariant();
        var id = WaitForMergeApprovalActivity.NormalizeSegment(requestId);
        return $"project-conventions-{tenant}-{repo}-{hash}-{id}";
    }

    /// <summary>Map an answer to an outcome and the values to keep. A select must carry a
    /// template, text and a usable environment list; anything else is <c>Invalid</c>.</summary>
    public static (string Outcome, string TemplateKey, string Conventions, IReadOnlyList<string> Environments) Normalize(
        string? decision, string? templateKey, string? conventions, IEnumerable<string?>? environments)
    {
        var d = (decision ?? "").Trim().ToLowerInvariant();
        if (d == "cancel") return (OutcomeCancelled, "", "", []);
        var envs = ProjectEnvironments.Normalize(environments);
        if (d != "select" || ProjectSetupWork.AnswerValid(templateKey, conventions, envs) is not null)
            return (OutcomeInvalid, "", "", []);
        return (OutcomeSelected, templateKey!.Trim(), conventions!.Trim(), envs);
    }

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var name = BookmarkName(TenantId.GetOrDefault(context), Repository.GetOrDefault(context), RequestId.GetOrDefault(context));
        context.GetService<ILogger<WaitForProjectConventionsActivity>>()?.LogInformation(
            "Waiting for a person to pick the project conventions ({Bookmark})", name);
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = name,
            Callback = OnAnswerAsync,
            AutoBurn = true,
            IncludeActivityInstanceId = false,
        });
        return ValueTask.CompletedTask;
    }

    private async ValueTask OnAnswerAsync(ActivityExecutionContext context)
    {
        var input = context.WorkflowInput;
        string? Get(string key) => input.TryGetValue(key, out var v) ? v?.ToString() : null;
        IEnumerable<string?>? envs = input.TryGetValue("environments", out var e) ? ReadList(e) : null;

        var (outcome, key, text, environments) = Normalize(Get("decision"), Get("templateKey"), Get("conventions"), envs);
        TemplateKey.Set(context, key);
        Conventions.Set(context, text);
        EnvironmentsJson.Set(context, JsonSerializer.Serialize(environments));
        Approver.Set(context, Get("approver"));
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    /// <summary>The environments as they arrive in workflow input (a list, a JSON element or a JSON string).</summary>
    public static IEnumerable<string?>? ReadList(object? value) => value switch
    {
        null => null,
        IEnumerable<string?> list => list,
        JsonElement { ValueKind: JsonValueKind.Array } el => el.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : null).ToList(),
        string s => s.TrimStart().StartsWith('[') ? TryParse(s) : null,
        System.Collections.IEnumerable items => items.Cast<object?>().Select(x => x?.ToString()).ToList(),
        _ => null,
    };

    private static List<string?>? TryParse(string json)
    {
        try { return JsonSerializer.Deserialize<List<string?>>(json); }
        catch (JsonException) { return null; }
    }
}
