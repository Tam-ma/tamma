using Elsa.Identity.Entities;
using Elsa.Identity.Models;
using Elsa.Identity.Providers;
using Elsa.Identity.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class BrainCellAdminAuthTests
{
    private const string ValidSigningKey = "test-only-signing-key-with-sufficient-entropy-0123456789abcdef";
    private const string ValidAdminPassword = "test-only-admin-password-012345";
    private const string ValidApiKey = "test-only-admin-api-key-0123456789abcdef";

    private static IConfiguration BuildConfig(params (string Key, string Value)[] entries)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    [TestCase("sufficiently-long-secret-signing-key-for-elsa-jwt-tokens")]
    [TestCase("desktop-pool-dev-signing-key-replace-in-prod")]
    [TestCase("saas-pool-dev-signing-key-replace-in-prod")]
    public void ResolveAndValidate_RejectsCommittedDefaultSigningKeys_OnBrainCell(string committedKey)
    {
        var config = BuildConfig(
            ("Elsa:Identity:SigningKey", committedKey),
            ("Elsa:Identity:AdminPassword", ValidAdminPassword));

        var act = () => CellAdminAuth.ResolveAndValidate(config, isBrainCell: true, isProduction: false);
        act.Should().Throw<InvalidOperationException>().WithMessage("*default or committed*");
    }

    [Test]
    public void ResolveAndValidate_RejectsShortSigningKey_OnBrainCell()
    {
        var config = BuildConfig(
            ("Elsa:Identity:SigningKey", "too-short-key"),
            ("Elsa:Identity:AdminPassword", ValidAdminPassword));

        var act = () => CellAdminAuth.ResolveAndValidate(config, isBrainCell: true, isProduction: false);
        act.Should().Throw<InvalidOperationException>().WithMessage("*32 bytes*");
    }

    [Test]
    public void ResolveAndValidate_RejectsMissingDefaultOrShortAdminPassword_InStrictMode()
    {
        var missing = BuildConfig(("Elsa:Identity:SigningKey", ValidSigningKey));
        FluentActions.Invoking(() => CellAdminAuth.ResolveAndValidate(missing, isBrainCell: true, isProduction: false))
            .Should().Throw<InvalidOperationException>().WithMessage("*AdminPassword*");

        var defaultPw = BuildConfig(
            ("Elsa:Identity:SigningKey", ValidSigningKey),
            ("Elsa:Identity:AdminPassword", "password"));
        FluentActions.Invoking(() => CellAdminAuth.ResolveAndValidate(defaultPw, isBrainCell: true, isProduction: false))
            .Should().Throw<InvalidOperationException>().WithMessage("*default 'password'*");

        var shortPw = BuildConfig(
            ("Elsa:Identity:SigningKey", ValidSigningKey),
            ("Elsa:Identity:AdminPassword", "short123"));
        FluentActions.Invoking(() => CellAdminAuth.ResolveAndValidate(shortPw, isBrainCell: false, isProduction: true))
            .Should().Throw<InvalidOperationException>().WithMessage("*12 characters*");
    }

    [Test]
    public void ResolveAndValidate_RejectsDefaultOrShortApiKey_InStrictMode()
    {
        var defaultKey = BuildConfig(
            ("Elsa:Identity:SigningKey", ValidSigningKey),
            ("Elsa:Identity:AdminPassword", ValidAdminPassword),
            ("Elsa:Identity:AdminApiKey", AdminApiKeyProvider.DefaultApiKey));
        FluentActions.Invoking(() => CellAdminAuth.ResolveAndValidate(defaultKey, isBrainCell: true, isProduction: false))
            .Should().Throw<InvalidOperationException>().WithMessage("*built-in default API key*");

        var shortKey = BuildConfig(
            ("Elsa:Identity:SigningKey", ValidSigningKey),
            ("Elsa:Identity:AdminPassword", ValidAdminPassword),
            ("Elsa:Identity:AdminApiKey", "too-short-api-key"));
        FluentActions.Invoking(() => CellAdminAuth.ResolveAndValidate(shortKey, isBrainCell: true, isProduction: false))
            .Should().Throw<InvalidOperationException>().WithMessage("*24 characters*");
    }

    [Test]
    public async Task ConfiguredAdminUserProvider_AcceptsConfiguredPassword_AndRejectsDefaultPassword()
    {
        var config = CellAdminAuth.ResolveAndValidate(
            BuildConfig(
                ("Elsa:Identity:SigningKey", ValidSigningKey),
                ("Elsa:Identity:AdminPassword", ValidAdminPassword)),
            isBrainCell: true,
            isProduction: false);

        var hasher = new DefaultSecretHasher();
        var provider = new ConfiguredAdminUserProvider(config, hasher);

        var user = await provider.FindAsync(new UserFilter { Name = "admin" });
        user.Should().NotBeNull();
        user!.Roles.Should().Contain("admin");
        hasher.VerifySecret(ValidAdminPassword, user.HashedPassword, user.HashedPasswordSalt).Should().BeTrue();
        hasher.VerifySecret("password", user.HashedPassword, user.HashedPasswordSalt).Should().BeFalse(
            "the default 'password' credential must never authenticate a configured cell");
    }

    [Test]
    public async Task ConfiguredAdminApiKeyProvider_RejectsDefaultKey_AndAcceptsConfiguredSecret()
    {
        // Without AdminApiKey configured in strict mode, even Elsa's default API key is rejected.
        var noKeyConfig = CellAdminAuth.ResolveAndValidate(
            BuildConfig(
                ("Elsa:Identity:SigningKey", ValidSigningKey),
                ("Elsa:Identity:AdminPassword", ValidAdminPassword)),
            isBrainCell: true,
            isProduction: false);
        var noKeyProvider = new ConfiguredAdminApiKeyProvider(noKeyConfig);
        (await noKeyProvider.ProvideAsync(AdminApiKeyProvider.DefaultApiKey)).Should().BeNull();
        (await noKeyProvider.ProvideAsync(ValidApiKey)).Should().BeNull();

        // With AdminApiKey configured, only the exact configured secret authenticates.
        var withKeyConfig = CellAdminAuth.ResolveAndValidate(
            BuildConfig(
                ("Elsa:Identity:SigningKey", ValidSigningKey),
                ("Elsa:Identity:AdminPassword", ValidAdminPassword),
                ("Elsa:Identity:AdminApiKey", ValidApiKey)),
            isBrainCell: true,
            isProduction: false);
        var withKeyProvider = new ConfiguredAdminApiKeyProvider(withKeyConfig);
        (await withKeyProvider.ProvideAsync(AdminApiKeyProvider.DefaultApiKey)).Should().BeNull();
        (await withKeyProvider.ProvideAsync("wrong-key")).Should().BeNull();

        var valid = await withKeyProvider.ProvideAsync(ValidApiKey);
        valid.Should().NotBeNull();
        valid!.Claims.Should().Contain(c => c.Type == "permissions" && c.Value == "*");
    }

    [Test]
    public void PostgresAdvisoryKey_IsDeterministicAndDistinctPerResource()
    {
        var a1 = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey("tamma:workflow-seeder");
        var a2 = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey("tamma:workflow-seeder");
        var b = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey("tamma:brain-cell:inst-1");

        a1.Should().Be(a2);
        a1.Should().NotBe(b);
    }
}
