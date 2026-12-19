using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Status;

namespace Tamma.Core.Tests.Status;

/// <summary>The SaaS equivalent of Desktop's <c>desktop_link</c>: every local source gets a full link.</summary>
[TestFixture]
public sealed class StatusLinkBuilderTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Test]
    public void Links_are_absolute_when_a_public_base_url_is_configured()
    {
        var b = new StatusLinkBuilder("https://tamma.example/", Tenant);
        b.Task(Guid.Parse("22222222-2222-2222-2222-222222222222"))
            .Should().Be("https://tamma.example/api/tasks/22222222-2222-2222-2222-222222222222");
        b.Conversation(Guid.Parse("33333333-3333-3333-3333-333333333333"))
            .Should().Be("https://tamma.example/api/chat/conversations/33333333-3333-3333-3333-333333333333");
        b.Run("a b/c").Should().Be("https://tamma.example/api/v1/runs/a%20b%2Fc");
        b.Event("CI.BUILD_STATUS_READ.SUCCESS", 42)
            .Should().Be($"https://tamma.example/api/v1/orgs/{Tenant}/audit?action=CI.BUILD_STATUS_READ.SUCCESS&cursor=43");
        b.Inbox().Should().Be("https://tamma.example/tasks");
    }

    [Test]
    public void Without_a_base_url_links_stay_rooted_paths_and_say_so()
    {
        var b = new StatusLinkBuilder(null, Tenant);
        b.IsAbsolute.Should().BeFalse();
        b.Task(Guid.Empty).Should().StartWith("/api/tasks/");
        new StatusLinkBuilder("not a url", Tenant).IsAbsolute.Should().BeFalse();
        new StatusLinkBuilder("ftp://x", Tenant).IsAbsolute.Should().BeFalse();
    }

    [Test]
    public void Link_segments_are_escaped_so_a_crafted_id_cannot_break_out_of_the_path()
    {
        var b = new StatusLinkBuilder("https://tamma.example", Tenant);
        b.Run("../../admin?x=1#frag").Should().Be("https://tamma.example/api/v1/runs/..%2F..%2Fadmin%3Fx%3D1%23frag");
        b.Run("..").Should().Be("https://tamma.example/api/v1/runs/%2E%2E");
        b.Event("A.B.C\n\r", 1).Should().NotContain("\n").And.NotContain("\r");
    }
}
