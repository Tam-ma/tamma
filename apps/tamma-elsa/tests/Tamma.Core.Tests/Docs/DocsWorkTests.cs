using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Docs;

namespace Tamma.Core.Tests.Docs;

[TestFixture]
public class DocsWorkTests
{
    [TestCase("user", "write-user-docs")]
    [TestCase("API", "write-api-docs")]
    [TestCase("runbook", "write-runbook")]
    [TestCase("release-notes", "write-user-docs")]
    [TestCase(null, "write-user-docs")]
    public void WriteActionFor_MapsDocTypeToATechWriterAction(string? docType, string action)
        => DocsWork.WriteActionFor(docType).Should().Be(action);

    [Test]
    public void ReadDocType_ReadsTheTaskField()
    {
        DocsWork.ReadDocType("""{"id":"T4","kind":"docs","docType":"api"}""").Should().Be("api");
        DocsWork.ReadDocType("""{"id":"T4"}""").Should().BeNull();
        DocsWork.ReadDocType("not json").Should().BeNull();
    }

    [Test]
    public void Next_AllowsOneRevision_ThenAPerson()
    {
        DocsWork.Next(0, DocsWork.Verdict.Approve).Should().Be(DocsWork.Step.NotNeeded);
        DocsWork.Next(1, DocsWork.Verdict.Approve).Should().Be(DocsWork.Step.Approved);
        DocsWork.Next(0, DocsWork.Verdict.Changes).Should().Be(DocsWork.Step.Write);
        DocsWork.Next(1, DocsWork.Verdict.Changes).Should().Be(DocsWork.Step.Write);
        DocsWork.Next(2, DocsWork.Verdict.Changes).Should().Be(DocsWork.Step.NeedsHuman);
        DocsWork.Next(1, DocsWork.Verdict.None).Should().Be(DocsWork.Step.Failed);
        DocsWork.Next(0, DocsWork.Verdict.None).Should().Be(DocsWork.Step.Failed);
    }

    [Test]
    public void ReadVerdict_IsFailClosed()
    {
        DocsWork.ReadVerdict(true, "approve").Should().Be(DocsWork.Verdict.Approve);
        DocsWork.ReadVerdict(true, "request_changes").Should().Be(DocsWork.Verdict.Changes);
        DocsWork.ReadVerdict(true, "comment").Should().Be(DocsWork.Verdict.None);
        DocsWork.ReadVerdict(false, "approve").Should().Be(DocsWork.Verdict.None);
    }

    [Test]
    public void ReviewEventType_TheFirstImpactReviewIsTheImpactCheck()
    {
        DocsWork.ReviewEventType(DocsWork.ModeImpact, 0, DocsWork.Verdict.Approve).Should().Be(DocsEvents.ImpactChecked);
        DocsWork.ReviewEventType(DocsWork.ModeImpact, 0, DocsWork.Verdict.Changes).Should().Be(DocsEvents.ImpactChecked);
        DocsWork.ReviewEventType(DocsWork.ModeImpact, 0, DocsWork.Verdict.None).Should().Be(DocsEvents.ImpactUnknown);
        DocsWork.ReviewEventType(DocsWork.ModeImpact, 1, DocsWork.Verdict.Approve).Should().Be(DocsEvents.ReviewApproved);
        DocsWork.ReviewEventType(DocsWork.ModeTask, 1, DocsWork.Verdict.Changes).Should().Be(DocsEvents.ReviewChangesRequested);
        DocsWork.ReviewEventType(DocsWork.ModeTask, 1, DocsWork.Verdict.None).Should().Be(DocsEvents.ReviewFailed);
    }

    [Test]
    public void DocsEvents_FollowTheEventNamePattern()
    {
        foreach (var type in new[]
                 {
                     DocsEvents.TaskStarted, DocsEvents.WrittenSuccess, DocsEvents.WrittenFailed, DocsEvents.ReviewApproved,
                     DocsEvents.ReviewChangesRequested, DocsEvents.ReviewFailed, DocsEvents.ImpactChecked, DocsEvents.ImpactUnknown,
                     DocsEvents.IssueFiled, DocsEvents.IssueFailed, DocsEvents.TaskCompleted,
                 })
            type.Should().MatchRegex("^DOCS\\.[A-Z_]+\\.[A-Z_]+$");
        DocsEvents.IsFailure(DocsEvents.WrittenFailed).Should().BeTrue();
        DocsEvents.IsFailure(DocsEvents.ImpactChecked).Should().BeFalse();
    }

