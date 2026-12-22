using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Dtos.Engine;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Engine;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.Api.Services.SaaS;
using Tamma.Api.Tests.PromptStore.Published;
using Tamma.Core;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Engine;

/// <summary>The system prompt of an execute-task call is the prompt store's role prompt, or the call fails.</summary>
[TestFixture]
public class ExecuteTaskServiceTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private Mock<IPromptRepository> _overrides = null!;
    private Mock<ILlmProxyService> _llm = null!;
    private ChatRequest? _sent;

    [SetUp]
    public void SetUp()
    {
        _sent = null;
        _overrides = new Mock<IPromptRepository>();
        _llm = new Mock<ILlmProxyService>();
        _llm.Setup(l => l.ChatAsync(It.IsAny<ChatRequest>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<ChatRequest, Guid?, CancellationToken>((request, _, _) => _sent = request)
            .ReturnsAsync(new ChatResponse(true, "Done.", null, 1, 1, 2, 0m, null));
    }

    private ExecuteTaskService Service(PublishedPromptState? state = null)
        => new(_llm.Object, new PromptStoreService(_overrides.Object, state ?? MadeUpPrompts.State()), NullLogger<ExecuteTaskService>.Instance);

    private static ExecuteTaskInput Input(string? role) => new("Do it.", role, null, null, null, null, null);

    private async Task<string?> SystemPromptSentAsync(string? role)
    {
        (await Service().ExecuteAsync(Input(role), _tenant)).Output.Should().Be("Done.");
        return _sent!.Messages.SingleOrDefault(m => m.Role == "system")?.Content;
    }

    [TestCase("tester", "tester")]
    [TestCase("implementer", "developer")]
    public async Task The_store_role_prompt_is_sent_and_an_old_role_name_is_read_as_its_role(string sent, string role)
        => (await SystemPromptSentAsync(sent)).Should().Be(MadeUpPrompts.System(role));

    [Test]
    public async Task The_tenants_own_role_prompt_wins()
    {
        _overrides.Setup(r => r.GetByTenantAsync(_tenant, "role-system", "developer", null))
            .ReturnsAsync(new PromptOverride { Template = "Made-up tenant text." });
        (await SystemPromptSentAsync("implementer")).Should().Be("Made-up tenant text.");
    }

    [Test]
    public async Task Without_a_role_no_system_prompt_is_sent()
        => (await SystemPromptSentAsync(null)).Should().BeNull();

    [TestCase("mentor")]
    [TestCase("debugger")]
    public async Task A_role_the_store_does_not_have_fails_by_name_and_no_model_is_called(string role)
    {
        var act = () => Service().ExecuteAsync(Input(role), _tenant);
        var error = (await act.Should().ThrowAsync<TammaError>()).Which;
        error.Code.Should().Be("PROMPT.RESOLVE.NO_DEFAULT");
        error.Message.Should().Contain(role);
        _sent.Should().BeNull();
    }

    [TestCase("mentor", true, StatusCodes.Status404NotFound)]
    [TestCase("developer", false, StatusCodes.Status503ServiceUnavailable)]
    public async Task The_endpoint_answers_404_without_a_prompt_and_503_before_any_were_read(string role, bool read, int status)
    {
        var result = await EngineEndpoints.ExecuteTask(
            new ExecuteTaskRequest("Do it.", role, null, null, null, null, null),
            Service(read ? null : new PublishedPromptState()), Mock.Of<ITenantContext>(t => t.TenantId == _tenant));
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(status);
        ((IValueHttpResult)result).Value!.ToString().Should().Contain(role);
    }
}
