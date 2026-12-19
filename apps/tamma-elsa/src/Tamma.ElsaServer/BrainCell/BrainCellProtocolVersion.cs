namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Shared protocol-version normalization and comparison for the BrainCell bridge and all Elsa
/// Desktop policies (Story D14-1). Replaces ad-hoc <c>== "v2"</c> checks so <c>"v3"</c> never
/// silently downgrades to <c>"v1"</c> and retains every v2+ capability (waits, delivery stages,
/// <c>not_delivered</c>, <c>wait_expired</c>, <c>file_issue</c>).
/// </summary>
public static class BrainCellProtocolVersion
{
    public const string V1 = BrainCellWire.ProtocolVersion;
    public const string V2 = "v2";
    public const string V3 = "v3";

    /// <summary>
    /// Normalizes a wire protocol version string to <c>"v1"</c>, <c>"v2"</c>, or <c>"v3"</c>.
    /// Null, empty, or unknown values fall back to <c>"v1"</c>.
    /// </summary>
    public static string Normalize(string? protocolVersion)
    {
        if (string.IsNullOrWhiteSpace(protocolVersion))
            return V1;

        var trimmed = protocolVersion.Trim();
        if (string.Equals(trimmed, V3, StringComparison.OrdinalIgnoreCase))
            return V3;
        if (string.Equals(trimmed, V2, StringComparison.OrdinalIgnoreCase))
            return V2;
        return V1;
    }

    /// <summary>True for <c>"v2"</c> and <c>"v3"</c> (case-insensitive).</summary>
    public static bool IsAtLeastV2(string? protocolVersion)
    {
        var normalized = Normalize(protocolVersion);
        return normalized is V2 or V3;
    }

    /// <summary>True for <c>"v3"</c> (case-insensitive).</summary>
    public static bool IsAtLeastV3(string? protocolVersion)
        => string.Equals(Normalize(protocolVersion), V3, StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="protocolVersion"/> is null/empty (defaults to v1) or explicitly
    /// one of <c>"v1"</c>, <c>"v2"</c>, <c>"v3"</c>.
    /// </summary>
    public static bool IsSupported(string? protocolVersion)
    {
        if (string.IsNullOrWhiteSpace(protocolVersion))
            return true;

        var trimmed = protocolVersion.Trim();
        return string.Equals(trimmed, V1, StringComparison.OrdinalIgnoreCase)
               || string.Equals(trimmed, V2, StringComparison.OrdinalIgnoreCase)
               || string.Equals(trimmed, V3, StringComparison.OrdinalIgnoreCase);
    }
}
