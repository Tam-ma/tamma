using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Services.AgentDispatch;

namespace Tamma.Api.Endpoints.Admin;

public static class AgentRunWaitReconciliationEndpoints
{
    public static async Task<IResult> GetReport(
        [FromServices] IAgentRunWaitReconciliationService reconciliation,
        CancellationToken ct)
    {
        var report = await reconciliation.BuildReportAsync(ct);
        return Results.Ok(report);
    }
}
