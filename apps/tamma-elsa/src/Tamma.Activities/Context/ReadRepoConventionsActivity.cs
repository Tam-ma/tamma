using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.Context;

/// <summary>
/// Reads the repository's coding conventions from the engine callback API.
/// Calls GET {callbackUrl}/api/engine/repo-config?repo={repository}
/// and extracts the "conventions" field.
///
/// If no conventions are configured, returns an empty string — the
/// LlmCallWorkflow already handles empty conventions gracefully.
/// </summary>
[Activity(
    "Tamma.Context",
    "Read Repo Conventions",
    "Fetch project coding conventions from repo config for LLM prompt injection",
    Kind = ActivityKind.Task
)]
public class ReadRepoConventionsActivity : TammaAsyncActivity
{
    public override string? EventType => "CONTEXT.CONVENTIONS.READ";

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IConfiguration? _configuration;

    [Input(Description = "Repository (owner/repo)")]
    public Input<string> Repository { get; set; } = default!;

    [Input(Description = "Tenant id (GUID string); sent as X-Tenant-Id so the API reads the tenant's repo")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "Coding conventions string for LLM prompt injection")]
    public Output<string> Conventions { get; set; } = default!;

    [Output(Description = "The repo's .tamma/config.json `release` object as JSON (empty when the repo does not use the release flow)")]
    public Output<string> ReleaseConfigJson { get; set; } = default!;

    [Output(Description = "The repo's .tamma/config.json `observability` object as JSON (empty when production logging is not recorded as set up)")]
    public Output<string> ObservabilityConfigJson { get; set; } = default!;

    [JsonConstructor]
    public ReadRepoConventionsActivity() { }

    public ReadRepoConventionsActivity(
        ILogger<ReadRepoConventionsActivity> logger,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration)
    {
        Logger = logger;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    protected override async Task RunAsync(ActivityExecutionContext context)
    {
        var repo = Repository.Get(context);
        var conventions = "";
        var releaseConfig = "";
        var observabilityConfig = "";

        // 2026-08-13 (engine-driven E2E): store-rehydrated activities are built
        // by the [JsonConstructor] with NULL ctor-injected members — resolve
        // from the execution context (ctor-or-GetService idiom).
        var configuration = _configuration ?? context.GetService<IConfiguration>();
        var httpClientFactory = _httpClientFactory ?? context.GetService<IHttpClientFactory>();

        // The route needs a credential (WorkflowsView): send the engine token and the tenant,
        // the same ones TammaApiClient sends. Without them the read answered 401 and every
        // repo looked like it had no config.
        var callbackUrl = configuration?["Engine:CallbackUrl"]
                          ?? configuration?["Tamma:ApiUrl"]
                          ?? Environment.GetEnvironmentVariable("TAMMA_API_URL");
        var token = configuration?["Tamma:ApiToken"] ?? Environment.GetEnvironmentVariable("TAMMA_API_TOKEN");
        var tenantId = TenantId.GetOrDefault(context);

        if (string.IsNullOrEmpty(callbackUrl) || httpClientFactory == null)
        {
            Logger?.LogWarning(
                "No Engine:CallbackUrl configured — cannot read repo conventions for {Repo}",
                repo);
            Conventions.Set(context, conventions);
            ReleaseConfigJson.Set(context, releaseConfig);
            ObservabilityConfigJson.Set(context, observabilityConfig);
            return;
        }

        try
        {
            var httpClient = httpClientFactory.CreateClient();
            var url = $"{callbackUrl.TrimEnd('/')}/api/engine/repo-config?repo={Uri.EscapeDataString(repo)}";

            Logger?.LogInformation("Fetching repo config from {Url}", url);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            if (!string.IsNullOrWhiteSpace(tenantId))
                request.Headers.TryAddWithoutValidation("X-Tenant-Id", tenantId);
            using var response = await httpClient.SendAsync(request, context.CancellationToken);

            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.TryGetProperty("conventions", out var conventionsElement)
                    && conventionsElement.ValueKind == JsonValueKind.String)
                {
                    conventions = conventionsElement.GetString() ?? "";
                }

                if (doc.RootElement.TryGetProperty("release", out var releaseElement)
                    && releaseElement.ValueKind == JsonValueKind.Object)
                {
                    releaseConfig = releaseElement.GetRawText();
                }

                if (doc.RootElement.TryGetProperty("observability", out var observabilityElement)
                    && observabilityElement.ValueKind == JsonValueKind.Object)
                {
                    observabilityConfig = observabilityElement.GetRawText();
                }
            }
            else
            {
                Logger?.LogWarning(
                    "Failed to fetch repo config for {Repo}: HTTP {Status}",
                    repo, (int)response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            Logger?.LogError(ex, "Error fetching repo conventions for {Repo}", repo);
            // Return empty conventions rather than failing the workflow
        }

        Conventions.Set(context, conventions);
        ReleaseConfigJson.Set(context, releaseConfig);
        ObservabilityConfigJson.Set(context, observabilityConfig);

        Logger?.LogInformation(
            "Repo conventions for {Repo}: {Length} chars",
            repo, conventions.Length);
    }

    public override Dictionary<string, object?> BuildEndData(ActivityExecutionContext context) => new()
    {
        ["conventionsLength"] = (this.GetOutput<string>(context, nameof(Conventions)) ?? "").Length,
    };
}
