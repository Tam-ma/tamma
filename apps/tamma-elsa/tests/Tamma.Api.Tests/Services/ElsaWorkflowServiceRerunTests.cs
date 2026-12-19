using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Api.Services;
using Tamma.Core.AgentDispatch;

namespace Tamma.Api.Tests.Services;

/// <summary>
/// tamma-desktop #897: the engine says which hold an agent-run re-run answered, and the API's
/// client passes it on, so the rerun route lifts refusal holds only for a run held for its
/// provider.
/// </summary>
[TestFixture]
public sealed class ElsaWorkflowServiceRerunTests
{
    private sealed class Engine(string rerunBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/elsa/api/agent-runs/rerun"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rerunBody, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://engine.test") };
    }

    private static ElsaWorkflowService Service(string rerunBody) =>
        new(new Factory(new Engine(rerunBody)), new ConfigurationBuilder().Build(), NullLogger<ElsaWorkflowService>.Instance);

    [TestCase(AgentRunHolds.ProviderLimit)]
    [TestCase(AgentRunHolds.Question)]
    public async Task The_hold_the_rerun_answered_is_passed_on(string heldFor)
    {
        var result = await Service($$"""{"resumed":true,"bookmark":"b","workflowInstanceId":"wf-1","heldFor":"{{heldFor}}"}""")
            .RerunAgentRunAsync("t", "acme/widgets", "tamma/issue-7", "adl-7-task-0", "user-7", null, null);

        result.GateNotFound.Should().BeFalse();
        result.HeldFor.Should().Be(heldFor);
    }

    [Test]
    public async Task An_engine_that_does_not_say_gives_no_hold()
    {
        var result = await Service("""{"resumed":true,"workflowInstanceId":"wf-1"}""")
            .RerunAgentRunAsync("t", "acme/widgets", "tamma/issue-7", "adl-7-task-0", "user-7", null, null);

        result.HeldFor.Should().BeNull();
    }
}
