using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Services.Git;
using Tamma.Api.Services.ProjectSetup;
using Tamma.Core.ProjectSetup;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// The <c>project-setup</c> flow's routes.
/// <list type="bullet">
///   <item><c>POST /api/project-setup/start</c> — a tenant owner/admin starts setup for one of
///     the tenant's repositories (the dashboard's "add project").</item>
///   <item><c>POST /api/project-setup/conventions</c> — a tenant owner/admin answers the
///     "pick conventions" wait: template key, edited text and environments, or cancel.</item>
///   <item><c>GET /api/v1/git/{owner}/{repo}/project-setup/scan</c> — engine only: what the
///     repository already has.</item>
///   <item><c>POST /api/v1/git/{owner}/{repo}/project-setup/bootstrap</c> — engine only: open
///     the bootstrap pull request.</item>
/// </list>
/// The tenant always comes from the caller, never from the body. The person routes forward to
/// the engine's internal routes (<c>/elsa/api/adl/project-setup/*</c>), which the public proxy
/// does not expose.
/// </summary>
public static class ProjectSetupEndpoints
{
    internal const string ElsaClientName = Services.Ci.CiCompletionPollerService.ElsaClientName;
    internal const string StartPath = "/elsa/api/adl/project-setup/start";
    internal const string ConventionsPath = "/elsa/api/adl/project-setup/conventions";

    public sealed record StartRequest(string? Repository);

    /// <summary>A person's answer. <c>Decision</c> is <c>select</c> (default) or <c>cancel</c>.</summary>
    public sealed record ConventionsRequest(
        string? Repository,
        string? RequestId,
        string? Decision,
        string? TemplateKey,
        string? Conventions,
        IReadOnlyList<string>? Environments);

    public static async Task<IResult> Start(
        [FromBody] StartRequest request,
        [FromServices] ITenantContext tenantContext,
        [FromServices] IGitRepoAuthorizer authorizer,
        [FromServices] IHttpClientFactory httpClientFactory,
        CancellationToken ct)
    {
        if (tenantContext.TenantId is not { } tenantId)
            return Results.BadRequest(new { error = "a tenant is required" });
        var repository = request.Repository?.Trim() ?? "";
        if (ProjectSetupWork.InputsValid(repository, tenantId.ToString()) is { } invalid)
            return Results.BadRequest(new { error = invalid });
        // Only a repository this tenant can reach starts a run.
        var authz = await authorizer.AuthorizeAsync(tenantId, repository, ct).ConfigureAwait(false);
        if (!authz.Allowed)
            return Results.Json(new { error = authz.Reason ?? "repository not authorized for this tenant" },
                statusCode: StatusCodes.Status403Forbidden);

        var engine = httpClientFactory.CreateClient(ElsaClientName);
        using var response = await engine.PostAsJsonAsync(StartPath, new
        {
            tenantId = tenantId.ToString(),
            repository,
        }, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
    }

    public static async Task<IResult> AnswerConventions(
        [FromBody] ConventionsRequest request,
        [FromServices] ITenantContext tenantContext,
        [FromServices] IHttpClientFactory httpClientFactory,
        ClaimsPrincipal principal,
        CancellationToken ct)
    {
        if (tenantContext.TenantId is not { } tenantId)
            return Results.BadRequest(new { error = "a tenant is required" });
        var repository = request.Repository?.Trim() ?? "";
        if (ProjectSetupWork.InputsValid(repository, tenantId.ToString()) is { } invalid)
            return Results.BadRequest(new { error = invalid });
        if (string.IsNullOrWhiteSpace(request.RequestId))
            return Results.BadRequest(new { error = "requestId (from PROJECT.CONVENTIONS.REQUESTED) is required" });

        var decision = string.IsNullOrWhiteSpace(request.Decision) ? "select" : request.Decision.Trim().ToLowerInvariant();
        if (decision is not ("select" or "cancel"))
            return Results.BadRequest(new { error = "decision must be select or cancel" });

        var environments = ProjectEnvironments.Normalize(request.Environments);
        if (decision == "select"
            && ProjectSetupWork.AnswerValid(request.TemplateKey, request.Conventions, environments) is { } bad)
            return Results.BadRequest(new { error = bad });

        var engine = httpClientFactory.CreateClient(ElsaClientName);
        using var response = await engine.PostAsJsonAsync(ConventionsPath, new
        {
            tenantId = tenantId.ToString(),
            repository,
            requestId = request.RequestId.Trim(),
            decision,
            templateKey = request.TemplateKey?.Trim() ?? "",
            conventions = request.Conventions ?? "",
            environments,
            approver = AdlEndpoints.ResolveApprover(principal),
        }, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
    }

    public static async Task<IResult> Scan(
        string owner, string repo, ITenantContext tenantContext, IProjectSetupService setup, CancellationToken ct)
    {
        var result = await setup.ScanAsync(tenantContext.TenantId, $"{owner}/{repo}", ct).ConfigureAwait(false);
        return result.Success ? Results.Ok(result) : Results.Json(result, statusCode: StatusFor(result.FailureCode));
    }

    public static async Task<IResult> Bootstrap(
        string owner, string repo, ProjectBootstrapRequest body,
        ITenantContext tenantContext, IProjectSetupService setup, CancellationToken ct)
    {
        var result = await setup.BootstrapAsync(tenantContext.TenantId, $"{owner}/{repo}", body, ct).ConfigureAwait(false);
        return result.Success ? Results.Ok(result) : Results.Json(result, statusCode: StatusFor(result.FailureCode));
    }

    /// <summary>Failure code → HTTP status.</summary>
    internal static int StatusFor(string? failureCode) => failureCode switch
    {
        ProjectSetupFailureCodes.RepoNotAuthorized => StatusCodes.Status403Forbidden,
        ProjectSetupFailureCodes.SetupBranchExists => StatusCodes.Status409Conflict,
        ProjectSetupFailureCodes.InvalidRepo or ProjectSetupFailureCodes.InvalidRequest => StatusCodes.Status400BadRequest,
        ProjectSetupFailureCodes.InvalidConfig or ProjectSetupFailureCodes.PlatformUnsupported => StatusCodes.Status422UnprocessableEntity,
        ProjectSetupFailureCodes.PlatformNotConfigured => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status502BadGateway,
    };
}
