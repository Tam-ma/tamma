using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-19 — the pure helper behind <c>threat-model</c>. Every function is total and fails
/// closed: a missing or unreadable body gives the empty value, never a throw.
/// </summary>
[TestFixture]
public class ThreatModelBindingHelperTests
{
    private const string Design = """{"summary":"Queue the export","recommendation":"queue"}""";

    private const string OpenHighRisk = """
        {"assets":[{"id":"A1","name":"tokens"},{"id":"A2","name":"export"}],
         "threats":[
           {"id":"T1","assetRef":"A1","category":"information-disclosure","description":"d","mitigation":"stripped","residualRisk":"low"},
           {"id":"T2","assetRef":"A2","category":"elevation-of-privilege","description":"d","mitigation":"handler only","residualRisk":"high"},
           {"id":"T3","assetRef":"A2","category":"tampering","description":"d","mitigation":"none","residualRisk":"critical"}],
         "escalation":"T2 and T3 go to the security owner."}
        """;

    private const string AllMitigated = """
        {"assets":[{"id":"A1","name":"tokens"}],
         "threats":[{"id":"T1","assetRef":"A1","category":"spoofing","description":"d","mitigation":"signed links","residualRisk":"medium"}]}
        """;

    [Test]
    public void ContextFindings_LabelsTheDesign()
        => ThreatModelBindingHelper.BuildContextFindings(Design).Should().Be("## Accepted Design\n" + Design);

    [TestCase(null)]
    [TestCase("  ")]
    [TestCase("{}")]
    [TestCase("null")]
    public void ContextFindings_IsEmpty_WhenNoDesignWasAccepted(string? design)
        => ThreatModelBindingHelper.BuildContextFindings(design).Should().BeEmpty();

    [TestCase(null, "")]
    [TestCase("{}", "")]
    [TestCase(" {\"tasks\":[]} ", "{\"tasks\":[]}")]
    public void PlanForTemplate_PassesTheAcceptedPlan_OrNothing(string? plan, string expected)
        => ThreatModelBindingHelper.PlanForTemplate(plan).Should().Be(expected);

    [TestCase("plan-1", "design-1", "plan-1")]
    [TestCase("", "design-1", "design-1")]
    [TestCase(null, null, "")]
    public void Parent_IsThePlan_ElseTheDesign(string? plan, string? design, string expected)
        => ThreatModelBindingHelper.ChooseParentDocumentId(plan, design).Should().Be(expected);

    [Test]
    public void OpenHighRisk_ListsTheThreatsOnlyAPersonMayAccept()
    {
        ThreatModelBindingHelper.OpenHighRiskThreatIds(OpenHighRisk).Should().Equal("T2", "T3");
        ThreatModelBindingHelper.OpenHighRiskThreatIds(AllMitigated).Should().BeEmpty();
    }

    [TestCase(null)]
    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("{}")]
    public void Counts_AreZero_WhenTheBodyIsUnreadable(string? body)
    {
        ThreatModelBindingHelper.CountThreats(body).Should().Be(0);
        ThreatModelBindingHelper.OpenHighRiskThreatIds(body).Should().BeEmpty();
        ThreatModelBindingHelper.ProjectThreatModel(body).Should().Be("{}");
    }

    [Test]
    public void DraftedData_CarriesTheConsumedIds_AndTheCounts()
    {
        using var doc = JsonDocument.Parse(ThreatModelBindingHelper.BuildDraftedDataJson("plan-1", "", OpenHighRisk));
        var root = doc.RootElement;
        root.GetProperty("consumedDocumentIds").GetProperty("plan").GetString().Should().Be("plan-1");
        root.GetProperty("consumedDocumentIds").TryGetProperty("design", out _).Should().BeFalse();
        root.GetProperty("threatCount").GetInt32().Should().Be(3);
        root.GetProperty("openHighRiskCount").GetInt32().Should().Be(2);
    }

    [Test]
    public void AcceptedData_NamesTheOpenThreats()
    {
        using var doc = JsonDocument.Parse(ThreatModelBindingHelper.BuildAcceptedDataJson(OpenHighRisk));
        doc.RootElement.GetProperty("openHighRiskCount").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("openHighRiskThreatIds").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("T2", "T3");
    }

    [Test]
    public void ReadableBodies_AreMarkedReadable_InBothEvents()
    {
        foreach (var json in new[]
                 {
                     ThreatModelBindingHelper.BuildDraftedDataJson("plan-1", "", OpenHighRisk),
                     ThreatModelBindingHelper.BuildAcceptedDataJson(AllMitigated),
                 })
        {
            using var doc = JsonDocument.Parse(json);
            doc.RootElement.GetProperty("unreadable").GetBoolean().Should().BeFalse();
            doc.RootElement.TryGetProperty("unreadableReason", out _).Should().BeFalse();
        }
    }

    // An unreadable body has no open threats to list, but that must not read as "all mitigated":
    // both events say the body could not be evaluated, and why.
    [TestCase(null, "no body")]
    [TestCase("not json", "not a JSON object")]
    [TestCase("{}", "no threat list")]
    [TestCase("""{"threats":[{"id":"T1","residualRisk":"severe","mitigation":"m"}]}""", "residual risk 'severe'")]
    public void UnreadableBodies_AreFlagged_InBothEvents(string? body, string reasonPart)
    {
        foreach (var json in new[]
                 {
                     ThreatModelBindingHelper.BuildDraftedDataJson("plan-1", "", body),
                     ThreatModelBindingHelper.BuildAcceptedDataJson(body),
                 })
        {
            using var doc = JsonDocument.Parse(json);
            doc.RootElement.GetProperty("unreadable").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("unreadableReason").GetString().Should().Contain(reasonPart);
            doc.RootElement.GetProperty("openHighRiskCount").GetInt32().Should().Be(0);
        }
    }

    [Test]
    public void ReadFailure_NamesEachFailedRead_AndAbsenceIsNotAFailure()
    {
        ThreatModelBindingHelper.DescribeReadFailure(false, null, false, null).Should().BeEmpty();

        var both = ThreatModelBindingHelper.DescribeReadFailure(true, "timeout", true, null);
        both.Should().Contain("The accepted plan could not be read (timeout).")
            .And.Contain("The accepted design could not be read (unknown read error).")
            .And.EndWith("No threat model was written.");
    }
}
