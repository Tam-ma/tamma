using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Services.RunnerChannel;

namespace Tamma.Api.Endpoints;

/// <summary>
/// The runner channel's two routes. Both are anonymous at the app-auth layer: the session route
/// is gated by the job's GitHub OIDC token, the socket by the single-use ticket it returns (or
/// the run token the socket hands back for reconnecting).
/// </summary>
public static class RunnerChannelEndpoints
{
    public sealed record OpenSessionRequest(string? TenantId, string? SessionId, string? IdToken);

    /// <summary><c>POST /api/runner/channel/session</c> — trade the job's OIDC token for a single-use ticket.</summary>
    public static async Task<IResult> OpenSession(
        [FromBody] OpenSessionRequest body,
        [FromServices] RunnerChannelSessionService sessions,
        CancellationToken ct)
    {
        var result = await sessions.OpenAsync(body.TenantId, body.SessionId, body.IdToken, ct).ConfigureAwait(false);
        return result switch
        {
            RunnerSessionResult.Opened opened => Results.Ok(new
            {
                ticket = opened.Ticket,
                expiresAt = opened.ExpiresAt,
                runId = opened.Session.RunId,
                socketPath = "/api/runner/channel",
            }),
            RunnerSessionResult.Refused refused => Results.Json(
                new { error = refused.Code, detail = refused.Detail }, statusCode: refused.Status),
            _ => Results.StatusCode(500),
        };
    }

    /// <summary><c>GET /api/runner/channel</c> — the socket; the first message authenticates it.</summary>
    public static async Task Connect(
        HttpContext context, [FromServices] RunnerChannelOptions options, [FromServices] RunnerChannelSocketHost host)
    {
        if (!options.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        await host.RunAsync(socket, context.RequestAborted).ConfigureAwait(false);
    }
}
