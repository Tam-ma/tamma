using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.Core.Redaction;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Secrets;

/// <summary>
/// The real <see cref="ISecretAccessAuditor"/> (GDPR audit B8): secret reads,
/// writes, reveals, rotations and revocations become events, so there is a
/// trail of who touched which credential.
/// <list type="bullet">
///   <item>Tenant secrets → the tenant's <c>domain_events</c>.</item>
///   <item>Platform secrets → <c>platform_events</c>.</item>
/// </list>
/// The event carries the secret's name, scope, version, outcome, a redacted
/// reason code and the actor — never a value. Built-in alert rule
/// <c>secret-revealed</c> fires on every <see cref="SecretAuditEventTypes.Reveal"/>.
///
/// <para><b>Read throttle.</b> Successful <see cref="SecretAuditEventTypes.Read"/>
/// events are machine reads on hot paths (credential caches, webhook signature
/// checks). One per (secret, actor) per <see cref="ReadWindow"/> is written;
/// the rest are dropped. Every other type, and every failed read, is always
/// written.</para>
///
/// <para>Never throws: the secret operation already happened and an audit
/// outage must not undo it; failures go to the application log.</para>
/// </summary>
public sealed class EventStoreSecretAccessAuditor : ISecretAccessAuditor
{
    public static readonly TimeSpan ReadWindow = TimeSpan.FromMinutes(5);
    private const string MetadataJson = """{"workflowVersion":"1.0.0","eventSource":"system"}""";
    private const int MaxTrackedReads = 10_000;

    private readonly IServiceScopeFactory _scopes;
    private readonly IPlatformEventPublisher _platform;
    private readonly TimeProvider _time;
    private readonly ILogger<EventStoreSecretAccessAuditor> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRead = new(StringComparer.Ordinal);

    public EventStoreSecretAccessAuditor(
        IServiceScopeFactory scopes,
        IPlatformEventPublisher platform,
        TimeProvider time,
        ILogger<EventStoreSecretAccessAuditor> logger)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task EmitAsync(SecretAuditEvent auditEvent, CancellationToken ct = default)
    {
        if (auditEvent is null) return;
        try
        {
            if (IsThrottledRead(auditEvent)) return;

            var reference = auditEvent.Reference;
            var storageKey = Clean(reference.ToStorageKey());
            var actor = auditEvent.ActorUserId == Guid.Empty ? null : (Guid?)auditEvent.ActorUserId;

            var tags = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["secretRef"] = storageKey,
                // The audit projector reads the target from targetId.
                ["targetId"] = storageKey,
                ["secretScope"] = reference.Scope.ToString().ToLowerInvariant(),
            };
            if (actor is Guid a) tags["actorUserId"] = a.ToString("D");
            if (reference.TenantId is Guid t) tags["tenantId"] = t.ToString("D");

            var data = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["secretName"] = Clean(reference.Name),
                ["version"] = auditEvent.VersionNumber,
                ["outcome"] = auditEvent.Outcome == SecretAuditOutcome.Success ? "success" : "failure",
                ["detail"] = Clean(auditEvent.Detail),
                ["occurredAt"] = auditEvent.OccurredAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            };

            // The operation already happened: record it even if the caller's
            // request was cancelled.
            var createdAt = auditEvent.OccurredAt.UtcDateTime;
            if (reference.Scope == SecretScope.Tenant && reference.TenantId is Guid tenantId)
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IEventRepository>().AppendAsync(new DomainEvent
                {
                    // Empty id: the database assigns one (no idempotency pre-check needed).
                    Type = auditEvent.EventType,
                    TenantId = tenantId,
                    Tags = JsonSerializer.Serialize(tags),
                    Metadata = MetadataJson,
                    Data = JsonSerializer.Serialize(data),
                    CreatedAt = createdAt,
                }).ConfigureAwait(false);
            }
            else
            {
                await _platform.AppendAndPublishAsync(new PlatformEvent
                {
                    Id = Guid.NewGuid(),
                    Type = auditEvent.EventType,
                    TenantId = null,
                    UserId = actor,
                    Tags = JsonSerializer.Serialize(tags),
                    Metadata = MetadataJson,
                    Data = JsonSerializer.Serialize(data),
                    CreatedAt = createdAt,
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Secret-access audit write failed for {EventType} on {SecretRef}; the secret operation is not rolled back.",
                auditEvent.EventType, Clean(auditEvent.Reference.ToStorageKey()));
        }
    }

    private bool IsThrottledRead(SecretAuditEvent e)
    {
        if (e.EventType != SecretAuditEventTypes.Read || e.Outcome != SecretAuditOutcome.Success)
            return false;
        var key = e.Reference.ToStorageKey() + "|" + e.ActorUserId.ToString("N");
        var now = _time.GetUtcNow();
        if (_lastRead.TryGetValue(key, out var last) && now - last < ReadWindow)
            return true;
        if (_lastRead.Count >= MaxTrackedReads)
        {
            foreach (var (k, at) in _lastRead)
                if (now - at >= ReadWindow) _lastRead.TryRemove(k, out _);
        }
        _lastRead[key] = now;
        return false;
    }

    private static string? Clean(string? value)
        => string.IsNullOrEmpty(value) ? value : CredentialRedactor.Clean(value);
}
