using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Models;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Agents;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// The server's tool loop stops the model's HTTP call when its caller cancels. The shell judge
/// gives the Orchestrator's model 20 seconds; before this fix the request ran on to the
/// provider's own timeout (120 s) and held one of the judge's four places all that time.
/// </summary>
[TestFixture]
public class ToolLoopCancellationTests
{
    [TestCase("anthropic", "https://api.anthropic.com")]
    [TestCase("openai", "https://api.openai.com/v1")]
    public async Task A_cancelled_caller_stops_the_models_http_call(string provider, string baseUrl)
    {
        var handler = new HangingHandler();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var runner = new InlineToolLoopRunner(NullLogger<InlineToolLoopRunner>.Instance, factory.Object, configuration: null, sanitizer: null,
            autonomyGate: new CatalogDefaultToolLoopAutonomyGate());
        using var cts = new CancellationTokenSource();

        var run = runner.RunAsync(
            provider, new LlmProviderConfig { Name = provider, BaseUrl = baseUrl, ApiKey = "test-key", TimeoutSeconds = 120 },
            "m", "sys", "user", 64, 0, tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-cancel",
            repair: null, trailContext: null, cts.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();

        var ended = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10)));

        ended.Should().BeSameAs(run, "the request is cancelled with the caller, not left to the provider's timeout");
        handler.SawCancel.Should().BeTrue();
        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SawCancel { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                SawCancel = true;
                throw;
            }
            throw new InvalidOperationException("unreachable");
        }
    }
}
