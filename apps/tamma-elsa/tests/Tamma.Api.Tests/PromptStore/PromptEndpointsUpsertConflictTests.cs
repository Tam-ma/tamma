using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Npgsql;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Dtos.Prompts;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Tests.PromptStore.Published;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.PromptStore;

/// <summary>
/// Task #13 — verifies that the prompt-store upsert endpoints map a
/// Postgres <c>23505</c> unique-violation (raised when two concurrent
/// same-key upserts race past the repository's check-then-insert window)
/// to HTTP <c>409 Conflict</c> with the canonical
/// <c>CONCURRENT_UPSERT_CONFLICT</c> code, instead of leaking it as a 500.
///
/// <para>The repository is mocked so we can deterministically throw a
/// <see cref="DbUpdateException"/> wrapping a <see cref="PostgresException"/>
/// with <c>SqlState = "23505"</c> — the exact exception shape produced by
/// the real <c>prompt_overrides</c> <c>UNIQUE NULLS NOT DISTINCT</c>
/// constraint.</para>
/// </summary>
[TestFixture]
public class PromptEndpointsUpsertConflictTests
{
    [Test]
    public async Task UpsertPrompt_OnUniqueViolation_Returns409Conflict()
    {
        var repo = new Mock<IPromptRepository>(MockBehavior.Strict);
        repo.Setup(r => r.UpsertAsync(It.IsAny<PromptOverride>(), It.IsAny<Guid?>()))
            .ThrowsAsync(MakeUniqueViolation());

        // IMP-2: PromptStoreService constructor takes events; internal ctor used for
        // tests that mock the repo (no events needed — the mock throws before the
        // emit path is reached).
        var store = new PromptStoreService(repo.Object, MadeUpPrompts.State());
        var tenantContext = new TenantContext();
        tenantContext.SetTenantId(Guid.NewGuid());

        var result = await PromptEndpoints.UpsertPrompt(
            role: "developer",
            action: "implement-feature",
            req: new UpsertPromptRequest(
                Template: "User template",
                SystemPrompt: "Sys",
                Variables: Array.Empty<string>(),
                EnableTools: false,
                MaxTokens: 4096),
            store: store,
            principal: PrincipalWith(Guid.Parse("11111111-1111-1111-1111-111111111111")),
            tenantContext: tenantContext, published: MadeUpPrompts.State());

        await AssertIsConflict(result);
    }

    [TestCase("developer", "implement-feature", " \n")]
    [TestCase("developer", null, "")]
    [TestCase("developer", null, null)]
    [TestCase("orchestrator", "decide-acceptance", "Decide. {{reviewFacts}}")]
    [TestCase("orchestrator", "summarize-conversation", "Summarize.")]
    public async Task AnUnusableTemplate_IsRefused_AndNotSaved(string role, string? action, string? template)
    {
        var published = MadeUpPrompts.State(new Dictionary<string, string>(MadeUpPrompts.Files())
        {
            ["orchestrator/summarize-conversation"] = SignedPromptStore.File("Sum up. {{messages}}", extra: "variables: messages\nenableTools: false\nmaxTokens: 1000\n"),
            ["orchestrator/decide-acceptance"] = SignedPromptStore.File("Decide. {{request}}", extra: "variables: request\nenableTools: false\nmaxTokens: 1000\n"),
        });
        var store = new PromptStoreService(new Mock<IPromptRepository>(MockBehavior.Strict).Object, published);
        var tenantContext = new TenantContext();
        tenantContext.SetTenantId(Guid.NewGuid());
        var request = new UpsertPromptRequest(template!, null, null, null, null);
        var principal = PrincipalWith(Guid.NewGuid());

        var result = action is null
            ? await PromptEndpoints.UpsertSystemPrompt(role, request, store, principal, tenantContext)
            : await PromptEndpoints.UpsertPrompt(role, action, request, store, principal, tenantContext, published);

        ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result).StatusCode.Should().Be(400);
        System.Text.Json.JsonSerializer.Serialize(((Microsoft.AspNetCore.Http.IValueHttpResult)result).Value).Should().Contain("The template");
    }

    [Test]
    public async Task UpsertSystemPrompt_OnUniqueViolation_Returns409Conflict()
    {
        var repo = new Mock<IPromptRepository>(MockBehavior.Strict);
        repo.Setup(r => r.UpsertAsync(It.IsAny<PromptOverride>(), It.IsAny<Guid?>()))
            .ThrowsAsync(MakeUniqueViolation());

        var store = new PromptStoreService(repo.Object, MadeUpPrompts.State());
        var tenantContext = new TenantContext();
        tenantContext.SetTenantId(Guid.NewGuid());

        var result = await PromptEndpoints.UpsertSystemPrompt(
            role: "developer",
            req: new UpsertPromptRequest(
                Template: "Role system",
                SystemPrompt: null,
                Variables: Array.Empty<string>(),
                EnableTools: false,
                MaxTokens: 4096),
            store: store,
            principal: PrincipalWith(Guid.Parse("22222222-2222-2222-2222-222222222222")),
            tenantContext: tenantContext);

        await AssertIsConflict(result);
    }

    [Test]
    public void IsUniqueViolation_OnlyMatchesSqlState23505()
    {
        // Defence-in-depth: only the exact 23505 SqlState produces 409.
        var ex42P01 = new DbUpdateException("missing table",
            new PostgresException("undefined_table", "ERROR", "ERROR", "42P01"));
        PromptEndpoints.IsUniqueViolation(ex42P01).Should().BeFalse();

        var ex23505 = MakeUniqueViolation();
        PromptEndpoints.IsUniqueViolation(ex23505).Should().BeTrue();

        var exGeneric = new DbUpdateException("generic", new InvalidOperationException("not pg"));
        PromptEndpoints.IsUniqueViolation(exGeneric).Should().BeFalse();
    }

    // ---------------- helpers ----------------

    private static DbUpdateException MakeUniqueViolation()
        => new(
            "duplicate key value violates unique constraint",
            new PostgresException(
                "duplicate key value violates unique constraint",
                "ERROR",
                "ERROR",
                "23505"));

    private static ClaimsPrincipal PrincipalWith(Guid userId)
    {
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private static async Task AssertIsConflict(IResult result)
    {
        var ctx = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        ctx.RequestServices = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();
        await result.ExecuteAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);

        ctx.Response.Body.Position = 0;
        using var reader = new StreamReader(ctx.Response.Body);
        var body = await reader.ReadToEndAsync();
        body.Should().Contain("CONCURRENT_UPSERT_CONFLICT");
    }
}
