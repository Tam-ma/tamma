using System.Text.Json;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// Appends the channel's DCB events. Each append takes its own scope: a socket lives far longer
/// than a request. A session's events go to its tenant's stream, tagged with the session, the
/// run and the repository; a refused session request goes to platform scope, so a caller nobody
/// trusts yet cannot write into a tenant's stream by naming it. An append that fails is logged
/// and does not break the channel; it returns false, so the host can tell that records are not
/// being saved. No event carries a token.
/// </summary>
public sealed class RunnerChannelEvents(IServiceScopeFactory scopes, ILogger<RunnerChannelEvents> logger)
{
    public Task<bool> SessionAsync(string type, RunnerChannelSession session, object data, string? messageType = null)
        => AppendAsync(type, session.TenantId, new Dictionary<string, string?>
        {
            ["tenantId"] = session.TenantId.ToString(),
            ["sessionId"] = session.SessionId,
            ["runId"] = session.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["repository"] = session.Repository,
            ["messageType"] = messageType,
        }, data);

    public Task<bool> RefusedAsync(string? claimedTenant, string? sessionId, string code)
        => AppendAsync(RunnerChannelEventTypes.SessionRefused, tenantId: null, new Dictionary<string, string?>
        {
            ["claimedTenantId"] = Clip(claimedTenant),
            ["sessionId"] = Clip(sessionId),
            ["code"] = code,
        }, new { code });

    private async Task<bool> AppendAsync(string type, Guid? tenantId, Dictionary<string, string?> tags, object data)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var events = scope.ServiceProvider.GetRequiredService<IEventRepository>();
            await events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = type,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(tags.Where(t => t.Value is not null).ToDictionary(t => t.Key, t => t.Value)),
                Metadata = JsonSerializer.Serialize(new { workflowVersion = "1.0.0", eventSource = "system" }),
                Data = JsonSerializer.Serialize(data),
            }).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Runner channel event {Type} could not be recorded (tenant {TenantId}).", type, tenantId);
            return false;
        }
    }

    private static string? Clip(string? value) => value is null ? null : value.Length <= 64 ? value : value[..64];
}
