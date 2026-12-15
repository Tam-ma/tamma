using System.Net;
using System.Text;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.TechDebt;

namespace Tamma.Activities.Tests.TechDebt;

/// <summary>
/// Story 41-11 — the engine issue reader pages until a short page and says when it stopped at
/// its page limit, so a sweep never silently misses issues.
/// </summary>
[TestFixture]
public class EngineDebtIssueSourceTests
{
    [Test]
    public async Task A_read_ends_only_on_an_empty_page()
    {
        var handler = new PagingHandler(totalIssues: 150);
        var source = new EngineDebtIssueSource(new HttpClient(handler), "http://engine.test");

        var listing = await source.ListOpenAsync("acme/app", null, "tech-debt", CancellationToken.None);

        listing.Issues.Should().HaveCount(150);
        listing.Truncated.Should().BeFalse();
        handler.Pages.Should().Be(3, "a short page is not the end: the platform drops pull requests from a page");
    }

    [Test]
    public async Task Pages_shortened_by_dropped_pull_requests_do_not_stop_the_read()
    {
        // GitHub lists pull requests as issues; the client strips them, so full pages arrive short.
        var handler = new PagingHandler(totalIssues: 0) { PageCounts = new[] { 99, 97, 99, 0 } };
        var source = new EngineDebtIssueSource(new HttpClient(handler), "http://engine.test");

        var listing = await source.ListOpenAsync("acme/app", null, "tech-debt", CancellationToken.None);

        listing.Issues.Should().HaveCount(99 + 97 + 99);
        listing.Truncated.Should().BeFalse();
    }

    [Test]
    public async Task A_read_that_stops_at_the_page_limit_with_a_full_page_says_so()
    {
        var handler = new PagingHandler(totalIssues: EngineDebtIssueSource.PageSize * EngineDebtIssueSource.MaxPages + 1);
        var source = new EngineDebtIssueSource(new HttpClient(handler), "http://engine.test");

        var listing = await source.ListOpenAsync("acme/app", null, "tech-debt", CancellationToken.None);

        listing.Issues.Should().HaveCount(EngineDebtIssueSource.PageSize * EngineDebtIssueSource.MaxPages);
        listing.Truncated.Should().BeTrue("there may be more issues the read did not reach");
        handler.Pages.Should().Be(EngineDebtIssueSource.MaxPages);
    }

    private sealed class PagingHandler(int totalIssues) : HttpMessageHandler
    {
        public int Pages;
        /// <summary>When set, the number of issues on each page (1-based page = index + 1).</summary>
        public int[]? PageCounts { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Pages);
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var page = int.Parse(query["page"]!);
            var size = int.Parse(query["per_page"]!);
            var from = (page - 1) * size + 1;
            var count = PageCounts is { } counts
                ? (page - 1 < counts.Length ? counts[page - 1] : 0)
                : Math.Max(0, Math.Min(size, totalIssues - from + 1));
            var issues = Enumerable.Range(from, count).Select(n => $"{{\"number\":{n},\"title\":\"t\",\"labels\":[\"tech-debt\"]}}");
            var body = $"{{\"issues\":[{string.Join(",", issues)}]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
