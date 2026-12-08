using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;
using Tamma.Core.Tracking;

namespace Tamma.Activities.ADL;

/// <summary>Reads one platform issue through the engine callback
/// (<c>GET /api/engine/issues/{n}?repo=</c>). A seam so the load step is testable without HTTP.</summary>
public interface IIssueReadClient
{
    Task<IssueReadResult> GetIssueAsync(string repository, int issueNumber, CancellationToken ct = default);
}

/// <summary>Result of one issue read. <see cref="NotFound"/> means the platform answered 404
/// (no such issue on the repo, or the number is a pull request). Never throws.</summary>
public sealed record IssueReadResult(WorkItem? Issue, bool NotFound, string? Error, bool Closed = false)
{
    public static IssueReadResult Ok(WorkItem issue, bool closed = false) => new(issue, false, null, closed);
    public static IssueReadResult Missing() => new(null, true, null);
    public static IssueReadResult Fail(string error) => new(null, false, error);
}

/// <summary>Default <see cref="IIssueReadClient"/> over the engine callback endpoint.</summary>
public sealed class HttpIssueReadClient : IIssueReadClient
{
    private static readonly JsonSerializerOptions s_json = new() { PropertyNameCaseInsensitive = true };
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    public HttpIssueReadClient(HttpClient http, string callbackUrl)
    {
        _http = http;
        _baseUrl = callbackUrl.TrimEnd('/');
    }

    public async Task<IssueReadResult> GetIssueAsync(string repository, int issueNumber, CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync(
                $"{_baseUrl}/api/engine/issues/{issueNumber}?repo={Uri.EscapeDataString(repository)}", ct)
                .ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            // Only the endpoint's own answer means "no such issue"; any other 404 (wrong
            // base URL, unknown tenant, route not deployed) is a read failure.
            if (response.StatusCode == HttpStatusCode.NotFound && IsIssueNotFound(json))
                return IssueReadResult.Missing();
            if (!response.IsSuccessStatusCode)
                return IssueReadResult.Fail($"issue read failed with HTTP {(int)response.StatusCode}");
            var issue = JsonSerializer.Deserialize<WorkItem>(json, s_json);
            if (issue is null) return IssueReadResult.Fail("issue read returned an empty body");
            using var doc = JsonDocument.Parse(json);
            var closed = doc.RootElement.TryGetProperty("state", out var state)
                && state.ValueKind == JsonValueKind.String
                && string.Equals(state.GetString(), "closed", StringComparison.OrdinalIgnoreCase);
            return IssueReadResult.Ok(issue, closed);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return IssueReadResult.Fail($"issue read failed: {ex.GetType().Name}");
        }
    }

    private static bool IsIssueNotFound(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var e)
                && e.ValueKind == JsonValueKind.String
                && e.GetString() == "issue_not_found";
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// Makes sure the single-issue cycle has the issue's text before it validates. The ADL
/// orchestrator passes the work item (title, body, labels) it selected, and that is used as
/// is — no read. A run started with only a repository and an issue number (the onboarding
/// first run, a manual start) has no work item: this step reads the issue through the
/// tenant's Git platform and builds the work item from it.
///
/// Outcomes:
///   - Ready: <see cref="WorkItemJson"/> holds the work item to validate
///   - Failed: the issue could not be read (missing, closed, a pull request, platform error);
///     <see cref="ErrorMessage"/> says why. The cycle does not comment on the issue then.
/// </summary>
[Activity(
    "Tamma.ADL",
    "Load Work Item",
    "Use the given work item, or read the issue by number when only a number was given",
    Kind = ActivityKind.Task
)]
[FlowNode("Ready", "Failed")]
public class LoadWorkItemActivity : TammaOutcomeActivity
{
    public override string? EventType => "CYCLE.WORKITEM.LOAD";

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IConfiguration? _configuration;

    [Input(Description = "Work item JSON from the ADL orchestrator (empty when started with only a number)")]
    public Input<string> WorkItemJson { get; set; } = new("");

    [Input(Description = "Repository (owner/repo)")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Issue number")]
    public Input<int> IssueNumber { get; set; } = new(0);

    [Input(Description = "Tenant id for the engine callback")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "The work item JSON to validate")]
    public Output<string> LoadedWorkItemJson { get; set; } = default!;

    [Output(Description = "Why the issue could not be read")]
    public Output<string?> ErrorMessage { get; set; } = default!;

    [Output(Description = "True when the issue was read from the platform")]
    public Output<bool> Fetched { get; set; } = default!;

    [JsonConstructor]
    public LoadWorkItemActivity() { }

