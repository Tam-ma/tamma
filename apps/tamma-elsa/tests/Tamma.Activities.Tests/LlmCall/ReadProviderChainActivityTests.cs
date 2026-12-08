using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.LlmCall;

namespace Tamma.Activities.Tests.LlmCall;

[TestFixture]
public class ReadProviderChainActivityTests
{
    [Test]
    public void The_selection_event_records_the_order_and_the_reasons()
    {
        var selection = new ProviderChainSelection(
            "tech_writer", "summarize-changes", "ranked", "fast",
            ["local", "openrouter"],
            [
                new ProviderChainSelectionEntry("local", null, "healthy", "fits fast (offers fast), $0.00/1M tokens"),
                new ProviderChainSelectionEntry("openrouter", null, "half-open", "fits fast (offers balanced), $3.00/1M tokens; half-open"),
            ]);

        var evt = ReadProviderChainActivity.BuildEvent(selection, "t-1");

        evt.EventType.Should().Be("PROVIDER.SELECTION.RANKED");
        evt.Tags!["provider"].Should().Be("local");
        evt.Tags["source"].Should().Be("ranked");
        evt.Tags["tenantId"].Should().Be("t-1");
        evt.Data["requiredTier"].Should().Be("fast");
        var rationale = (List<Dictionary<string, object?>>)evt.Data["rationale"]!;
        rationale.Should().HaveCount(2);
        rationale[1]["reason"].Should().Be("fits fast (offers balanced), $3.00/1M tokens; half-open");
    }
}
