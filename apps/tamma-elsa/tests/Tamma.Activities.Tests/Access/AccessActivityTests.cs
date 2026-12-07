using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Access;
using Tamma.Core.Access;

namespace Tamma.Activities.Tests.Access;

[TestFixture]
public class AccessActivityTests
{
    [Test]
    public void BookmarkName_FoldsTheTenantIn()
    {
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        WaitForAccessApprovalActivity.BookmarkName(a, "req1")
            .Should().StartWith("access-approval-")
            .And.NotBe(WaitForAccessApprovalActivity.BookmarkName(b, "req1"));
        WaitForAccessApprovalActivity.BookmarkName(a, "req1").Should().Be(WaitForAccessApprovalActivity.BookmarkName(a, "req1"));
    }

    [Test]
    public void Event_TagsTheRequest_AndMarksFailures()
    {
        var tenant = Guid.NewGuid();
        var ok = EmitAccessEventActivity.BuildTammaEvent(ServerAccessEvents.Closed, 7, "acme/web", "", "req1", tenant,
            new Dictionary<string, object?> { ["summaryDropped"] = false });
        ok.Status.Should().Be("success");
        ok.Tags["environment"].Should().Be("prod", "an unlabelled environment is prod");
        ok.Tags["requestId"].Should().Be("req1");
        ok.Tags["tenantId"].Should().Be(tenant.ToString("D"));

        EmitAccessEventActivity.BuildTammaEvent(UserDataAccessEvents.RevokeFailed, 7, "acme/web", "prod", "req1", null, null)
            .Status.Should().Be("error");
    }

    [Test]
    public void ParseData_IsNullWhenMalformed()
    {
        EmitAccessEventActivity.ParseData("{nope").Should().BeNull();
        EmitAccessEventActivity.ParseData("{\"count\":2}")!.Should().ContainKey("count");
    }
}
