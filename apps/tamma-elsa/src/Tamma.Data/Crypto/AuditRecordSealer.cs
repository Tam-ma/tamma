using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Data.Entities;

namespace Tamma.Data.Crypto;

/// <summary>The personal fields of an audit row, as a reader sees them.</summary>
public sealed record AuditPersonalFields(string? ActorEmail, string? IpAddress, string? UserAgent, string PayloadJson);

/// <summary>
/// Crypto-shredding for <c>audit_records</c>. Before a row is hashed into the chain, its
/// personal fields (actor email, IP, user agent) are encrypted with the <b>actor's</b> data key
/// (the tenant's key when there is no actor) and its payload is encrypted with the <b>actor's</b> key and
/// that envelope again with the <b>tenant's</b> key, so destroying either key erases it. If the
/// actor is already erased when the row is written, personal fields are stripped from the
/// payload instead (<see cref="EventPiiScrubber"/>) and the rest stays readable. Both envelopes go into <c>PayloadJson</c> as
/// <c>{"tde1":{"personal":…,"payload":…}}</c> and the plaintext columns are left null, so no
/// column grows. The chain hashes the stored (encrypted) values, so destroying a key never
/// breaks verification: the row stays, only its content becomes unreadable.
/// </summary>
public static class AuditRecordSealer
{
    public const string Marker = "tde1";

    public static async Task SealAsync(AuditRecord record, IDataKeyRing keys, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (IsSealed(record.PayloadJson)) return;

        var tenant = record.TenantId is Guid t ? DataKeyScope.Tenant(t) : (DataKeyScope?)null;
        var actor = record.ActorUserId is Guid u ? DataKeyScope.User(u) : (DataKeyScope?)null;

        var sealedNode = new JsonObject();

        var hasPersonal = record.ActorEmailSnapshot is not null || record.IpAddress is not null || record.UserAgent is not null;
        if (hasPersonal && (actor ?? tenant) is DataKeyScope personalScope)
        {
            var key = await keys.GetOrCreateAsync(personalScope, ct).ConfigureAwait(false);
            // A destroyed key means the person (or tenant) is erased: keep nothing about them.
            if (key is not null)
            {
                var personal = JsonSerializer.Serialize(new Dictionary<string, string?>
                {
                    ["e"] = record.ActorEmailSnapshot, ["i"] = record.IpAddress, ["a"] = record.UserAgent,
                });
                sealedNode["personal"] = FieldCipher.Encrypt(personal, key, personalScope);
            }
            record.ActorEmailSnapshot = null;
            record.IpAddress = null;
            record.UserAgent = null;
        }

        // Inner layer: the actor's key. An erased actor's personal fields are dropped instead.
        string payload = record.PayloadJson;
        if (actor is DataKeyScope actorScope)
        {
            var actorKey = await keys.GetOrCreateAsync(actorScope, ct).ConfigureAwait(false);
            payload = actorKey is null
                ? EventPiiScrubber.Scrub(payload) ?? payload
                : FieldCipher.Encrypt(payload, actorKey, actorScope);
        }

        // Outer layer: the tenant's key.
        if (tenant is DataKeyScope tenantScope)
        {
            var tenantKey = await keys.GetOrCreateAsync(tenantScope, ct).ConfigureAwait(false);
            sealedNode["payload"] = tenantKey is null ? null : FieldCipher.Encrypt(payload, tenantKey, tenantScope);
        }
        else if (FieldCipher.IsEnvelope(payload)) sealedNode["payload"] = payload;
        else if (sealedNode.Count > 0 || actor is not null) sealedNode["plain"] = payload;
        else return;

        record.PayloadJson = new JsonObject { [Marker] = sealedNode }.ToJsonString();
    }

    public static bool IsSealed(string? payloadJson)
        => payloadJson is not null && payloadJson.StartsWith("{\"" + Marker + "\":", StringComparison.Ordinal);

    /// <summary>
    /// The readable fields of a stored row. Unsealed rows come back unchanged. Content whose
    /// key was destroyed comes back null (personal fields) or <c>{"erased":true}</c> (payload).
    /// </summary>
    public static async Task<AuditPersonalFields> UnsealAsync(
        string? actorEmail, string? ipAddress, string? userAgent, string payloadJson,
        IDataKeyRing keys, CancellationToken ct = default)
    {
        if (!IsSealed(payloadJson))
            return new AuditPersonalFields(actorEmail, ipAddress, userAgent, payloadJson);

        JsonObject? node;
        try { node = JsonNode.Parse(payloadJson)?[Marker] as JsonObject; }
        catch (JsonException) { node = null; }
        if (node is null) return new AuditPersonalFields(actorEmail, ipAddress, userAgent, payloadJson);

        string? email = actorEmail, ip = ipAddress, ua = userAgent;
        if (node["personal"]?.GetValue<string>() is { } personalEnvelope)
        {
            var personal = await OpenAsync(personalEnvelope, keys, ct).ConfigureAwait(false);
            Dictionary<string, string?>? map = null;
            if (personal is not null)
            {
                try { map = JsonSerializer.Deserialize<Dictionary<string, string?>>(personal); }
                catch (JsonException) { map = null; }
            }
            email = map?.GetValueOrDefault("e");
            ip = map?.GetValueOrDefault("i");
            ua = map?.GetValueOrDefault("a");
        }

        string payload;
        if (node["plain"]?.GetValue<string>() is { } plain) payload = plain;
        else if (node["payload"]?.GetValue<string>() is { } payloadEnvelope)
        {
            // Up to two layers (tenant outside, actor inside).
            string? opened = payloadEnvelope;
            for (var layer = 0; layer < 2 && opened is not null && FieldCipher.IsEnvelope(opened); layer++)
                opened = await OpenAsync(opened, keys, ct).ConfigureAwait(false);
            payload = opened is null || FieldCipher.IsEnvelope(opened) ? DomainEventCipherInterceptor.ErasedData : opened;
        }
        else payload = DomainEventCipherInterceptor.ErasedData;

        return new AuditPersonalFields(email, ip, ua, payload);
    }

    private static async Task<string?> OpenAsync(string envelope, IDataKeyRing keys, CancellationToken ct)
    {
        if (!FieldCipher.TryGetScope(envelope, out var scope)) return null;
        var key = await keys.FindAsync(scope, ct).ConfigureAwait(false);
        if (key is null) return null;
        try { return FieldCipher.Decrypt(envelope, key); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }
}
