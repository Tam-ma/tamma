using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Tamma.Api.Services.Secrets;
using Tamma.Api.Services.Secrets.Postgres;

namespace Tamma.Api.Infrastructure;

internal sealed class SaasStartupConfiguration
{
    public required string ControlPlane { get; init; }
    public required string JwtSecret { get; init; }
    public required EnvKekProvider CabinetKeys { get; init; }

    internal static SaasStartupConfiguration Validate(IConfiguration configuration)
    {
        var legacy = configuration["Tamma:Mode"];
        if (legacy is not null && !string.Equals(legacy.Trim(), "saas", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Tamma:Mode is unsupported. Run tamma export-local to migrate to TammaDesktop.");

        string Require(string key)
        {
            var value = configuration[key];
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{key} is missing or blank.");
            return value;
        }

        var controlPlane = Require("ConnectionStrings:ControlPlane");
        try
        {
            var parsed = new NpgsqlConnectionStringBuilder(controlPlane);
            if (string.IsNullOrWhiteSpace(parsed.Host) || parsed.Port is < 1 or > 65535)
                throw new ArgumentException();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidOperationException("ConnectionStrings:ControlPlane is malformed.");
        }

        var jwt = Require("Jwt:Secret");
        if (Encoding.UTF8.GetByteCount(jwt) < 32)
            throw new InvalidOperationException("Jwt:Secret requires at least 32 UTF-8 bytes.");

        var primary = Require(KekProvider.PrimaryConfigKey);
        CryptographicOperations.ZeroMemory(KekProvider.LoadKek(primary, KekProvider.PrimaryConfigKey)!);
        var cabinet = new EnvKekProvider(Require(EnvKekProvider.PrimaryEnvVar), configuration[EnvKekProvider.SecondaryEnvVar]);
        return new SaasStartupConfiguration { ControlPlane = controlPlane, JwtSecret = jwt, CabinetKeys = cabinet };
    }
}
