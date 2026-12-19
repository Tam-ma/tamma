using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Text;

namespace Tamma.Core.Tests.Text;

/// <summary>
/// When a provider's limit error says its usage comes back (port of tamma-desktop
/// <c>limits::reset_from_text</c>), so the chat and the provider list can say "out of usage
/// until …". The SaaS runs its tools on servers kept in UTC, so a time with no zone is UTC.
/// </summary>
[TestFixture]
public class ProviderResetTests
{
    // Thursday 17 Dec 2026, 10:00 UTC.
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0, int year = 2026) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static IEnumerable<TestCaseData> Resets()
    {
        yield return new TestCaseData("Claude AI usage limit reached|1797620400", Utc(12, 18, 19)).SetName("Claude Code's epoch suffix");
        yield return new TestCaseData("Claude AI usage limit reached|1797620400000", Utc(12, 18, 19)).SetName("an epoch in milliseconds");
        yield return new TestCaseData("Usage limit reached. Resets at 2026-12-18T19:00:00Z.", Utc(12, 18, 19)).SetName("an ISO time in UTC");
        yield return new TestCaseData("Weekly limit reached, resets at 2026-12-18 21:00 +02:00", Utc(12, 18, 19)).SetName("an ISO time with an offset");
        yield return new TestCaseData("Weekly limit reached, resets at 2026-12-18 19:00", Utc(12, 18, 19)).SetName("an ISO time with no zone is UTC");
        yield return new TestCaseData("You've hit your usage limit. Try again at Dec 18th, 2026 2:00 PM EST.", Utc(12, 18, 19)).SetName("a named date with a year and a zone");
        yield return new TestCaseData("You've hit your limit · resets Dec 18, 2pm (America/New_York)", Utc(12, 18, 19)).SetName("a named date with no year in a named zone");
        yield return new TestCaseData("RESOURCE_EXHAUSTED (code 429): Individual quota reached. Resets in 20h44m38s.", Now.AddHours(20).AddMinutes(44).AddSeconds(38)).SetName("a compact wait");
        yield return new TestCaseData("You've hit your usage limit. Upgrade to Pro or try again in 2 days 4 hours.", Now.AddHours(52)).SetName("a spaced wait in days and hours");
        yield return new TestCaseData("Quota exceeded. Please retry after 86400 seconds.", Now.AddDays(1)).SetName("a wait in seconds");
        yield return new TestCaseData("5-hour limit reached ∙ resets 3pm", Utc(12, 17, 15)).SetName("a clock time later today");
        yield return new TestCaseData("5-hour limit reached ∙ resets 9:30am (UTC)", Utc(12, 18, 9, 30)).SetName("a clock time already past today is tomorrow");
        yield return new TestCaseData("Weekly limit reached, resets at 2026-12-18 19:00 ESTimated", Utc(12, 18, 19)).SetName("a zone name is a whole word");
        yield return new TestCaseData("Monthly limit reached. Resets at 2027-01-17T10:00:00Z.", Utc(1, 17, 10, year: 2027)).SetName("up to 31 days ahead");
    }

    [TestCaseSource(nameof(Resets))]
    public void A_reset_time_the_error_carries_is_read(string text, DateTimeOffset expected)
        => ProviderReset.From(text, Now).Should().Be(expected);

    [TestCase("Your credit balance is too low to access the Anthropic API. Please go to Plans & Billing to upgrade or purchase credits.")]
    [TestCase("{\"error\":{\"type\":\"insufficient_quota\",\"message\":\"You exceeded your current quota, please check your plan and billing details.\"}}")]
    [TestCase("Your quota will reset in the next billing cycle.")]
    [TestCase("Usage limit reached. Resets at 2026-12-16T19:00:00Z.")]
    [TestCase("Usage limit reached|1600000000")]
    [TestCase("Released 2026-12-18 19:00, see notes")]
    [TestCase("Usage limit reached, resets at 2026-12-18 19:00 -2000")]
    [TestCase("Usage limit reached, resets at 2026-12-18 19:00 +9999")]
    [TestCase("Usage limit reached, resets at 2026-12-18 19:00 +1430")]
    [TestCase("You've hit your limit · resets Dec 18, 2pm (Mars/Olympus)")]
    [TestCase("Usage limit reached, resets at 2026-12-18 19:00 (Mars/Olympus)")]
    [TestCase("Usage limit reached. Resets at 2200-01-01T00:00:00Z.")]
    [TestCase("Usage limit reached. Resets at 2027-01-18T10:00:01Z.")]
    [TestCase("Quota exceeded. Please retry after 9999999 seconds.")]
    [TestCase("")]
    [TestCase(null)]
    public void An_error_with_no_future_reset_time_or_one_it_cant_read_gives_none(string? text)
        => ProviderReset.From(text, Now).Should().BeNull();
}
