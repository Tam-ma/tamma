using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// Runs <c>review-fix</c> through Elsa with reviewer comments on two files and a scripted fix
/// generator: a round that leaves a comment unaddressed loops back (through Elsa's backward
/// connection) for the remaining comment, and a generator that never addresses it escalates
/// once the round budget is spent.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
[NonParallelizable]
public class ReviewFixLoopExecutionTests
{
    private const string Comments = """
        [{"File":"src/a.cs","Line":1,"Comment":"Possible null dereference","Severity":"major"},
         {"File":"src/b.cs","Line":2,"Comment":"Bug: off by one","Severity":"major"}]
        """;

    private static string Fix(params string[] files) => JsonSerializer.Serialize(new
    {
        filesFixed = files,
        fixDescriptions = files.Select(f => new { filePath = f, originalComment = "", fixApplied = "fixed" }),
    });

    [SetUp]
    public void Reset()
    {
        FixScript.Responses.Clear();
        FixScript.Calls = 0;
    }

    [Test]
    public async Task A_round_that_misses_a_comment_loops_back_for_the_rest_and_then_succeeds()
    {
        FixScript.Responses.Enqueue(Fix("src/a.cs"));
        FixScript.Responses.Enqueue(Fix("src/b.cs"));

        var output = await RunAsync();

        output["success"].Should().Be(true);
        FixScript.Calls.Should().Be(2, "the second round worked on the remaining comment only");
    }

    [Test]
    public async Task A_comment_that_is_never_addressed_escalates_after_the_round_budget()
    {
        for (var i = 0; i < 10; i++) FixScript.Responses.Enqueue(Fix("src/a.cs"));

        var output = await RunAsync();

        output["success"].Should().Be(false, "unaddressed review comments are not a success");
        FixScript.Calls.Should().BeGreaterThan(1).And.BeLessThanOrEqualTo(ReviewFixWorkflow.MaxIterations,
            "the loop is bounded by the existing budget");
    }

    private static async Task<IDictionary<string, object>> RunAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa =>
        {
            elsa.AddWorkflow<ReviewFixWorkflow>();
            elsa.AddWorkflow<FixScript>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test", ["Tamma:KbApiUrl"] = "http://kb.test" })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHttpClientFactory>(new OkFactory());
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(new Ok()), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));

        await using var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, "review-fix", new Dictionary<string, object>
        {
            ["repository"] = "acme/widgets", ["prNumber"] = 7, ["branchName"] = "tamma/7", ["issueNumber"] = 7,
            ["reviewCommentsJson"] = Comments,
        });
        state.Status.Should().Be(WorkflowStatus.Finished, $"review-fix must finish (sub-status {state.SubStatus})");
        return state.Output;
    }

    /// <summary>Stands in for <c>llm-call</c>: returns the next scripted fix response.</summary>
    private sealed class FixScript : WorkflowBase
    {
        public static readonly ConcurrentQueue<string> Responses = new();
        public static int Calls;

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "llm-call";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { OutputName = new("success"), OutputValue = new(_ => (object)true) },
                    new SetOutput
                    {
                        OutputName = new("llmResponse"),
                        OutputValue = new(_ =>
                        {
                            Interlocked.Increment(ref Calls);
                            return (object)(Responses.TryDequeue(out var r) ? r : Fix());
                        }),
                    },
                },
            };
        }
    }

    private sealed class Ok : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"success\":true}") });
    }

    private sealed class OkFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Ok(), disposeHandler: true);
    }
}
