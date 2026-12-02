using System.Net;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Platforms.GitHub.Tests;

/// <summary>Review-thread calls used by pr-review-feedback: list (GraphQL), reply, resolve,
/// and the REST review list.</summary>
[TestFixture]
public sealed class GitHubReviewThreadTests
{
    private const string Api = "https://api.github.com";

    private static (GitHubPlatformClient Client, FakeHttpMessageHandler Handler) Build()
    {
        var handler = new FakeHttpMessageHandler();
        var http = new GitHubHttpClient(new HttpClient(handler), Api, new GitHubAuth.Pat("test-token"));
        return (new GitHubPlatformClient(http, "github.com"), handler);
    }

    private static string ThreadsPage(bool hasNext, string cursor, string nodes) => $$"""
        { "data": { "repository": { "pullRequest": { "reviewThreads": {
          "pageInfo": { "hasNextPage": {{(hasNext ? "true" : "false")}}, "endCursor": "{{cursor}}" },
          "nodes": [ {{nodes}} ] } } } } }
        """;

    private const string BotThread = """
        { "id": "PRRT_1", "isResolved": false, "isOutdated": false, "path": "src/a.cs", "line": 12,
          "comments": { "nodes": [
            { "databaseId": 101, "body": "null check", "createdAt": "2026-11-01T00:00:00Z", "authorAssociation": "NONE",
              "author": { "__typename": "Bot", "login": "coderabbitai" } } ] } }
        """;

    private const string HumanThread = """
        { "id": "PRRT_2", "isResolved": true, "isOutdated": true, "path": "src/b.cs", "line": null,
          "comments": { "nodes": [
            { "databaseId": 202, "body": "rename", "createdAt": "2026-11-02T00:00:00Z", "authorAssociation": "MEMBER",
              "author": { "__typename": "User", "login": "alice" } } ] } }
        """;

    [Test]
    public async Task ListReviewThreads_reads_every_page_and_maps_flags_and_authors()
    {
        var (client, handler) = Build();
        handler.EnqueueJson(HttpMethod.Post, $"{Api}/graphql", HttpStatusCode.OK, ThreadsPage(true, "c1", BotThread));
        handler.EnqueueJson(HttpMethod.Post, $"{Api}/graphql", HttpStatusCode.OK, ThreadsPage(false, "c2", HumanThread));

        var result = await client.ListReviewThreadsAsync("o", "r", "7");

        var threads = ((PlatformResult<IReadOnlyList<ReviewThread>>.Ok)result).Value;
        threads.Should().HaveCount(2);
        threads[0].Id.Should().Be("PRRT_1");
        threads[0].Path.Should().Be("src/a.cs");
        threads[0].Line.Should().Be(12);
        threads[0].Comments.Single().AuthorLogin.Should().Be("coderabbitai[bot]", "GraphQL bot logins get the REST suffix");
        threads[0].Comments.Single().AuthorIsBot.Should().BeTrue();
        threads[1].IsResolved.Should().BeTrue();
        threads[1].IsOutdated.Should().BeTrue();
        threads[1].Line.Should().BeNull();
        threads[1].Comments.Single().AuthorAssociation.Should().Be("MEMBER");
        handler.Requests[1].Body.Should().Contain("\"after\":\"c1\"");
    }

    [Test]
    public async Task ListReviewThreads_surfaces_graphql_errors_as_failure()
    {
        var (client, handler) = Build();
        handler.EnqueueJson(HttpMethod.Post, $"{Api}/graphql", HttpStatusCode.OK,
            """{ "errors": [ { "message": "boom" } ] }""");

        var result = await client.ListReviewThreadsAsync("o", "r", "7");

        result.Should().BeOfType<PlatformResult<IReadOnlyList<ReviewThread>>.Failed>();
    }

    [Test]
    public async Task ReplyToReviewThread_posts_the_reply_mutation()
    {
        var (client, handler) = Build();
        handler.EnqueueJson(HttpMethod.Post, $"{Api}/graphql", HttpStatusCode.OK,
            """{ "data": { "addPullRequestReviewThreadReply": { "comment": { "databaseId": 9, "body": "Fixed", "createdAt": "2026-11-03T00:00:00Z", "author": { "login": "tamma" } } } } }""");

        var result = await client.ReplyToReviewThreadAsync("o", "r", "7", "PRRT_1", "Fixed");

        result.GetValueOrDefault()!.Id.Should().Be("9");
        handler.Requests.Single().Body.Should().Contain("addPullRequestReviewThreadReply").And.Contain("PRRT_1");
    }

    [Test]
    public async Task ResolveReviewThread_posts_the_resolve_mutation()
    {
        var (client, handler) = Build();
        handler.EnqueueJson(HttpMethod.Post, $"{Api}/graphql", HttpStatusCode.OK,
            """{ "data": { "resolveReviewThread": { "thread": { "id": "PRRT_1", "isResolved": true } } } }""");

        var result = await client.ResolveReviewThreadAsync("o", "r", "7", "PRRT_1");

        result.GetValueOrDefault().Should().BeTrue();
        handler.Requests.Single().Body.Should().Contain("resolveReviewThread");
    }

    [Test]
    public async Task ListPullRequestReviews_maps_states()
    {
        var (client, handler) = Build();
        handler.EnqueueJson(HttpMethod.Get, $"{Api}/repos/o/r/pulls/7/reviews?per_page=100&page=1", HttpStatusCode.OK,
            """
            [ { "user": { "login": "alice", "type": "User" }, "state": "CHANGES_REQUESTED", "submitted_at": "2026-11-01T00:00:00Z" },
              { "user": { "login": "copilot[bot]", "type": "Bot" }, "state": "COMMENTED", "submitted_at": "2026-11-02T00:00:00Z" } ]
            """);

        var result = await client.ListPullRequestReviewsAsync("o", "r", "7");

        var reviews = result.GetValueOrDefault()!;
        reviews[0].State.Should().Be(PullRequestReviewStates.ChangesRequested);
        reviews[0].AuthorIsBot.Should().BeFalse();
        reviews[1].AuthorIsBot.Should().BeTrue();
        reviews[1].State.Should().Be(PullRequestReviewStates.Commented);
    }
}