    [Test]
    public void WritePlanJson_CarriesTheTaskAndTheReviewerNotes()
    {
        using var doc = JsonDocument.Parse(DocsWork.WritePlanJson(DocsWork.ModeTask,
            """{"id":"T4","kind":"docs","description":"Update README","docType":"user"}""", "add the new flag"));
        var root = doc.RootElement;
        root.GetProperty("id").GetString().Should().Be("T4");
        root.GetProperty("kind").GetString().Should().Be("docs");
        root.GetProperty("description").GetString().Should().Be("Update README");
        root.GetProperty("reviewNotes").GetString().Should().Be("add the new flag");
        root.GetProperty("where").GetString().Should().Contain("where this project already keeps them");
    }

    [Test]
    public void WritePlanJson_ForAnImpactCheckMakesADocsTask()
    {
        using var doc = JsonDocument.Parse(DocsWork.WritePlanJson(DocsWork.ModeImpact, "", null));
        doc.RootElement.GetProperty("id").GetString().Should().Be("docs-impact");
        doc.RootElement.GetProperty("kind").GetString().Should().Be("docs");
        doc.RootElement.TryGetProperty("reviewNotes", out _).Should().BeFalse();
    }

    [Test]
    public void ReviewNotes_ListsTheSummaryAndEachFinding()
    {
        var notes = DocsWork.ReviewNotes("README is stale",
            """[{"path":"README.md","line":3,"body":"document --dry-run"},{"body":"add a changelog entry"}]""");
        notes.Should().Contain("README is stale");
        notes.Should().Contain("- README.md: document --dry-run");
        notes.Should().Contain("- add a changelog entry");
        DocsWork.ReviewNotes("only summary", "not json").Should().Be("only summary");
    }

    [Test]
    public void ReviewNotes_ReadsTheReviewRunsCommentShape()
    {
        // The collector serializes ReviewVerdictComment(File, Line, Comment, Severity).
        var notes = DocsWork.ReviewNotes("Docs incomplete",
            """[{"File":"README.md","Line":3,"Comment":"Document --dry-run","Severity":"major"}]""");
        notes.Should().Contain("- README.md: Document --dry-run");
    }

    [Test]
    public void UndoneComment_NamesTheIssue_OrSaysNoneWasFiled()
    {
        DocsWork.UndoneComment(DocsWork.Status.NeedsHuman, "still stale", 12)
            .Should().Contain("#12").And.Contain("still stale").And.Contain("does not block the merge");
        DocsWork.UndoneComment(DocsWork.Status.Failed, null, 0)
            .Should().Contain("could not file a docs issue");
    }

    [Test]
    public void IssueDraftJson_IsOneDocumentationIssuePerWorkItem()
    {
        using var doc = JsonDocument.Parse(DocsWork.IssueDraftJson(42, 7, "https://gh/pr/7", DocsWork.Status.NeedsHuman, "still stale", "fix README"));
        var issue = doc.RootElement.EnumerateArray().Single();
        issue.GetProperty("title").GetString().Should().Be("Docs update needed for #42");
        issue.GetProperty("labels").EnumerateArray().Select(l => l.GetString()).Should().Equal(DocsWork.IssueLabel);
        var body = issue.GetProperty("body").GetString();
        body.Should().Contain("#7").And.Contain("needs-human").And.Contain("still stale").And.Contain("fix README");
        body.Should().Contain("not held back");
    }

    [Test]
    public void NeedsIssue_OnlyWhenDocsAreLeftUndone()
    {
        DocsWork.NeedsIssue(DocsWork.Status.NeedsHuman).Should().BeTrue();
        DocsWork.NeedsIssue(DocsWork.Status.Failed).Should().BeTrue();
        DocsWork.NeedsIssue(DocsWork.Status.Approved).Should().BeFalse();
        DocsWork.NeedsIssue(DocsWork.Status.NotNeeded).Should().BeFalse();
    }
}
