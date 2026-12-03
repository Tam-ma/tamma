using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Tamma.Data;
using Tamma.Core.Release;

namespace Tamma.Api.Endpoints;

/// <summary>
/// <c>POST /api/releases/start</c>: a tenant member with workflow-manage rights starts the
/// <c>release</c> workflow for one of the tenant's repositories. The tenant comes from the
/// caller, never from the body. The API forwards to the engine's internal start route
/// (<c>/elsa/api/adl/release/start</c>), which the public proxy does not expose.
/// </summary>
public static class ReleaseEndpoints
{
    internal const string ElsaClientName = Services.Ci.CiCompletionPollerService.ElsaClientName;
    internal const string StartPath = "/elsa/api/adl/release/start";

    public sealed record StartReleaseRequest(string? Repository, string? BaseBranch, string? ForceBump);

    public static async Task<IResult> Start(
        [FromBody] StartReleaseRequest request,
        [FromServices] ITenantContext tenantContext,
        [FromServices] IHttpClientFactory httpClientFactory,
        CancellationToken ct)
    {
        if (tenantContext.TenantId is not { } tenantId)
            return Results.BadRequest(new { error = "a tenant is required" });
        var repository = request.Repository?.Trim() ?? "";
        if (repository.Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
            return Results.BadRequest(new { error = "repository is required (owner/repo)" });
        if (!string.IsNullOrWhiteSpace(request.ForceBump) && ReleasePlan.NormalizeBump(request.ForceBump) is null)
            return Results.BadRequest(new { error = "forceBump must be major, minor or patch" });

        var engine = httpClientFactory.CreateClient(ElsaClientName);
        using var response = await engine.PostAsJsonAsync(StartPath, new
        {
            tenantId = tenantId.ToString(),
            repository,
            baseBranch = request.BaseBranch ?? "",
            forceBump = request.ForceBump ?? "",
        }, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
    }
}
