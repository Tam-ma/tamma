using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;

namespace Tamma.Api.Services.Accounts;

/// <summary>
/// Data export for GDPR access/portability requests (audit B4): one JSON
/// document for an account, one for an organization. Password hashes,
/// tokens and connection strings are never included. Each list is capped
/// at <see cref="MaxRows"/>; a capped list is named in <c>truncated</c>.
/// </summary>
public interface IAccountExportService
{
    Task<JsonObject?> ExportUserAsync(Guid userId, CancellationToken ct = default);
    Task<JsonObject?> ExportTenantAsync(Guid tenantId, CancellationToken ct = default);
}

public sealed class AccountExportService(
    ControlPlaneDbContext db,
    ITenantDbContextFactory tenantDbs,
    TimeProvider time,
    ILogger<AccountExportService> logger,
    Tamma.Data.Crypto.IDataKeyRing? keys = null,
    Tamma.Api.Services.Compliance.ITranscriptStore? transcripts = null) : IAccountExportService
{
    public const int MaxRows = 10_000;

    /// <summary>Opens crypto-shredding seals on loaded audit rows (erased content reads empty).</summary>
    private async Task<List<AuditRecord>> OpenAsync(List<AuditRecord> rows, CancellationToken ct)
    {
        if (keys is null) return rows;
        foreach (var r in rows)
        {
            var open = await Tamma.Data.Crypto.AuditRecordSealer.UnsealAsync(
                r.ActorEmailSnapshot, r.IpAddress, r.UserAgent, r.PayloadJson, keys, ct);
            r.ActorEmailSnapshot = open.ActorEmail;
            r.IpAddress = open.IpAddress;
            r.UserAgent = open.UserAgent;
            r.PayloadJson = open.PayloadJson;
        }
        return rows;
    }

    public async Task<JsonObject?> ExportUserAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return null;

        var truncated = new JsonArray();
        var memberships = await db.TenantMemberships.AsNoTracking()
            .Where(m => m.UserId == userId)
            .Select(m => new { m.TenantId, m.Role, m.JoinedAt, m.Tenant.Name, m.Tenant.Slug })
            .ToListAsync(ct);

        var platformEvents = await db.PlatformEvents.AsNoTracking()
            .Where(e => e.UserId == userId)
            .OrderBy(e => e.SequenceNumber)
            .Take(MaxRows + 1)
            .ToListAsync(ct);

        var idText = userId.ToString("D");
        var audit = await OpenAsync(await db.AuditRecords.AsNoTracking()
            .Where(a => a.ActorUserId == userId || a.UserId == userId || a.TargetId == idText)
            .OrderBy(a => a.OccurredAt)
            .Take(MaxRows + 1)
            .ToListAsync(ct), ct);

        var tenants = new JsonArray();
        foreach (var m in memberships)
        {
            var section = new JsonObject
            {
                ["tenantId"] = m.TenantId,
                ["name"] = m.Name,
                ["slug"] = m.Slug,
                ["role"] = m.Role,
                ["joinedAt"] = m.JoinedAt,
            };
            try
            {
                await using var tdb = await tenantDbs.CreateAsync(m.TenantId, ct);
                var byUser = $"{{\"userId\":\"{idText}\"}}";
                var byActor = $"{{\"actorUserId\":\"{idText}\"}}";
                var events = await tdb.DomainEvents.AsNoTracking()
                    .Where(e => EF.Functions.JsonContains(e.Tags, byUser) || EF.Functions.JsonContains(e.Tags, byActor))
                    .OrderBy(e => e.SequenceNumber)
                    .Take(MaxRows + 1)
                    .ToListAsync(ct);
                var tAudit = await OpenAsync(await tdb.AuditRecords.AsNoTracking()
                    .Where(a => a.ActorUserId == userId || a.UserId == userId || a.TargetId == idText)
                    .OrderBy(a => a.OccurredAt)
                    .Take(MaxRows + 1)
                    .ToListAsync(ct), ct);
                section["events"] = Events(events, $"tenants[{m.TenantId}].events", truncated);
                section["auditRecords"] = Audit(tAudit, $"tenants[{m.TenantId}].auditRecords", truncated, userId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Account export: tenant {TenantId} store unavailable", m.TenantId);
                section["unavailable"] = true;
            }
            tenants.Add(section);
        }

        return new JsonObject
        {
            ["kind"] = "tamma.account-export",
            ["version"] = 1,
            ["exportedAt"] = time.GetUtcNow().UtcDateTime,
            ["user"] = new JsonObject
            {
                ["id"] = user.Id,
                ["email"] = user.Email,
                ["displayName"] = user.DisplayName,
                ["avatarUrl"] = user.AvatarUrl,
                ["gitHubId"] = user.GitHubId,
                ["gitHubLogin"] = user.GitHubLogin,
                ["authMethod"] = user.AuthMethod,
                ["emailVerified"] = user.EmailVerified,
                ["settings"] = WithoutSecrets(ParseJson(user.Settings)),
                ["createdAt"] = user.CreatedAt,
                ["updatedAt"] = user.UpdatedAt,
                ["lastActiveAt"] = user.LastActiveAt,
            },
            ["organizations"] = tenants,
            ["platformEvents"] = Events(platformEvents, "platformEvents", truncated),
            ["auditRecords"] = Audit(audit, "auditRecords", truncated, userId),
            ["truncated"] = truncated,
        };
    }

    public async Task<JsonObject?> ExportTenantAsync(Guid tenantId, CancellationToken ct = default)
    {
        var tenant = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId, ct);
        if (tenant is null) return null;

        var truncated = new JsonArray();
        var members = await db.TenantMemberships.AsNoTracking()
            .Where(m => m.TenantId == tenantId)
            .OrderBy(m => m.JoinedAt)
            .Select(m => new { m.UserId, m.Role, m.JoinedAt, m.User.Email, m.User.DisplayName })
            .ToListAsync(ct);
        var invites = await db.UserInvites.AsNoTracking()
            .Where(i => i.TenantId == tenantId)
            .OrderBy(i => i.CreatedAt)
            .Select(i => new { i.Id, i.Email, i.Role, i.InvitedBy, i.CreatedAt, i.ExpiresAt, i.AcceptedAt })
            .ToListAsync(ct);

        var result = new JsonObject
        {
            ["kind"] = "tamma.organization-export",
            ["version"] = 1,
            ["exportedAt"] = time.GetUtcNow().UtcDateTime,
            ["organization"] = new JsonObject
            {
                ["id"] = tenant.Id,
                ["name"] = tenant.Name,
                ["slug"] = tenant.Slug,
                ["type"] = tenant.Type,
                ["plan"] = tenant.Plan,
                ["ownerId"] = tenant.OwnerId,
                ["settings"] = WithoutSecrets(ParseJson(tenant.Settings)),
                ["createdAt"] = tenant.CreatedAt,
                ["updatedAt"] = tenant.UpdatedAt,
            },
            ["members"] = new JsonArray(members.Select(m => (JsonNode)new JsonObject
            {
                ["userId"] = m.UserId,
                ["email"] = m.Email,
                ["displayName"] = m.DisplayName,
                ["role"] = m.Role,
                ["joinedAt"] = m.JoinedAt,
            }).ToArray()),
            ["invites"] = new JsonArray(invites.Select(i => (JsonNode)new JsonObject
            {
                ["id"] = i.Id,
                ["email"] = i.Email,
                ["role"] = i.Role,
                ["invitedBy"] = i.InvitedBy,
                ["createdAt"] = i.CreatedAt,
                ["expiresAt"] = i.ExpiresAt,
                ["acceptedAt"] = i.AcceptedAt,
            }).ToArray()),
            ["truncated"] = truncated,
        };

        try
        {
            await using var tdb = await tenantDbs.CreateAsync(tenantId, ct);
            var events = await tdb.DomainEvents.AsNoTracking()
                .OrderBy(e => e.SequenceNumber).Take(MaxRows + 1).ToListAsync(ct);
            var audit = await OpenAsync(await tdb.AuditRecords.AsNoTracking()
                .OrderBy(a => a.OccurredAt).Take(MaxRows + 1).ToListAsync(ct), ct);
            result["events"] = Events(events, "events", truncated);
            result["auditRecords"] = Audit(audit, "auditRecords", truncated);
            // Why the Orchestrator decided what it decided: masked when it was saved.
            var decisions = await tdb.ChannelOutbox.AsNoTracking()
                .Where(m => m.TenantId == tenantId && m.DecisionReasoning != null && m.DecisionAppliedAt != null)
                .OrderBy(m => m.Id).Take(MaxRows + 1).ToListAsync(ct);
            result["orchestratorDecisions"] = Capped(decisions, "orchestratorDecisions", truncated, m => new JsonObject
            {
                ["id"] = m.Id,
                ["request"] = m.Kind,
                ["decision"] = m.DecisionKind,
                ["reason"] = m.DecisionReasoning,
                ["decidedAt"] = m.DecisionAppliedAt,
            });
            // #440: kept model prompts/responses, already masked; empty once the tenant key is gone.
            if (transcripts is not null)
                result["llmTranscripts"] = Capped(await transcripts.ExportAsync(tenantId, MaxRows + 1, ct), "llmTranscripts", truncated, t => new JsonObject
                {
                    ["id"] = t.Id,
                    ["correlationId"] = t.CorrelationId,
                    ["role"] = t.Role,
                    ["action"] = t.Action,
                    ["provider"] = t.Provider,
                    ["model"] = t.Model,
                    ["systemPrompt"] = t.SystemPrompt,
                    ["prompt"] = t.Prompt,
                    ["response"] = t.Response,
                    ["createdAt"] = t.CreatedAt,
                    ["expiresAt"] = t.ExpiresAt,
                });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Organization export: tenant {TenantId} store unavailable", tenantId);
            result["unavailable"] = true;
        }
        return result;
    }

    private static JsonArray Events(IReadOnlyList<DomainEvent> rows, string name, JsonArray truncated)
        => Capped(rows, name, truncated, e => new JsonObject
        {
            ["id"] = e.Id,
            ["sequence"] = e.SequenceNumber,
            ["type"] = e.Type,
            ["tags"] = ParseJson(e.Tags),
            ["data"] = ParseJson(e.Data),
            ["createdAt"] = e.CreatedAt,
        });

    private static JsonArray Events(IReadOnlyList<PlatformEvent> rows, string name, JsonArray truncated)
        => Capped(rows, name, truncated, e => new JsonObject
        {
            ["id"] = e.Id,
            ["sequence"] = e.SequenceNumber,
            ["type"] = e.Type,
            ["tenantId"] = e.TenantId,
            ["tags"] = ParseJson(e.Tags),
            ["data"] = ParseJson(e.Data),
            ["createdAt"] = e.CreatedAt,
        });

    /// <summary>
    /// Audit rows. When <paramref name="subject"/> is set (an account export),
    /// rows where someone else acted on the user carry only what happened, not
    /// that person's IP, user agent or payload.
    /// </summary>
    private static JsonArray Audit(IReadOnlyList<AuditRecord> rows, string name, JsonArray truncated, Guid? subject = null)
        => Capped(rows, name, truncated, a =>
        {
            var row = new JsonObject
            {
                ["id"] = a.Id,
                ["actionCode"] = a.ActionCode,
                ["category"] = a.Category,
                ["outcome"] = a.Outcome,
                ["actorUserId"] = a.ActorUserId,
                ["targetType"] = a.TargetType,
                ["targetId"] = a.TargetId,
                ["occurredAt"] = a.OccurredAt,
            };
            if (subject is null || a.ActorUserId == subject)
            {
                row["ipAddress"] = a.IpAddress;
                row["userAgent"] = a.UserAgent;
                row["payload"] = ParseJson(a.PayloadJson);
            }
            return row;
        });

    private static readonly string[] SecretKeyParts = ["key", "token", "secret", "password", "credential"];

    /// <summary>Drops any settings field whose name looks like a secret (API keys etc.).</summary>
    private static JsonNode? WithoutSecrets(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var k in obj.Select(p => p.Key).ToList())
                {
                    if (SecretKeyParts.Any(part => k.Contains(part, StringComparison.OrdinalIgnoreCase))) obj.Remove(k);
                    else WithoutSecrets(obj[k]);
                }
                break;
            case JsonArray arr:
                foreach (var child in arr) WithoutSecrets(child);
                break;
        }
        return node;
    }

    private static JsonArray Capped<T>(IReadOnlyList<T> rows, string name, JsonArray truncated, Func<T, JsonObject> map)
    {
        if (rows.Count > MaxRows) truncated.Add(name);
        return new JsonArray(rows.Take(MaxRows).Select(r => (JsonNode)map(r)).ToArray());
    }

    private static JsonNode? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return JsonValue.Create(json); }
    }
}
