using FluentAssertions;
using NUnit.Framework;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Platforms.Abstractions.Tests;

[TestFixture]
public class IssueLinksTests
{
    [Test]
    public void No_links_leaves_the_body_alone()
        => IssueLinks.BodyFor(new CreateIssueRequest("o", "r", "t", "body")).Should().Be("body");

    [Test]
    public void Parent_and_blockers_are_appended()
        => IssueLinks.BodyFor(new CreateIssueRequest("o", "r", "t", "body", ParentNumber: "12", BlockedBy: new[] { "13", "#14", "13" }))
            .Should().Be("body\n\n---\nPart of #12\nBlocked by #13, #14");
}
