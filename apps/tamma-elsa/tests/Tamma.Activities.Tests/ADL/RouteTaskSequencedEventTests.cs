using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;

namespace Tamma.Activities.Tests.ADL;

[TestFixture]
public class RouteTaskSequencedEventTests
{
    [Test]
    public void The_order_is_carried_as_a_list_even_with_commas_in_ids()
    {
        var evt = EmitRouteEventActivity.BuildTammaEvent(
            RouteEvents.TaskSequenced, 7, "acme/web", Guid.NewGuid(),
            taskOrder: """["T1, setup","T2"]""");

        evt.EventType.Should().Be("ROUTE.TASK.SEQUENCED");
        evt.Status.Should().Be("success");
        ((IEnumerable<string>)evt.Data["taskOrder"]!).Should().Equal("T1, setup", "T2");
    }

    [Test]
    public void An_empty_or_unreadable_order_is_an_empty_list()
    {
        var evt = EmitRouteEventActivity.BuildTammaEvent(RouteEvents.TaskSequenced, 7, "acme/web", null, taskOrder: "nope");
        ((IEnumerable<string>)evt.Data["taskOrder"]!).Should().BeEmpty();
    }

    [Test]
    public void Other_route_events_carry_no_order()
        => EmitRouteEventActivity.BuildTammaEvent(RouteEvents.TaskDispatched, 7, "acme/web", null)
            .Data.Should().NotContainKey("taskOrder");
}
