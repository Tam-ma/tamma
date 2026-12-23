using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NUnit.Framework;

// Exercise the executable independently of the shared Postgres-host fixture.
namespace Tamma.Startup.Tests;

[TestFixture]
public class SaasStartupTests
{
    private const string Canary = "redaction-canary";
    private static readonly Dictionary<string, string> Valid = new()
    {
        ["ConnectionStrings__ControlPlane"] = "Host=localhost;Port=1;Database=control;Password=" + Canary,
        ["Jwt__Secret"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        ["Cranl__EncryptionKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        ["TAMMA_SECRET_STORE_KEK_PRIMARY"] = "1:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        ["Tamma__EngineApiKey"] = "tamma_sk_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
    };

    public static IEnumerable<TestCaseData> Invalid()
    {
        foreach (var environment in new[] { "Development", "Production" })
        {
            foreach (var key in Valid.Keys)
            foreach (var value in new string?[] { null, "   ", Canary })
                // Development starts without the engine's key.
                if (environment == "Production" || key != "Tamma__EngineApiKey" || value == Canary) yield return new TestCaseData(environment, key, value)
                    .SetName($"{environment}_{key}_{(value is null ? "Missing" : value == Canary ? "Malformed" : "Blank")}");
            var shortKey = Convert.ToBase64String(new byte[16]);
            yield return new TestCaseData(environment, "Cranl__EncryptionKey", shortKey)
                .SetName($"{environment}_CranlKey_WrongLength");
            yield return new TestCaseData(environment, "TAMMA_SECRET_STORE_KEK_PRIMARY", "1:" + shortKey)
                .SetName($"{environment}_CabinetKey_WrongLength");
            yield return new TestCaseData(environment, "TAMMA_SECRET_STORE_KEK_PRIMARY", "1:" + Canary)
                .SetName($"{environment}_CabinetKey_InvalidBase64");
            yield return new TestCaseData(environment, "ConnectionStrings__ControlPlane", "Password=" + Canary)
                .SetName($"{environment}_ControlPlane_MissingHost");
            yield return new TestCaseData(environment, "Tamma__EngineApiKey", "tamma_sk_short")
                .SetName($"{environment}_EngineKey_Short");
            yield return new TestCaseData(environment, "Tamma__Mode", "single-user");
            yield return new TestCaseData(environment, "Tamma__Mode", Canary);
        }
    }

    [TestCaseSource(nameof(Invalid))]
    public async Task Invalid_configuration_exits_before_host_start(string environment, string key, string? value)
    {
        var host = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(),
            "../../..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = TestContext.CurrentContext.TestDirectory
        };
        info.ArgumentList.Add(typeof(Program).Assembly.Location);
        info.Environment.Clear();
        if (Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD") is { } rollForward)
            info.Environment["DOTNET_ROLL_FORWARD"] = rollForward;
        info.Environment["DOTNET_ENVIRONMENT"] = environment;
        info.Environment["ConnectionStrings__TammaDb"] = Valid["ConnectionStrings__ControlPlane"];
        foreach (var pair in Valid)
            info.Environment[pair.Key] = pair.Value;
        if (value is null) info.Environment.Remove(key);
        else info.Environment[key] = value;

        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }

        var output = await stdout + await stderr;
        Assert.That(process.ExitCode, Is.Not.Zero);
        Assert.That(output, Does.Contain(key.Replace("__", ":")));
        Assert.That(output, Does.Not.Contain(Canary));
        foreach (var configuredValue in Valid.Values)
            Assert.That(output.Contains(configuredValue, StringComparison.Ordinal), Is.False, "startup output exposed a configured value");
        Assert.That(output, Does.Not.Contain("Wiping Tamma-managed"));
        Assert.That(output, Does.Not.Contain("Now listening"));
        if (key == "Tamma__Mode")
            Assert.That(output, Does.Contain("tamma export-local").And.Contain("TammaDesktop"));
    }
}