    public LoadWorkItemActivity(
        ILogger<LoadWorkItemActivity> logger,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration)
    {
        Logger = logger;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        var json = WorkItemJson.GetOrDefault(context) ?? string.Empty;
        var repo = Repository.GetOrDefault(context) ?? string.Empty;
        var number = IssueNumber.GetOrDefault(context);

        IIssueReadClient? client = context.GetService<IIssueReadClient>();
        if (client is null && NeedsFetch(json, number))
        {
            var configuration = _configuration ?? context.GetService<IConfiguration>();
            var factory = _httpClientFactory ?? context.GetService<IHttpClientFactory>();
            // Same lookup as ReadRepoConventionsActivity, the step before this one.
            var callbackUrl = configuration?["Engine:CallbackUrl"]
                ?? configuration?["Tamma:ApiUrl"]
                ?? Environment.GetEnvironmentVariable("TAMMA_API_URL");
            if (!string.IsNullOrWhiteSpace(callbackUrl) && factory is not null)
            {
                var http = factory.CreateClient("tamma-engine");
                if (CreateBranchActivity.NormalizeTenant(TenantId.GetOrDefault(context)) is { } tenant)
                    http.DefaultRequestHeaders.Add("X-Tenant-Id", tenant);
                client = new HttpIssueReadClient(http, callbackUrl);
            }
        }

        var result = await LoadCoreAsync(json, repo, number, client, context.CancellationToken);
        LoadedWorkItemJson.Set(context, result.WorkItemJson ?? json);
        ErrorMessage.Set(context, result.Error);
        Fetched.Set(context, result.Fetched);

        if (result.Error is not null)
        {
            Logger?.LogWarning("Could not load issue #{Number} in {Repo}: {Error}", number, repo, result.Error);
            await context.CompleteActivityWithOutcomesAsync("Failed");
            return;
        }
        await context.CompleteActivityWithOutcomesAsync("Ready");
    }

    /// <summary>True when no work item was given but an issue number was.</summary>
    public static bool NeedsFetch(string? workItemJson, int issueNumber) =>
        string.IsNullOrWhiteSpace(workItemJson) && issueNumber > 0;

    /// <summary>The load decision, without Elsa. A given work item passes through untouched
    /// (no read); a missing one with a number is read through <paramref name="client"/>.</summary>
    public static async Task<LoadWorkItemResult> LoadCoreAsync(
        string? workItemJson, string repository, int issueNumber, IIssueReadClient? client, CancellationToken ct)
    {
        if (!NeedsFetch(workItemJson, issueNumber))
            // Given work item (ADL path), or nothing to read: validation decides.
            return new LoadWorkItemResult(workItemJson ?? string.Empty, Fetched: false, Error: null);

        if (client is null)
            return new LoadWorkItemResult(null, false,
                $"Issue #{issueNumber} was given without its text, and the engine callback (Engine:CallbackUrl or Tamma:ApiUrl) is not configured to read it.");

        var read = await client.GetIssueAsync(repository, issueNumber, ct).ConfigureAwait(false);
        if (read.NotFound)
            return new LoadWorkItemResult(null, false, $"Issue #{issueNumber} was not found in {repository}.");
        if (read.Issue is null)
            return new LoadWorkItemResult(null, false,
                $"Could not read issue #{issueNumber} in {repository}: {read.Error ?? "unknown error"}.");

        var issue = read.Issue;
        if (read.Closed)
            return new LoadWorkItemResult(null, false, $"Issue #{issueNumber} in {repository} is closed.");

        issue.Number = issueNumber;
        issue.Type = "issue";
        issue.Source = WorkIntakeSourceKind.PlatformIssue;
        issue.Key = PlatformIssueIntakeSource.FormatPlatformKey(repository, issueNumber);
        issue.Priority = SelectWorkItemActivity.ResolvePriority(issue.Labels);
        return new LoadWorkItemResult(JsonSerializer.Serialize(issue), Fetched: true, Error: null);
    }

    public override Dictionary<string, object?> BuildEndData(ActivityExecutionContext context) => new()
    {
        ["fetched"] = this.GetOutput<bool>(context, nameof(Fetched)),
        ["errorMessage"] = this.GetOutput<string?>(context, nameof(ErrorMessage)),
    };
}

/// <summary>Outcome of <see cref="LoadWorkItemActivity.LoadCoreAsync"/>. <see cref="Error"/>
/// non-null means the cycle cannot start.</summary>
public sealed record LoadWorkItemResult(string? WorkItemJson, bool Fetched, string? Error);
