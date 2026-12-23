using System.Security.Cryptography;
using System.Text;
using Tamma.Data.Entities;

namespace Tamma.Api.Auth;

/// <summary>
/// The workflow engine's key, from configuration (<see cref="ConfigKey"/>). The deploy derives it and
/// gives the engine the same value as <c>Tamma:ApiToken</c>. It signs in as the engine's service
/// principal only: never a user, never a platform owner. It is not a row in <c>api_keys</c>, so it
/// changes with its secret and needs no person to create it.
/// </summary>
internal static class EngineApiKey
{
    public const string ConfigKey = "Tamma:EngineApiKey";

    /// <summary>Characters needed after the <c>tamma_sk_</c> banner.</summary>
    public const int MinSecretLength = 32;

    public const string ServiceName = "tamma-engine";

    /// <summary>Permission claim for reporting provider calls (the <c>ProviderReport</c> policy). No user role has it.</summary>
    public const string ProviderReportPermission = "providers:report";

    /// <summary>Stands for the configured key in logs and audit events. No <c>api_keys</c> row has this id.</summary>
    public static readonly Guid Id = new("7a3b5a52-6e0f-4d1c-9a55-0e5b1c6f4e01");

    /// <summary>What the engine's calls need on top of <c>EngineServiceOnly</c>. Never <c>"*"</c>.</summary>
    private static readonly string[] Permissions =
        ["workflows:view", "workflows:manage", "settings:view", "tracker:view", ProviderReportPermission];

    /// <summary>Refuses to start on an unusable key, and in production on a missing one. Never names the value.</summary>
    public static void Validate(IConfiguration configuration, bool isProduction)
    {
        var value = configuration[ConfigKey];
        if (string.IsNullOrWhiteSpace(value))
        {
            if (isProduction) throw new InvalidOperationException($"{ConfigKey} is missing or blank.");
            return;
        }
        if (!IsUsable(value))
            throw new InvalidOperationException(
                $"{ConfigKey} must be {ApiKeyHasher.KeyPrefix} followed by at least {MinSecretLength} characters.");
    }

    /// <summary>Constant-time comparison. A missing or short configured key matches nothing.</summary>
    public static bool Matches(IConfiguration configuration, string presented) =>
        configuration[ConfigKey] is { } value && IsUsable(value)
        && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static ApiKey Create() => new()
    {
        Id = Id,
        Scope = "service",
        OwnerId = ServiceName,
        KeyHash = "",
        KeyPrefix = "configured",
        Label = "Workflow engine",
        Permissions = [.. Permissions],
    };

    private static bool IsUsable(string value) =>
        value.StartsWith(ApiKeyHasher.KeyPrefix, StringComparison.Ordinal)
        && !value.Any(char.IsWhiteSpace)
        && value.Length >= ApiKeyHasher.KeyPrefix.Length + MinSecretLength;
}
