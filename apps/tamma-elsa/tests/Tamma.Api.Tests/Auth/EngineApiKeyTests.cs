using System.Text.Encodings.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Auth;

/// <summary>The engine's configured key: signs in as the engine service, and only with the exact value.</summary>
[TestFixture]
public sealed class EngineApiKeyTests
{
    private static readonly string Key = "tamma_sk_" + new string('a', 64);
    private static readonly Guid Tenant = Guid.NewGuid();
    private Mock<IApiKeyRepository> _keys = null!;

    private async Task<(AuthenticateResult Result, HttpContext Context)> SignIn(
        string? configured, string? header, Guid? tenant = null)
    {
        _keys = new Mock<IApiKeyRepository>();
        _keys.Setup(k => k.ListValidByScopeAsync(It.IsAny<string>())).ReturnsAsync([]);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(t => t.GetByIdAsync(Tenant)).ReturnsAsync(new Tenant { Id = Tenant });
        var services = new ServiceCollection()
            .AddSingleton(_keys.Object).AddSingleton(tenants.Object).BuildServiceProvider();
        var options = new Mock<IOptionsMonitor<AuthenticationSchemeOptions>>();
        options.Setup(o => o.Get(It.IsAny<string>())).Returns(new AuthenticationSchemeOptions());
        var handler = new ApiKeyAuthHandler(
            options.Object, NullLoggerFactory.Instance, UrlEncoder.Default, services, Config(configured));

        var context = new DefaultHttpContext();
        if (header is not null) context.Request.Headers.Authorization = header;
        if (tenant is not null) context.Request.Headers["X-Tenant-Id"] = tenant.ToString();
        await handler.InitializeAsync(new AuthenticationScheme("ApiKey", null, typeof(ApiKeyAuthHandler)), context);
        return (await handler.AuthenticateAsync(), context);
    }

    private static IConfiguration Config(string? value) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [EngineApiKey.ConfigKey] = value }).Build();

    [Test]
    public async Task Signs_in_as_the_engine_service_and_nothing_more()
    {
        var (result, context) = await SignIn(Key, "Bearer " + Key);

        result.Succeeded.Should().BeTrue();
        var principal = context.GetAuthPrincipal().Should().BeOfType<ServiceAuthPrincipal>().Subject;
        principal.ServiceName.Should().Be("tamma-engine");
        principal.TenantId.Should().BeNull();
        principal.Permissions.Should().BeEquivalentTo(
            "workflows:view", "workflows:manage", "settings:view", "tracker:view", "providers:report");
        result.Principal!.GetUserId().Should().BeNull();
        result.Principal!.Claims.Select(c => c.Type).Should().NotContain(["role", "platformRole", "tid"]);
        _keys.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Acts_for_the_organization_it_names_and_not_for_an_unknown_one()
    {
        var (known, context) = await SignIn(Key, "Bearer " + Key, Tenant);
        known.Succeeded.Should().BeTrue();
        ((ServiceAuthPrincipal)context.GetAuthPrincipal()!).TenantId.Should().Be(Tenant);

        var (unknown, _) = await SignIn(Key, "Bearer " + Key, Guid.NewGuid());
        unknown.Succeeded.Should().BeFalse();
    }

    private static IEnumerable<TestCaseData> Refused()
    {
        yield return new TestCaseData(Key, null).SetName("No_header");
        yield return new TestCaseData(Key, "Bearer ").SetName("Empty_key");
        yield return new TestCaseData(Key, "Bearer " + Key[..^1] + "b").SetName("Wrong_key");
        yield return new TestCaseData(Key, "Bearer " + Key[..^1]).SetName("Cut_key");
        yield return new TestCaseData(null, "Bearer " + Key).SetName("None_configured");
        yield return new TestCaseData("", "Bearer ").SetName("Empty_configured");
        yield return new TestCaseData("tamma_sk_", "Bearer tamma_sk_").SetName("Banner_only_configured");
        yield return new TestCaseData("tamma_sk_short", "Bearer tamma_sk_short").SetName("Short_configured");
    }

    [TestCaseSource(nameof(Refused))]
    public async Task Does_not_sign_in(string? configured, string? header)
    {
        var (result, context) = await SignIn(configured, header);

        result.Succeeded.Should().BeFalse();
        context.GetAuthPrincipal().Should().BeNull();
    }

    [Test]
    public void Production_does_not_start_without_a_usable_key()
    {
        foreach (var missing in new[] { null, "", "  " })
        {
            FluentActions.Invoking(() => EngineApiKey.Validate(Config(missing), isProduction: true))
                .Should().Throw<InvalidOperationException>();
            FluentActions.Invoking(() => EngineApiKey.Validate(Config(missing), isProduction: false))
                .Should().NotThrow();
        }
        foreach (var bad in new[] { "tamma_sk_short", new string('a', 64), Key + "\n" })
        foreach (var production in new[] { true, false })
            FluentActions.Invoking(() => EngineApiKey.Validate(Config(bad), production))
                .Should().Throw<InvalidOperationException>().Which.Message.Should().NotContain(bad.Trim());
        FluentActions.Invoking(() => EngineApiKey.Validate(Config(Key), isProduction: true)).Should().NotThrow();
    }
}
