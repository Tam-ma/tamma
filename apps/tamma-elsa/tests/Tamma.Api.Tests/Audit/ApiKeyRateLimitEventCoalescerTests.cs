using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Audit;

namespace Tamma.Api.Tests.Audit;

/// <summary>Issue #439 — at most one rate-limit event per key per minute,
/// carrying every refusal counted since the previous one.</summary>
[TestFixture]
public class ApiKeyRateLimitEventCoalescerTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public void FirstRefusalEmits_ThenHoldsUntilWindowPasses_ThenReportsHeldCount()
    {
        var time = new ManualTime();
        var sut = new ApiKeyRateLimitEventCoalescer(time);
        var key = Guid.NewGuid();

        sut.RecordRefusal(key).Should().Be(1);
        sut.RecordRefusal(key).Should().BeNull();
        sut.RecordRefusal(key).Should().BeNull();

        time.Now += TimeSpan.FromSeconds(59);
        sut.RecordRefusal(key).Should().BeNull();

        time.Now += TimeSpan.FromSeconds(1);
        sut.RecordRefusal(key).Should().Be(4, "three held refusals plus this one");
        sut.RecordRefusal(key).Should().BeNull();
    }

    [Test]
    public void KeysAreIndependent()
    {
        var sut = new ApiKeyRateLimitEventCoalescer(new ManualTime());
        sut.RecordRefusal(Guid.NewGuid()).Should().Be(1);
        sut.RecordRefusal(Guid.NewGuid()).Should().Be(1);
    }
}
