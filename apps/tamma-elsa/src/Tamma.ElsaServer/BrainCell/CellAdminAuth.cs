using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AspNetCore.Authentication.ApiKey;
using Elsa.Identity.Contracts;
using Elsa.Identity.Entities;
using Elsa.Identity.Models;
using Elsa.Identity.Providers;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Validated Elsa Identity &amp; Admin API Key configuration for a <c>Tamma.ElsaServer</c> host.
///
/// <para>In Production and on every Brain cell host (<c>TAMMA_BRAIN_CELL_ENABLED=true</c>),
/// startup fails closed if:</para>
/// <list type="bullet">
///   <item><c>Elsa:Identity:SigningKey</c> is missing, shorter than 32 bytes, or matches any
///     known committed/default signing key.</item>
///   <item><c>Elsa:Identity:AdminPassword</c> (or pre-hashed <c>AdminPasswordHash</c> +
///     <c>AdminPasswordSalt</c>) is missing, shorter than 12 characters, or equals <c>"password"</c>.</item>
///   <item><c>Elsa:Identity:AdminApiKey</c>, when supplied, matches Elsa's public default
///     <c>00000000-0000-0000-0000-000000000000</c> or is shorter than 24 characters.</item>
/// </list>
/// </summary>
public sealed record CellAdminAuthConfig
{
    public const int MinSigningKeyBytes = 32;
    public const int MinAdminPasswordLength = 12;
    public const int MinAdminApiKeyLength = 24;

    /// <summary>Committed/example signing keys that must NEVER be accepted in Production or on cells.</summary>
    public static readonly IReadOnlySet<string> DisallowedDefaultSigningKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "sufficiently-long-secret-signing-key-for-elsa-jwt-tokens",
        "desktop-pool-dev-signing-key-replace-in-prod",
        "saas-pool-dev-signing-key-replace-in-prod",
    };

    public required string SigningKey { get; init; }
    public required string AdminUsername { get; init; }
    public string? AdminPassword { get; init; }
    public string? AdminPasswordHash { get; init; }
    public string? AdminPasswordSalt { get; init; }
    public byte[]? AdminApiKeySha256 { get; init; }
    public bool AllowDevDefaultApiKey { get; init; }
}

