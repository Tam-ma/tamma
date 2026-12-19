using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Status;

namespace Tamma.Core.Tests.Status;

/// <summary>The SaaS equivalent of Desktop's <c>desktop_link</c>: every source gets a full dashboard link.</summary>
[TestFixture]
public sealed class StatusLinkBuilderTests
{
    private static readonly Guid Session = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Conversation = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Test]
    public void Links_are_absolute_dashboard_pages_when_a_dashboard_url_is_configured()
    {
        var b = new StatusLinkBuilder("https://dash.example/");
        b.IsAbsolute.Should().BeTrue();
        b.Task(Session).Should().Be("https://dash.example/tasks?session=22222222-2222-2222-2222-222222222222");
        b.Conversation(Conversation).Should().Be("https://dash.example/chat?conversation=33333333-3333-3333-3333-333333333333");
        b.Event(42).Should().Be("https://dash.example/events/42");
    }

    [Test]
    public void No_link_is_a_json_api_route()
    {
        var b = new StatusLinkBuilder("https://dash.example");
        foreach (var link in new[] { b.Task(Session), b.Conversation(Conversation), b.Event(7) })
            link.Should().NotContain("/api/", "an API route answers a browser with 401 or JSON, not a page");
    }

    [Test]
    public void Without_a_dashboard_url_links_are_rooted_dashboard_paths()
    {
        var b = new StatusLinkBuilder(null);
        b.IsAbsolute.Should().BeFalse();
        b.Event(42).Should().Be("/events/42");
        b.Task(Session).Should().StartWith("/tasks?session=");
        b.Conversation(Conversation).Should().StartWith("/chat?conversation=");
        new StatusLinkBuilder("not a url").IsAbsolute.Should().BeFalse();
        new StatusLinkBuilder("ftp://x").IsAbsolute.Should().BeFalse();
        new StatusLinkBuilder("javascript:alert(1)").IsAbsolute.Should().BeFalse();
    }

    [Test]
    public void A_path_in_the_configured_base_is_kept_and_a_query_or_fragment_in_it_is_dropped()
    {
        new StatusLinkBuilder("https://dash.example/app/").Event(1).Should().Be("https://dash.example/app/events/1");
        new StatusLinkBuilder("https://dash.example?x=1#f").Event(1).Should().Be("https://dash.example/events/1");
    }

    [Test]
    public void An_event_link_needs_a_positive_sequence_and_ids_are_typed_so_nothing_can_be_injected()
    {
        var b = new StatusLinkBuilder(null);
        var act = () => b.Event(0);
        act.Should().Throw<ArgumentOutOfRangeException>();
        // Task and conversation take a Guid, so only 36 hex-and-dash characters can reach the URL.
        b.Task(Guid.Empty).Should().MatchRegex(@"^/tasks\?session=[0-9a-f\-]{36}$");
    }

    [Test]
    public void Every_emitted_link_kind_is_declared_in_the_route_contract()
    {
        StatusLinkBuilder.DashboardRoutePatterns.Should().BeEquivalentTo("/tasks", "/chat", "/events/:sequence");
    }
}
