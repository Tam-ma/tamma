using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Core;
using Tamma.Core.Acceptance;
using Tamma.Core.Tracking;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// Story 44-7 AC3/AC5 (Tests 5, 6, 10) — fail-loud keyed registry + platform
/// key byte-identity pin (no lineage migration).
/// </summary>
[TestFixture]
public class WorkIntakeSourceRegistryTests
{
    [Test]
    public void Unknown_source_throws_naming_the_set()
    {
        var registry = new WorkIntakeSourceRegistry(
        [
            new StubSource(WorkIntakeSourceKind.PlatformIssue),
            new StubSource(WorkIntakeSourceKind.Tracker),
        ]);

        var act = () => registry.ResolveConfigured(["jira-magic"]);
        act.Should().Throw<TammaError>()
            .Which.Message.Should()
            .Contain("platform-issue")
            .And.Contain("tracker");
    }

    [Test]
    public void Duplicate_key_throws_at_startup()
    {
        var act = () => new WorkIntakeSourceRegistry(
        [
            new StubSource(WorkIntakeSourceKind.Tracker),
            new StubSource(WorkIntakeSourceKind.Tracker),
        ]);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Duplicate*tracker*");
    }

    [Test]
    public void Key_is_byte_identical_to_today()
    {
        // D5 / Test 10: PlatformIssueIntakeSource's WorkItem.Key must be byte-identical
        // to CreationBindingHelper.DeriveIssueId and PlanBindingHelper.DeriveIssueId
        // so zero existing DocumentInstance.IssueId lineage moves.
        const string repo = "Tam-ma/tamma";
        const int number = 42;

        var key = PlatformIssueIntakeSource.FormatPlatformKey(repo, number);
        key.Should().Be(CreationBindingHelper.DeriveIssueId(repo, number));
        key.Should().Be(PlanBindingHelper.DeriveIssueId(repo, number));
        key.Should().Be("Tam-ma/tamma#42");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Split_children_wait_for_a_confirmed_closed_blocker(bool blockerClosed)
    {
        var tenant = Guid.NewGuid().ToString();
        using var handler = new IssueListHandler(blockerClosed, tenant);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Engine:CallbackUrl"] = "http://engine",
        }).Build();
        var source = new PlatformIssueIntakeSource(new IssueListClientFactory(handler), config);

        var result = await source.FetchAsync(new WorkIntakeQuery("acme/widgets", ["tamma:auto"], [], "tamma", TenantId: tenant));

