using Elsa.Workflows.Activities.Flowchart.Models;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.ADL.Models;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// No synthetic evidence and no silent dispatch failures: missing intake configuration is a
/// failure (not invented candidates), detached children report scheduled / failed-to-start
/// with stable keys, and ReviewFix verifies each round and loops within its retry budget.
/// </summary>
[TestFixture]
public class DispatchAndVerificationTests
{
    // ── Intake configuration ──────────────────────────────────────────

    [Test]
    public void MissingIntakeConfiguration_IsAnError_NotInventedCandidates()
    {
        SelectWorkItemActivity.IntakeNotConfiguredError(hasEndpoint: false, hasClient: true).Should().NotBeNull();
        SelectWorkItemActivity.IntakeNotConfiguredError(hasEndpoint: true, hasClient: false).Should().NotBeNull();
        SelectWorkItemActivity.IntakeNotConfiguredError(hasEndpoint: true, hasClient: true).Should().BeNull();
    }

    // ── Detached dispatch ─────────────────────────────────────────────

    [Test]
    public void CycleKey_IsStableForAWorkItem_AndDistinctAcrossItemsAndTenants()
    {
        var t = Guid.NewGuid();
        DetachedDispatch.CycleKey(t, "Acme/Widgets", 7).Should().Be(DetachedDispatch.CycleKey(t, "acme/widgets", 7));
        DetachedDispatch.CycleKey(t, "acme/widgets", 7).Should().NotBe(DetachedDispatch.CycleKey(t, "acme/widgets", 8));
        DetachedDispatch.CycleKey(t, "acme/widgets", 7).Should().NotBe(DetachedDispatch.CycleKey(Guid.NewGuid(), "acme/widgets", 7));
    }

    // ── ReviewFix verification ────────────────────────────────────────

    private static string Analysis(params (string File, string Category)[] items) =>
        System.Text.Json.JsonSerializer.Serialize(new ReviewAnalysisResult
        {
            HasActionableComments = true,
            FixItems = items.Select(i => new ReviewFixItem { FilePath = i.File, Comment = $"fix {i.File}", Category = i.Category }).ToList(),
        });

    [Test]
    public void Verification_ReturnsTheCommentsNoFixCovered()
    {
        var analysis = Analysis(("src/a.cs", "bug"), ("src/b.cs", "style"), ("src/c.cs", "praise"));
        var partial = new ReviewFixResult { Success = true, FilesFixed = { "src/a.cs" } };

        ReviewFixVerification.Unaddressed(analysis, partial).Select(i => i.FilePath).Should().Equal("src/b.cs");
        ReviewFixVerification.Unaddressed(analysis, new ReviewFixResult { Success = true, FilesFixed = { "./src/a.cs", "src/b.cs" } })
            .Should().BeEmpty();
        ReviewFixVerification.Unaddressed(analysis, null).Should().HaveCount(2, "no fix result addresses nothing");
        ReviewFixVerification.Unaddressed(analysis, new ReviewFixResult { Success = false, FilesFixed = { "src/a.cs", "src/b.cs" } })
            .Should().HaveCount(2, "a failed fix result is not evidence");
    }

    [Test]
    public void Verification_IsPerComment_NotPerFile()
    {
        var analysis = System.Text.Json.JsonSerializer.Serialize(new ReviewAnalysisResult
        {
            HasActionableComments = true,
            FixItems =
            {
                new ReviewFixItem { FilePath = "src/a.cs", Line = 3, Comment = "null check", Category = "bug" },
                new ReviewFixItem { FilePath = "src/a.cs", Line = 40, Comment = "off by one", Category = "bug" },
            },
        });
        var oneFix = new ReviewFixResult
        {
            Success = true, FilesFixed = { "src/a.cs" },
            FixDescriptions = { new ReviewFixDescription { FilePath = "src/a.cs", Line = 3, FixApplied = "added check" } },
        };
        ReviewFixVerification.Unaddressed(analysis, oneFix).Select(i => i.Line).Should().Equal(new int?[] { 40 },
            "one fix in a file does not clear every comment on it");
    }

    [Test]
    public void Narrow_KeepsOnlyTheRemainingComments()
    {
        var analysis = Analysis(("src/a.cs", "bug"), ("src/b.cs", "bug"));
        var remaining = ReviewFixVerification.Unaddressed(analysis, new ReviewFixResult { Success = true, FilesFixed = { "src/a.cs" } });
        var narrowed = ReviewFixVerification.Narrow(analysis, remaining);
        ReviewFixVerification.Unaddressed(narrowed, null).Select(i => i.FilePath).Should().Equal("src/b.cs");
    }

    [Test]
    public void ReviewFix_VerifiesEachRound_AndLoopsBackWithinTheRetryBudget()
    {
        var g = new FlowGraph(new ReviewFixWorkflow());
        g.HasEdge("UpdateCodeIndex", "OutputSuccess").Should().BeFalse("success needs verification first");
        g.HasEdge("UpdateCodeIndex", "VerifyFixes").Should().BeTrue();
        g.HasEdge("VerifyFixes", "EmitVerified", "True").Should().BeTrue();
        g.HasEdge("EmitVerified", "OutputSuccess").Should().BeTrue();
        g.HasEdge("VerifyFixes", "EmitVerifyFailed", "False").Should().BeTrue();
        g.HasEdge("NarrowToRemaining", "IncrementIteration").Should().BeTrue("the verification back-edge");
        g.HasEdge("MaxIterations", "EmitEscalated", "True").Should().BeTrue("the existing budget still bounds it");
        ReviewFixWorkflow.MaxIterations.Should().Be(3);

        // Elsa only accepts a loop whose target lies on every path to its source; otherwise
        // it faults at run time ("Invalid backward connection").
        var fc = g.Flowchart;
        var graph = new Elsa.Workflows.Activities.Flowchart.Models.FlowGraph(fc.Connections, fc.Start);
        var backEdge = fc.Connections.Single(c => c.Source.Activity.Id == "NarrowToRemaining");
        graph.IsBackwardConnection(backEdge, out var valid).Should().BeTrue();
        valid.Should().BeTrue("the back-edge target must dominate its source");
    }
}
