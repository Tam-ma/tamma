using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.Core;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.PromptStore.Published;

/// <summary>What the API does with the published prompts: resolving, one version per call, who may do what, readiness.</summary>
[TestFixture]
public class PublishedPromptUseTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private const string Role = "developer";
    private const string Action = "implement-feature";

    private SignedPromptStore _store = null!;
    private PublishedPromptState _state = null!;
    private InMemoryKeptPrompts _kept = null!;
    private Mock<IPromptRepository> _overrides = null!;

    [SetUp]
    public void SetUp()
    {
        _store = new SignedPromptStore();
        _state = new PublishedPromptState();
        _kept = new InMemoryKeptPrompts();
        _overrides = new Mock<IPromptRepository>();
    }

    private void Publish(long seq, string text, Action<Dictionary<string, string>>? change = null)
    {
        var files = new Dictionary<string, string>
        {
            [$"{Role}/{Action}"] = SignedPromptStore.File($"task {text}", version: (int)seq, extra: "enableTools: true\nmaxTokens: 77\nvariables: a\n"),
            [$"{Role}/_system"] = SignedPromptStore.File($"system {text}"),
        };
        change?.Invoke(files);
        _store.Publish(seq, files);
        MadeUpPrompts.Read(_store, _state, _kept);
    }

    /// <summary>The service of one request.</summary>
    private PromptStoreService Request() => new(_overrides.Object, _state, kept: _kept);

    private void Override(string scope, string? action, PromptOverride row)
        => _overrides.Setup(r => r.GetByTenantAsync(Tenant, scope, Role, action)).ReturnsAsync(row);

    [Test]
    public async Task TheDefault_IsTheWholePublishedFile_WithItsFrontMatterRead()
    {
        Publish(3, "one\n\n## Standalone input and reply\nkept");

        var prompt = await Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action);

        prompt.Template.Should().Be("task one\n\n## Standalone input and reply\nkept");
        prompt.SystemPrompt.Should().StartWith("system one");
        (prompt.Version, prompt.EnableTools, prompt.MaxTokens).Should().Be((3, true, 77));
        prompt.Variables.Should().Equal("a");
        prompt.SystemPromptSha256.Should().Be(_state.Active!.FindSystem(Role)!.Sha256);
    }

    [Test]
    public async Task ARefresh_IsUsedByTheNextRequest_NotInTheMiddleOfOne()
    {
        Publish(1, "one");
        var running = Request();
        (await running.ResolveRoleActionForTenantAsync(Tenant, Role, Action)).Template.Should().Be("task one");

        Publish(2, "two");

        (await running.ResolveRoleSystemForTenantAsync(Tenant, Role)).Should().Be("system one");
        (await Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action)).Template.Should().Be("task two");
    }

    [Test]
    public async Task TheSecondRequestOfAnLlmCall_KeepsTheSystemPromptOfTheFirst()
    {
        Publish(1, "one");
        var first = await Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action);
        Publish(2, "two");

        var second = Request();
        second.UseSystemPrompt(Role, first.SystemPromptSha256!);
        (await second.ResolveRoleSystemForTenantAsync(Tenant, Role)).Should().Be("system one");

    }

    [TestCase(Role + "/" + Action)]
    [TestCase("tester/_system")]
    [TestCase(null)]
    public async Task AHash_IsTakenOnlyWhenItWasPublishedAsThatRolesSystemPrompt(string? other)
    {
        Publish(1, "one", files => files["tester/_system"] = SignedPromptStore.File("system of another role"));
        var request = Request();
        request.UseSystemPrompt(Role, other is null ? new string('0', 64) : _state.Active!.Find(other)!.Sha256);

        var act = () => request.ResolveRoleSystemForTenantAsync(Tenant, Role);

        (await act.Should().ThrowAsync<TammaError>()).Which.Code.Should().Be(PromptStoreService.UnavailableCode);
    }

    [TestCase(true, TestName = "ARoleWithoutASystemPrompt_NotListed")]
    [TestCase(false, TestName = "ARoleWithoutASystemPrompt_BadFile")]
    public async Task ARoleWithoutASystemPrompt_IsAnError_UnlessTheTenantHasItsOwn(bool unlisted)
    {
        Publish(1, "one", files => { if (unlisted) files.Remove($"{Role}/_system"); else files[$"{Role}/_system"] = "bad"; });
        async Task FailsAsync(Func<Task> act)
        {
            var error = (await act.Should().ThrowAsync<TammaError>()).Which;
            error.Code.Should().Be(PromptStoreService.UnavailableCode);
            error.Message.Should().Contain($"{Role}/_system");
        }

        await FailsAsync(() => Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action));
        Override("role-action", Action, new PromptOverride { Template = "own" });
        await FailsAsync(() => Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action));

        Override("role-system", null, new PromptOverride { Template = "own role text" });
        (await Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action)).SystemPrompt.Should().Be("own role text");
    }

    [Test]
    public async Task ReadyOverHttp_NamesTheMissingPrompts_AndHasNoText()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(_state);
        builder.Services.AddHealthChecks().AddCheck<PublishedPromptsHealthCheck>(PublishedPromptsHealthCheck.Name, tags: ["ready"]);
        await using var app = builder.Build();
        app.MapHealthChecks("/health/ready", PublishedPromptsHealthCheck.Ready);
        await app.StartAsync();
        using var client = app.GetTestClient();

        using (var none = await client.GetAsync("/health/ready"))
        {
            ((int)none.StatusCode).Should().Be(503);
            (await none.Content.ReadAsStringAsync()).Should().Contain("not checked yet");
        }

        Publish(3, "one", files => files[$"{Role}/{Action}"] = "bad, secret-looking text");
        using var some = await client.GetAsync("/health/ready");
        ((int)some.StatusCode).Should().Be(200);
        var body = await some.Content.ReadAsStringAsync();
        body.Should().NotContain("secret-looking").And.NotContain("system one");
        var prompts = JsonDocument.Parse(body).RootElement.GetProperty("prompts");
        prompts.GetProperty("status").GetString().Should().Be("Degraded");
        prompts.GetProperty("details").GetProperty("index").GetInt64().Should().Be(3);
        prompts.GetProperty("details").GetProperty("missing").EnumerateArray().Select(m => m.GetString()).Should().Contain($"{Role}/{Action}");
    }

    [Test]
    public async Task WithoutASet_TheErrorIsTyped_AndATenantsCompleteOverrideStillWorks()
    {
        var act = () => Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action);
        var error = (await act.Should().ThrowAsync<TammaError>()).Which;
        error.Code.Should().Be(PromptStoreService.UnavailableCode);
        error.Retryable.Should().BeTrue();

        Override("role-action", Action, new PromptOverride { Template = "own", SystemPrompt = "own system" });
        var own = await Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action);
        (own.Template, own.SystemPrompt, own.SystemPromptSha256).Should().Be(("own", "own system", null));
    }

    [Test]
    public async Task ATenantsRoleText_IsNotSentAsThePublishedOne()
    {
        Publish(1, "one");
        Override("role-system", null, new PromptOverride { Template = "own role text" });

        var prompt = await Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action);

        (prompt.Template, prompt.SystemPrompt, prompt.SystemPromptSha256).Should().Be(("task one", "own role text", null));
    }

    [Test]
    public async Task ABadFile_MakesOnlyThatActionUnavailable()
    {
        Publish(1, "one", files => files[$"{Role}/self-review"] = "no front matter, secret-looking text");

        var bad = () => Request().ResolveRoleActionForTenantAsync(Tenant, Role, "self-review");
        var error = (await bad.Should().ThrowAsync<TammaError>()).Which;
        error.Code.Should().Be(PromptStoreService.UnavailableCode);
        error.Message.Should().Contain($"{Role}/self-review").And.NotContain("secret-looking");
        (await Request().ResolveRoleActionForTenantAsync(Tenant, Role, Action)).Template.Should().Be("task one");

        var unlisted = () => Request().ResolveRoleActionForTenantAsync(Tenant, Role, "debug");
        (await unlisted.Should().ThrowAsync<TammaError>()).Which.Code.Should().Be("PROMPT.RESOLVE.NO_DEFAULT");
    }

    [Test]
    public void WhoMayDoWhat_IsTheStoresList_AndTheTypedTableWithoutOne()
    {
        _state.MayDo(Role, Action).Should().BeTrue("the typed table answers before a set was read");
        AgentRunRolePrompt.Validate("sre", "made-up-action", _state).Should().NotBeNull();

        Publish(1, "one", files => files["sre/made-up-action"] = SignedPromptStore.File("x"));

        _state.MayDo("sre", "made-up-action").Should().BeTrue();
        _state.MayDo(Role, "self-review").Should().BeFalse("the store does not list it");
        _state.MayDo(Role, "_system").Should().BeFalse();
        AgentRunRolePrompt.Validate("sre", "made-up-action", _state).Should().BeNull();
        const string config = """{"prompts":{"byRoleAction":{"sre:made-up-action":"t"}}}""";
        AgentConfigValidator.Validate(config, AgentVisibility.Private, _state).Errors.Should().NotContain(e => e.StartsWith("PROMPTS_INVALID_KEY"));
        AgentConfigValidator.Validate(config, AgentVisibility.Private).Errors.Should().Contain(e => e.StartsWith("PROMPTS_INVALID_KEY"));
    }

    [Test]
    public async Task TheDefaultsEndpoints_Return503WithoutASet_AndTheStoresPromptsWithOne()
    {
        (await Execute(PromptEndpoints.ListSystemDefaults(_state))).Status.Should().Be(503);
        var (status, body) = await Execute(PromptEndpoints.GetSystemDefault(Role, Action, _state));
        status.Should().Be(503);
        body.Should().Contain(PromptStoreService.UnavailableCode);

        Publish(1, "one");

        (await Execute(PromptEndpoints.ListSystemDefaults(_state))).Body.Should().Contain("task one").And.Contain("system one");
        (await Execute(PromptEndpoints.GetSystemDefault(Role, Action, _state))).Body.Should().Contain("task one");
        (await Execute(PromptEndpoints.GetSystemDefault(Role, "self-review", _state))).Status.Should().Be(400);
    }

    [Test]
    public async Task Readiness_SaysWhichPromptsAreMissing()
    {
        var check = new PublishedPromptsHealthCheck(_state);
        (await check.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Unhealthy);

        Publish(1, "one", files => files[$"{Role}/{Action}"] = "bad");
        var some = await check.CheckHealthAsync(new HealthCheckContext());
        some.Status.Should().Be(HealthStatus.Degraded);
        some.Description.Should().Contain($"{Role}/{Action}").And.Contain("tester/_system").And.NotContain($" {Role}/_system");

        (await new PublishedPromptsHealthCheck(MadeUpPrompts.State()).CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);
    }

    private static async Task<(int Status, string Body)> Execute(IResult result)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider(),
            Response = { Body = new MemoryStream() },
        };
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync());
    }
}
