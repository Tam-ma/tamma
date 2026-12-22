using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents;
using Tamma.Core.StatusAnswer;
using Tamma.Core.Tracking;

namespace Tamma.Core.Tests.StatusAnswer;

[TestFixture]
public sealed class StatusAnswerWordsTests
{
    private static IEnumerable<Func<bool, string>> Codes() =>
        Enum.GetValues<WorkItemStatus>().Select(s => (Func<bool, string>)(ar => StatusAnswerWords.State(s.ToWire(), ar)))
            .Concat(new[] { "awaiting_approval", "awaiting_answer", "awaiting_review", "suspended", "faulted", "escalated", "superseded" }
                .Select(s => (Func<bool, string>)(ar => StatusAnswerWords.State(s, ar))))
            .Concat(Enum.GetValues<AgentRole>().Select(r => (Func<bool, string>)(ar => StatusAnswerWords.Who(r.ToWire(), ar))))
            .Concat(Enum.GetValues<DocumentTypeKey>().Select(d => (Func<bool, string>)(ar => StatusAnswerWords.Document(d.ToWire(), ar))))
            .Concat(Enum.GetValues<WorkItemKind>().Select(k => (Func<bool, string>)(ar => StatusAnswerWords.Kind(k.ToWire(), ar))));

    [Test]
    public void Every_code_has_words_in_both_languages()
    {
        foreach (var code in Codes())
        {
            code(false).Should().NotBeEmpty().And.NotContainAny("_", "-");
            code(true).Should().MatchRegex("^[\\u0600-\\u06ff ]+$", $"'{code(false)}' needs Arabic words");
        }
    }

    [TestCase("completed", "Completed", "مكتمل")]
    [TestCase("failed", "Failed", "فشل")]
    [TestCase("faulted", "Failed", "فشل")]
    [TestCase("cancelled", "Cancelled", "ملغى")]
    [TestCase("rejected", "Rejected", "مرفوض")]
    [TestCase("waiting", "Waiting", "بالانتظار")]
    [TestCase("awaiting_review", "Waiting for review", "بانتظار المراجعة")]
    [TestCase("awaiting_approval", "Waiting for approval", "بانتظار الموافقة")]
    [TestCase("awaiting_answer", "Waiting for an answer", "بانتظار إجابة")]
    public void The_states_people_act_on_have_exactly_these_words(string state, string english, string arabic)
    {
        StatusAnswerWords.State(state, arabic: false).Should().Be(english);
        StatusAnswerWords.State(state, arabic: true).Should().Be(arabic);
    }

    [TestCase("awaiting_review", "reviewer", "Waiting for review")]
    [TestCase("awaiting_approval", "owner", "Waiting for approval from the owner")]
    [TestCase("waiting", "tenant_admin", "Waiting on an admin")]
    [TestCase("suspended", null, "Paused")]
    [TestCase("needs_rework", null, "Needs rework")]
    [TestCase("failed", "Sam", "Failed, waiting on Sam")]
    public void A_state_and_who_it_waits_on_are_said_once(string state, string? who, string expected) =>
        StatusAnswerWords.Status(state, who, arabic: false).Should().Be(expected);

    [TestCase("CODE.GENERATED.SUCCESS", "Code generated")]
    [TestCase("AGENT_RUN.QUESTION.ASKED", "Agent run question asked")]
    public void An_event_type_is_said_in_words(string type, string expected) => StatusAnswerWords.EventName(type).Should().Be(expected);

    [Test]
    public void Text_a_person_wrote_stays_as_it_is()
    {
        foreach (var text in new[] { "TAM-42", "all checks passed", "acme/shop#43", "Use blue_green here" })
            StatusAnswerWords.Text(text).Should().Be(text);
        StatusAnswerWords.Text("max-iterations-reached").Should().Be("Max iterations reached");
    }
}