        result.Failed.Should().BeFalse();
        result.Candidates.Select(c => c.Number).Should().Equal(blockerClosed ? new[] { 2, 3 } : new[] { 3 });
        handler.RequestCount.Should().Be(3);
    }

    [Test]
    public async Task A_split_parent_with_an_open_child_waits()
    {
        var (result, _) = await FetchParent(
            labelled: [Issue(1, "Split parent", "tamma:split", "tamma:auto")],
            open: [Issue(1, "Split parent", "tamma:split", "tamma:auto"), Issue(5, "Part of #1", "tamma:assist")]);

        result.Candidates.Should().BeEmpty();
    }

    [Test]
    public async Task A_split_parent_with_no_open_child_goes_to_final_acceptance()
    {
        var (result, requests) = await FetchParent(
            labelled: [Issue(1, "Split parent", "tamma:split", "tamma:auto"), Issue(3, "Other work", "tamma:auto")],
            open: [Issue(1, "Split parent", "tamma:split", "tamma:auto"), Issue(3, "Other work", "tamma:auto"), Issue(6, "Part of #9")]);

        result.Failed.Should().BeFalse();
        result.Candidates.Single(c => c.Number == 1).Type.Should().Be(SplitParentAcceptance.WorkItemType);
        result.Candidates.Single(c => c.Number == 3).Type.Should().Be("issue");
        requests.Should().Contain(q => q.Contains("state=open", StringComparison.Ordinal) && q.Contains("page=1", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_short_page_does_not_hide_an_open_child_on_a_later_page()
    {
        // Pages of one issue each: the child on page 3 still counts.
        var (result, _) = await FetchParent(
            labelled: [Issue(1, "Split parent", "tamma:split", "tamma:auto")],
            open: [Issue(1, "Split parent", "tamma:split", "tamma:auto"), Issue(3, "Other"), Issue(5, "Part of #1")]);

        result.Candidates.Should().BeEmpty();
    }

    [Test]
    public async Task A_split_parent_waits_when_the_open_issues_cannot_be_read()
    {
        var (result, _) = await FetchParent(
            labelled: [Issue(1, "Split parent", "tamma:split", "tamma:auto")],
            open: null);

        result.Candidates.Should().BeEmpty("no parent counts as done unless every open issue was read");
    }

    [Test]
    public async Task A_split_parent_handed_to_a_person_is_never_picked()
    {
        var (result, _) = await FetchParent(
            labelled: [Issue(1, "Split parent", "tamma:split", "tamma:auto", "tamma:needs-human")],
            open: []);

        result.Candidates.Should().BeEmpty();
    }

    private static object Issue(int number, string body, params string[] labels) => new { number, body, labels };

    private static async Task<(WorkIntakeResult Result, List<string> Requests)> FetchParent(object[] labelled, object[]? open)
    {
        var requests = new List<string>();
        using var handler = new LambdaHandler(query =>
        {
            requests.Add(query);
            if (query.Contains("&labels=", StringComparison.Ordinal)) return labelled;
            if (query.Contains("state=open", StringComparison.Ordinal) && query.Contains("&page=", StringComparison.Ordinal))
            {
                // Each open issue is on its own page; one past the end is empty.
                var page = int.Parse(query[(query.IndexOf("&page=", StringComparison.Ordinal) + 6)..]);
                return open is null ? null : page <= open.Length ? [open[page - 1]] : [];
            }
            return [];
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Engine:CallbackUrl"] = "http://engine",
        }).Build();
        var source = new PlatformIssueIntakeSource(new IssueListClientFactory(handler), config);
        var result = await source.FetchAsync(new WorkIntakeQuery("acme/widgets", ["tamma:auto"], [], "tamma"));
        return (result, requests);
    }

    private sealed class LambdaHandler(Func<string, object[]?> issuesFor) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var issues = issuesFor(request.RequestUri!.Query);
            return Task.FromResult(issues is null
                ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { issues, total = issues.Length }) });
        }
    }

    private sealed class IssueListClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            name.Should().Be("tamma-engine");
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class IssueListHandler(bool blockerClosed, string tenant) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            request.Headers.GetValues("X-Tenant-Id").Should().Equal(tenant);
            var query = request.RequestUri!.Query;
            var issues = query.Contains("&labels=", StringComparison.Ordinal)
                ? new[]
                {
                    new { number = 2, body = "Part of #1\nBlocked by #99", labels = new[] { "tamma:auto", "tamma:feature" } },
                    new { number = 3, body = "No dependencies", labels = new[] { "tamma:auto", "tamma:feature" } },
                    new { number = 1, body = "Split parent", labels = new[] { "tamma:split", "tamma:auto" } },
                }
                : query.Contains("state=closed", StringComparison.Ordinal) && blockerClosed
                    ? [new { number = 99, body = "Closed blocker", labels = Array.Empty<string>() }]
                    : [];

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { issues, total = issues.Length }),
            });
        }
    }

    private sealed class StubSource(WorkIntakeSourceKind kind) : IWorkIntakeSource
    {
        public WorkIntakeSourceKind Kind { get; } = kind;
        public Task<WorkIntakeResult> FetchAsync(WorkIntakeQuery query, CancellationToken ct = default) =>
            Task.FromResult(new WorkIntakeResult([]));
    }
}