public static class CellAdminAuth
{
    public static CellAdminAuthConfig ResolveAndValidate(
        IConfiguration configuration,
        bool isBrainCell,
        bool isProduction)
    {
        var strict = isBrainCell || isProduction;

        var signingKey = configuration["Elsa:Identity:SigningKey"];
        if (string.IsNullOrWhiteSpace(signingKey))
            throw new InvalidOperationException("Elsa__Identity__SigningKey must be configured.");

        if (strict)
        {
            if (CellAdminAuthConfig.DisallowedDefaultSigningKeys.Contains(signingKey.Trim()))
                throw new InvalidOperationException(
                    "Elsa__Identity__SigningKey cannot use a default or committed key in Production or on Brain cells.");
            if (Encoding.UTF8.GetByteCount(signingKey) < CellAdminAuthConfig.MinSigningKeyBytes)
                throw new InvalidOperationException(
                    $"Elsa__Identity__SigningKey must be at least {CellAdminAuthConfig.MinSigningKeyBytes} bytes in Production or on Brain cells.");
        }

        var username = configuration["Elsa:Identity:AdminUsername"];
        if (string.IsNullOrWhiteSpace(username))
            username = "admin";

        var password = configuration["Elsa:Identity:AdminPassword"];
        var passwordHash = configuration["Elsa:Identity:AdminPasswordHash"];
        var passwordSalt = configuration["Elsa:Identity:AdminPasswordSalt"];
        var hasPreHashed = !string.IsNullOrWhiteSpace(passwordHash) && !string.IsNullOrWhiteSpace(passwordSalt);

        if (strict)
        {
            if (!hasPreHashed)
            {
                if (string.IsNullOrWhiteSpace(password))
                    throw new InvalidOperationException(
                        "Elsa__Identity__AdminPassword (or AdminPasswordHash + AdminPasswordSalt) must be configured in Production or on Brain cells.");
                if (string.Equals(password.Trim(), "password", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Elsa__Identity__AdminPassword cannot use the default 'password' credential.");
                if (password.Length < CellAdminAuthConfig.MinAdminPasswordLength)
                    throw new InvalidOperationException(
                        $"Elsa__Identity__AdminPassword must be at least {CellAdminAuthConfig.MinAdminPasswordLength} characters.");
            }
        }
        else if (!hasPreHashed && string.IsNullOrWhiteSpace(password))
        {
            // Local standalone Development fallback only.
            password = "password";
        }

        var apiKey = configuration["Elsa:Identity:AdminApiKey"];
        byte[]? apiKeyHash = null;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            if (isProduction && !isBrainCell)
                throw new InvalidOperationException(
                    "Elsa__Identity__AdminApiKey must be configured in Production (required by nginx /elsa/api and Tamma.Api resume calls).");
        }
        else
        {
            if (strict)
            {
                if (string.Equals(apiKey.Trim(), AdminApiKeyProvider.DefaultApiKey, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "Elsa__Identity__AdminApiKey cannot use Elsa's built-in default API key in Production or on Brain cells.");
                if (apiKey.Length < CellAdminAuthConfig.MinAdminApiKeyLength)
                    throw new InvalidOperationException(
                        $"Elsa__Identity__AdminApiKey must be at least {CellAdminAuthConfig.MinAdminApiKeyLength} characters.");
            }
            apiKeyHash = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
        }

        return new CellAdminAuthConfig
        {
            SigningKey = signingKey,
            AdminUsername = username.Trim(),
            AdminPassword = hasPreHashed ? null : password,
            AdminPasswordHash = hasPreHashed ? passwordHash : null,
            AdminPasswordSalt = hasPreHashed ? passwordSalt : null,
            AdminApiKeySha256 = apiKeyHash,
            AllowDevDefaultApiKey = !strict && apiKeyHash is null,
        };
    }
}

/// <summary>
/// Replaces Elsa's built-in <see cref="AdminUserProvider"/> (<c>admin</c>/<c>password</c>) with
/// a per-pool admin credential resolved from secret configuration and hashed via
/// <see cref="ISecretHasher"/>.
/// </summary>
public sealed class ConfiguredAdminUserProvider : IUserProvider
{
    private readonly User _adminUser;

    public ConfiguredAdminUserProvider(CellAdminAuthConfig config, ISecretHasher secretHasher)
    {
        string hashedPassword;
        string hashedPasswordSalt;

        if (!string.IsNullOrWhiteSpace(config.AdminPasswordHash)
            && !string.IsNullOrWhiteSpace(config.AdminPasswordSalt))
        {
            hashedPassword = config.AdminPasswordHash;
            hashedPasswordSalt = config.AdminPasswordSalt;
        }
        else
        {
            var hashed = secretHasher.HashSecret(config.AdminPassword ?? throw new InvalidOperationException("Admin password missing."));
            hashedPassword = hashed.EncodeSecret();
            hashedPasswordSalt = hashed.EncodeSalt();
        }

        _adminUser = new User
        {
            Id = "tamma-pool-admin",
            Name = config.AdminUsername,
            HashedPassword = hashedPassword,
            HashedPasswordSalt = hashedPasswordSalt,
            Roles = new List<string> { "admin" },
        };
    }

    public Task<User?> FindAsync(UserFilter filter, CancellationToken cancellationToken = default)
    {
        var query = new[] { _adminUser }.AsQueryable();
        var match = filter.Apply(query).FirstOrDefault();
        return Task.FromResult(match);
    }
}

/// <summary>
/// Replaces Elsa's <see cref="AdminApiKeyProvider"/> (which hardcodes the public key
/// <c>00000000-0000-0000-0000-000000000000</c>) with constant-time verification against a
/// per-pool secret. When no API key is configured in Production or on a cell, all API key
/// authentication attempts are rejected.
/// </summary>
public sealed class ConfiguredAdminApiKeyProvider : IApiKeyProvider
{
    private static readonly byte[] DevDefaultKeyHash =
        SHA256.HashData(Encoding.UTF8.GetBytes(AdminApiKeyProvider.DefaultApiKey));

    private readonly CellAdminAuthConfig _config;

    public ConfiguredAdminApiKeyProvider(CellAdminAuthConfig config)
    {
        _config = config;
    }

    public Task<IApiKey?> ProvideAsync(string key)
    {
        if (string.IsNullOrEmpty(key))
            return Task.FromResult<IApiKey?>(null);

        var expectedHash = _config.AdminApiKeySha256
            ?? (_config.AllowDevDefaultApiKey ? DevDefaultKeyHash : null);
        if (expectedHash is null)
            return Task.FromResult<IApiKey?>(null);

        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        if (!CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash))
            return Task.FromResult<IApiKey?>(null);

        IApiKey verified = new ConfiguredAdminApiKey(key, _config.AdminUsername);
        return Task.FromResult<IApiKey?>(verified);
    }

    private sealed class ConfiguredAdminApiKey(string key, string owner) : IApiKey
    {
        public string Key { get; } = key;
        public string OwnerName { get; } = owner;
        public IReadOnlyCollection<Claim> Claims { get; } = new[]
        {
            new Claim("permissions", "*"),
            new Claim(ClaimTypes.Role, "admin"),
        };
    }
}
