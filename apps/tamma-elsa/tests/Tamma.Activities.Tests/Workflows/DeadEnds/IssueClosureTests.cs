using Elsa.Extensions;
using Elsa.Workflows;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.ADL;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// The single-issue cycle closes the issue itself, after deploying. Nothing earlier may
/// close it: not a closing keyword in the PR body (the platform would close at merge), and
/// not the merge step. The runtime proofs are in <c>SingleIssueCycleCrashReEntryTests</c>
/// (close after deploy, no close on a failed deploy or with deferred work).
/// </summary>
[TestFixture]
public class IssueClosureTests
{
    private const string ClosingKeyword = @"(?i)\b(close[sd]?|fix(e[sd])?|resolve[sd]?)\s*:?\s+#42\b";

    [Test]
    public void PrBody_ReferencesTheIssue_WithoutAClosingKeyword()
    {
        var ai = CreatePullRequestActivity.BuildBody(42, "Adds login.\n\nCloses #42", null, null, null);
        ai.Should().Contain("#42").And.NotMatchRegex(ClosingKeyword);

        var fallback = CreatePullRequestActivity.BuildBody(42, null, "{}", null, null);
        fallback.Should().Contain("Refs #42").And.NotMatchRegex(ClosingKeyword);

        CreatePullRequestActivity.NeutralizeClosingKeywords("Fixes: #42, resolves #420, closed #42.", 42)
            .Should().Be("Refs #42, resolves #420, Refs #42.");
        CreatePullRequestActivity.NeutralizeClosingKeywords(
                "Closes acme/widgets#42. Fixes https://github.com/acme/widgets/issues/42 and fixes acme/widgets#420", 42)
            .Should().Be("Refs acme/widgets#42. Refs https://github.com/acme/widgets/issues/42 and fixes acme/widgets#420");
    }

    [Test]
    public void Cycle_TellsTheMergeNotToClose_AndTheMergeChainPassesItOn()
    {
        TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(SingleIssueCycleWorkflow), "MergeApprovalGate")!
            ["closeAssociatedIssue"].Should().Be(false);
        TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(MergeApprovalWorkflow), "DispatchMerge")!
            .Should().ContainKey("closeAssociatedIssue");
        var merge = new FlowGraph(new MergeWorkflow()).Activity<MergePullRequestActivity>("MergePR");
        merge.CloseAssociatedIssue.Expression!.Type.Should().Be("Delegate",
            "the merge must honour the caller's closeAssociatedIssue, not the activity's default true");

        UpdateIssueStatusWorkflow.ReadOptionalBool(null, true).Should().BeTrue("other callers keep closing at merge");
        UpdateIssueStatusWorkflow.ReadOptionalBool(false, true).Should().BeFalse();
    }

    [Test]
    public void Cycle_ClosesFirst_ThenPostsResolved()
    {
        var g = new FlowGraph(new SingleIssueCycleWorkflow());
        g.HasEdge("CloseIssueOk", "PostResolved", "True").Should().BeTrue();
        g.HasEdge("PostResolved", "PostResolvedOk").Should().BeTrue();
        var close = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(SingleIssueCycleWorkflow), "CloseIssue")!;
        close.Should().NotContainKey("addLabels", "no tamma-completed label before the close is confirmed");
    }
}

/// <summary>Runs the real <c>merge</c> workflow and reads what it asks the API to do.</summary>
[TestFixture]
[NonParallelizable]
public class MergeDoesNotCloseTests
{
    [TestCase(false, false)]
    [TestCase(null, true)]
    public async Task Merge_SendsTheCallersCloseChoice_ToTheMergeEndpoint(bool? closeAssociatedIssue, bool expected)
    {
        var api = new CapturingApi();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.UseWorkflows(w => w.UseTammaEventPersistence()));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" }).Build();
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(api), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var input = new Dictionary<string, object>
        {
            ["repository"] = "acme/widgets", ["prNumber"] = 7, ["issueNumber"] = 42, ["branchName"] = "tamma/42",
        };
        if (closeAssociatedIssue is bool c) input["closeAssociatedIssue"] = c;
        var runner = scope.ServiceProvider.GetRequiredService<IWorkflowRunner>();
        await runner.RunAsync(new MergeWorkflow(), new Elsa.Workflows.Options.RunWorkflowOptions { Input = input });

        api.MergeBodies.Should().ContainSingle();
        using var doc = System.Text.Json.JsonDocument.Parse(api.MergeBodies.Single());
        doc.RootElement.GetProperty("closeAssociatedIssue").GetBoolean().Should().Be(expected);
    }

    private sealed class CapturingApi : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> MergeBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/merge", StringComparison.Ordinal) && request.Content is not null)
                MergeBodies.Enqueue(await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"mergeSha\":\"abc\"}", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
