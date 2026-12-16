using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.Review;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-17A — the REAL <see cref="DiffReviewWorkflow"/> dispatching the REAL
/// <see cref="DocumentLifecycleWorkflow"/>; only the model call, the document store's read and (in
/// most cases) the review stage are stubbed.
/// <list type="bullet">
///   <item><description>AC1/AC2: an approving review that keeps a critical issue fails
///     APPROVE_WITH_BLOCKING_ISSUES and is repaired, never downgraded; a review of another change fails
///     SUBJECT_MISMATCH and is repaired.</description></item>
///   <item><description>AC5: the reviewer comes from the acceptance rules — the real review router,
///     single-reviewer and panel workflows run, and changing the configured reviewer role changes the
///     dispatched (role, action) pair.</description></item>
///   <item><description>Fail closed: no diff, no change id, no tenant or a failed context read ends
///     failed, loudly, before any model call.</description></item>
///   <item><description>A re-entry after acceptance reports the accepted review without a model call
///     and without a second verdict event.</description></item>
/// </list>
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class DiffReviewExecutionTests
{
    private const string Tenant = "41174117-4117-4117-4117-411741174117";
    private const string Repository = "acme/shop";
    private const string BaseIssueId = "acme/shop#7";
    private static string ScopedId => Tamma.ElsaServer.Workflows.Helpers.DiffReviewBindingHelper.LifecycleIssueId(Repository, 42, "9f2c1ab", Diff);
    private const string Diff = "diff --git a/src/export.cs b/src/export.cs\n+var sql = \"SELECT * FROM t WHERE id=\" + id;";
    private static readonly Guid CriteriaId = Guid.Parse("0d0d0d0d-4117-4117-4117-000000000001");
    private static readonly Guid AcceptedReviewId = Guid.Parse("0d0d0d0d-4117-4117-4117-000000000002");

    public enum StoreMode
    {
        /// <summary>The issue has accepted acceptance criteria; the review starts fresh.</summary>
        Fresh,
        /// <summary>The acceptance-criteria read throws (the store is down).</summary>
        CriteriaReadFails,
        /// <summary>This change's review was accepted before a crash: the run re-enters at Complete.</summary>
        AlreadyAccepted,
        /// <summary>The position says accepted, but the stored review is gone.</summary>
        AcceptedReviewMissing,
        /// <summary>The position says accepted, but the stored review's body is empty.</summary>
        AcceptedReviewEmpty,
        /// <summary>A review of the diff <see cref="Diff"/> for PR #42 with no commit was accepted.</summary>
        AcceptedWithoutACommit,
        /// <summary>This change's review was approved and accepted, under its commit-and-diff key.</summary>
        ApprovedBefore,
        /// <summary>The position says accepted, but the stored review's "issues" is null.</summary>
        AcceptedWithNullIssues,
        /// <summary>This change's draft was reviewed before a crash: the run re-enters at Accept.</summary>
        PendingAccept,
        /// <summary>The review's own re-entry read throws (the store is down).</summary>
        ReviewReadFails,
        /// <summary>This change's draft was written against <see cref="OldCriteriaId"/> and stored before a
        /// crash, unreviewed: the run re-enters at Review. The issue's criteria are now <see cref="CriteriaId"/>.</summary>
        StoredDraftAwaitingReview,
        /// <summary>Overlapping runs: this run's read finds nothing, then another run's review of the same
        /// change is accepted before the lifecycle child reads, so the child re-enters at Complete.</summary>
        AcceptedBetweenReads,
        /// <summary>Only the lifecycle child's re-entry read throws (the store went down after the parent's read).</summary>
        ChildReviewReadFails,
    }

    /// <summary>How many times the review's re-entry position has been read.</summary>
    private static int ReviewReads;

    /// <summary>The parent the accepted review was stored with (AlreadyAccepted).</summary>
    private static Guid? AcceptedParent;
    private static readonly Guid OldCriteriaId = Guid.Parse("0d0d0d0d-4117-4117-4117-000000000003");
    private static string NoCommitKey => Tamma.ElsaServer.Workflows.Helpers.DiffReviewBindingHelper.LifecycleIssueId(Repository, 42, null, Diff);

    private static StoreMode Mode = StoreMode.Fresh;

    private const string Subject = """{"kind":"diff","repository":"acme/shop","prNumber":42,"commitSha":"9f2c1ab"}""";

    private const string RequestChanges =
        """{"subject":""" + Subject + ""","decision":"request-changes","summary":"one injection to fix","issues":[{"severity":"critical","category":"security","description":"SQL built from the id","suggestedFix":"bind the id as a parameter","file":"src/export.cs","line":"2"}]}""";

    // The flagship rule: approving while a critical issue stands.
    private const string ApproveWithCritical =
        """{"subject":""" + Subject + ""","decision":"approve","summary":"fine apart from one thing","issues":[{"severity":"critical","category":"security","description":"SQL built from the id","suggestedFix":"bind the id as a parameter"}]}""";

    // A review of another pull request.
    private const string WrongPullRequest =
        """{"subject":{"kind":"diff","repository":"acme/shop","prNumber":41,"commitSha":"9f2c1ab"},"decision":"request-changes","summary":"s","issues":[{"severity":"critical","category":"security","description":"d","suggestedFix":"f"}]}""";

    private const string ApproveDocumentReview =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"review"},"decision":"approve","summary":"a sound review","issues":[]}""";

    private const string AcceptedCriteria =
        """{"criteria":[{"id":"AC1","statement":"the export never builds SQL from input"}]}""";

    private static readonly ConcurrentQueue<string> Llm = new();
    private static readonly ConcurrentQueue<string> LlmVariables = new();
    private static readonly ConcurrentQueue<string> LlmIssueIds = new();
    private static readonly ConcurrentQueue<(string Role, string Action)> LlmPairs = new();
    private static readonly ConcurrentQueue<string> Reviews = new();

    [SetUp]
    public void SetUp()
    {
        Llm.Clear();
        LlmVariables.Clear();
        LlmIssueIds.Clear();
        LlmPairs.Clear();
        Reviews.Clear();
        Mode = StoreMode.Fresh;
        AcceptedParent = CriteriaId;
        ReviewReads = 0;
    }

    // ── AC1/AC2: the review is the review the rules allow ────────────

    [Test]
    public async Task AReviewWithACriticalIssue_IsAccepted_WithItsVerdict_UnderItsOwnKey()
    {
        Llm.Enqueue(RequestChanges);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveDocumentReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher, realReview: false);

        var runId = await StartAsync(provider);
        await AcceptAsync(provider, publisher);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["decision"].Should().Be("request-changes");
        state.Output["blockingCount"].Should().Be(1);
        state.Output["parentDocumentId"].Should().Be(CriteriaId.ToString());
        using (var review = JsonDocument.Parse((string)state.Output["reviewJson"]))
            review.RootElement.GetProperty("subject").GetProperty("prNumber").GetInt32().Should().Be(42);

        LlmIssueIds.Should().OnlyContain(id => id == ScopedId, "the review keys on the change, not the issue");
        LlmVariables.Single().Should().Contain("SELECT * FROM t").And.Contain("Accepted Acceptance Criteria")
            .And.Contain("\\u0022prNumber\\u0022:42", "the model is handed the subject it must echo");

        capture.EventTypes().Should().ContainInOrder(DiffReviewEvents.Started, DiffReviewEvents.Verdict)
            .And.NotContain(DiffReviewEvents.Failed);
        using var verdict = JsonDocument.Parse(
            capture.Event(DiffReviewEvents.Verdict).GetProperty("data").GetProperty("payload").GetString()!);
        verdict.RootElement.GetProperty("decision").GetString().Should().Be("request-changes");
        verdict.RootElement.GetProperty("blockingCount").GetInt32().Should().Be(1);
        verdict.RootElement.GetProperty("prNumber").GetInt32().Should().Be(42);

        // Review of #754: the pull request is a queryable tag on every run event, not only a payload field.
        foreach (var type in new[] { DiffReviewEvents.Started, DiffReviewEvents.Verdict })
        {
            var tags = capture.Event(type).GetProperty("tags");
            tags.GetProperty("prNumber").GetString().Should().Be("42", type);
            tags.GetProperty("commitSha").GetString().Should().Be("9f2c1ab", type);
            tags.GetProperty("repository").GetString().Should().Be(Repository, type);
        }
    }

    [Test]
    public async Task ApprovingWithACriticalIssue_IsRepaired_NeverDowngraded()
    {
        Llm.Enqueue(ApproveWithCritical);
        Llm.Enqueue(RequestChanges);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveDocumentReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher, realReview: false);

        var runId = await StartAsync(provider);
        await AcceptAsync(provider, publisher);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["decision"].Should().Be("request-changes",
            "the repaired review changes its decision; nothing downgrades the critical issue for it");
        LlmVariables.Should().HaveCount(2, "the approving draft failed validation and was repaired once");
        LlmVariables.Last().Should().Contain("blocking (critical) issues",
            "the repair notes carry the APPROVE_WITH_BLOCKING_ISSUES message back to the reviewer");
    }

    [Test]
    public async Task AnIssueWithoutASeverity_IsRepaired_SoTheVerdictCountsItsBlockingIssues()
    {
        // Review of #754 round 4 (finding 4): a security issue with no severity passed validation and
        // was counted as not blocking. It must fail validation and be repaired.
        Llm.Enqueue(RequestChanges.Replace("\"severity\":\"critical\",", ""));
        Llm.Enqueue(RequestChanges);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveDocumentReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher, realReview: false);

        var runId = await StartAsync(provider);
        await AcceptAsync(provider, publisher);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        LlmVariables.Should().HaveCount(2, "the draft without a severity failed validation and was repaired once");
        LlmVariables.Last().Should().Contain("severity", "the repair notes ask for the missing severity");
        state.Output["blockingCount"].Should().Be(1);
    }

    [Test]
    public async Task AReviewOfAnotherChange_IsRepaired_ToTheChangeAskedFor()
    {
        Llm.Enqueue(WrongPullRequest);
        Llm.Enqueue(RequestChanges);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveDocumentReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher, realReview: false);

        var runId = await StartAsync(provider);
        await AcceptAsync(provider, publisher);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        LlmVariables.Should().HaveCount(2);
        LlmVariables.Last().Should().Contain("pull request",
            "the repair notes say the review named another pull request");
        using var review = JsonDocument.Parse((string)state.Output["reviewJson"]);
        review.RootElement.GetProperty("subject").GetProperty("prNumber").GetInt32().Should().Be(42);
    }

    // ── AC5: the reviewer comes from the rules ───────────────────────

    [Test]
    public async Task ChangingTheConfiguredReviewer_ChangesTheDispatchedReviewerPair()
    {
        var architect = await ReviewerPairsAsync("architect");
        var security = await ReviewerPairsAsync("security");

        architect.Should().Equal(("architect", "plan-review"));
        security.Should().Equal(("security", "plan-review-security"));
    }

    private static async Task<List<(string Role, string Action)>> ReviewerPairsAsync(string reviewerRole)
    {
        SetUpForRun();
        Llm.Enqueue(RequestChanges);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher, realReview: true);
        var defaults = AcceptanceDefaults.For(DocumentTypeKey.Review);
        var rules = AcceptanceRulesJson.Serialize(defaults with
        {
            ReviewerSelection = defaults.ReviewerSelection with
            {
                Mode = ReviewerMode.SingleReviewer, ReviewerRole = reviewerRole,
            },
        });

        var runId = await StartAsync(provider, rulesJson: rules);
        await AcceptAsync(provider, publisher);
        await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));

        return LlmPairs.Where(p => p.Action != "review-diff").ToList();
    }

    private static void SetUpForRun()
    {
        Llm.Clear();
        LlmVariables.Clear();
        LlmIssueIds.Clear();
        LlmPairs.Clear();
        Reviews.Clear();
    }

    // ── fail closed, before any model call ───────────────────────────

    [TestCase("diff", "", "diff")]
    [TestCase("prNumber", 0, "prNumber or commitSha")]
    [TestCase("repository", "", "repository")]
    [TestCase("tenantId", "", "tenantId is required")]
    public async Task AnIncompleteRun_EndsFailed_BeforeAnyModelCall(string key, object value, string named)
    {
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var runId = await StartAsync(provider, overrides: new() { [key] = value, ["commitSha"] = key == "prNumber" ? "" : "9f2c1ab" });

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain(named);
        LlmVariables.Should().BeEmpty();
        capture.EventTypes().Should().Contain(DiffReviewEvents.Failed).And.NotContain(DiffReviewEvents.Started);
    }

    [Test]
    public async Task AFailedContextRead_EndsFailed_WithTheReason()
    {
        Mode = StoreMode.CriteriaReadFails;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var runId = await StartAsync(provider);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("acceptance criteria could not be read")
            .And.Contain("the document store is unreachable");
        LlmVariables.Should().BeEmpty();
        capture.EventTypes().Should().Contain(DiffReviewEvents.Failed);
    }

    [Test]
    public async Task WithoutAnIssue_TheDiffIsReviewedWithoutContext()
    {
        Llm.Enqueue(RequestChanges);
        for (var i = 0; i < 4; i++) Reviews.Enqueue(ApproveDocumentReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher, realReview: false);

        var runId = await StartAsync(provider, overrides: new() { ["issueNumber"] = 0 });
        await AcceptAsync(provider, publisher);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["parentDocumentId"].Should().Be("");
        LlmVariables.Single().Should().NotContain("Accepted Acceptance Criteria");
    }

    // ── re-entry ─────────────────────────────────────────────────────

    [Test]
    public async Task AReEntryAfterAcceptance_ReportsTheReview_WithoutAModelCall_OrASecondVerdict()
    {
        Mode = StoreMode.AlreadyAccepted;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var runId = await StartAsync(provider);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["documentId"].Should().Be(AcceptedReviewId.ToString());
        state.Output["decision"].Should().Be("request-changes");
        LlmVariables.Should().BeEmpty();
        capture.EventTypes().Should().NotContain(DiffReviewEvents.Started)
            .And.NotContain(DiffReviewEvents.Verdict, "the verdict was reported when the review was accepted")
            .And.NotContain(DiffReviewEvents.Reused, "this run never started, so it has nothing to close");
    }

    // ── review of #754: an accepted review is checked before it is reported ──

    [TestCase(StoreMode.AcceptedReviewMissing)]
    [TestCase(StoreMode.AcceptedReviewEmpty)]
    public async Task AMissingOrEmptyAcceptedReview_EndsFailed_NotCompleted(StoreMode mode)
    {
        Mode = mode;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("accepted review");
        state.Output["decision"].Should().Be("");
        capture.EventTypes().Should().Contain(DiffReviewEvents.Failed).And.NotContain(DiffReviewEvents.Verdict);
        var tags = capture.Event(DiffReviewEvents.Failed).GetProperty("tags");
        tags.GetProperty("prNumber").GetString().Should().Be("42");
        tags.GetProperty("repository").GetString().Should().Be(Repository);
    }

    // ── review of #754: a re-entry reports the lineage the review was stored with ──

    [TestCase(null, "")]
    [TestCase("0d0d0d0d-4117-4117-4117-000000000003", "0d0d0d0d-4117-4117-4117-000000000003")]
    public async Task AReEntryAfterAcceptance_ReportsTheStoredParent_NotTheCurrentCriteria(string? stored, string expected)
    {
        Mode = StoreMode.AlreadyAccepted;
        AcceptedParent = stored is null ? null : Guid.Parse(stored);
        await using var provider = await BuildHostAsync(new CapturingHandler(), new CapturingPublisher(), realReview: false);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("completed");
        state.Output["parentDocumentId"].Should().Be(expected,
            "the current criteria are a later revision; the review was accepted against what it was stored with");
    }

    // ── review of #754: without a commit, a changed diff is a new review ──

    [Test]
    public async Task WithoutACommit_AChangedDiff_IsReviewedAgain_NotGivenTheOldVerdict()
    {
        Mode = StoreMode.AcceptedWithoutACommit;
        Llm.Enqueue(RequestChanges.Replace(",\"commitSha\":\"9f2c1ab\"", ""));
        await using var provider = await BuildHostAsync(new CapturingHandler(), new CapturingPublisher(), realReview: false);

        await StartAsync(provider, overrides: new() { ["commitSha"] = "", ["diff"] = Diff + "\n+// changed" });

        await ElsaRuntimeHarness.UntilAsync(() => !LlmIssueIds.IsEmpty, "the model call for the changed diff", TimeSpan.FromSeconds(30));
        LlmIssueIds.First().Should().NotBe(NoCommitKey, "the changed diff has its own key");
        LlmIssueIds.First().Should().StartWith("acme/shop#pr-42@diff-");
    }

    // ── re-review of #754 ────────────────────────────────────────────

    [Test]
    public async Task WithTheSameCommit_AChangedDiff_IsReviewedAgain_NotGivenTheOldApproval()
    {
        // A pull request retargeted to another base keeps its head commit but changes its diff.
        Mode = StoreMode.ApprovedBefore;
        Llm.Enqueue(RequestChanges);
        await using var provider = await BuildHostAsync(new CapturingHandler(), new CapturingPublisher(), realReview: false);

        await StartAsync(provider, overrides: new() { ["diff"] = Diff + "\n+// retargeted" });

        await ElsaRuntimeHarness.UntilAsync(() => !LlmIssueIds.IsEmpty, "the model call for the changed diff", TimeSpan.FromSeconds(30));
        LlmIssueIds.First().Should().NotBe(ScopedId, "the changed diff has its own key, even on the same commit");
        LlmIssueIds.First().Should().StartWith("acme/shop#pr-42@9f2c1ab@diff-");
    }

    [Test]
    public async Task AnAcceptedReview_WithNullIssues_EndsFailed_NotApproved()
    {
        Mode = StoreMode.AcceptedWithNullIssues;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("issues list");
        state.Output["decision"].Should().Be("");
        capture.EventTypes().Should().Contain(DiffReviewEvents.Failed);
    }

    [Test]
    public async Task AReEntryAtAccept_ReportsTheDraftsStoredParent_NotTheCurrentCriteria()
    {
        Mode = StoreMode.PendingAccept;
        AcceptedParent = OldCriteriaId;
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(new CapturingHandler(), publisher, realReview: false);

        var runId = await StartAsync(provider);
        await AcceptAsync(provider, publisher);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        state.Output["parentDocumentId"].Should().Be(OldCriteriaId.ToString(),
            "the draft accepted here was written against the criteria it was stored with");
        LlmVariables.Should().BeEmpty("the stored draft is accepted, not produced again");
    }

    [Test]
    public async Task AFailedReEntryRead_EndsFailed_WithTheFailedEvent()
    {
        Mode = StoreMode.ReviewReadFails;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed");
        ((string)state.Output["error"]).Should().Contain("review read HTTP 503");
        capture.EventTypes().Should().Contain(DiffReviewEvents.Failed).And.NotContain(DiffReviewEvents.Started);
        LlmVariables.Should().BeEmpty();
    }

    [Test]
    public async Task AReEntryAtReview_ThenARevision_ReportsTheParentTheAcceptedDocumentCarries()
    {
        // Review of #754 round 3 (finding 1): the run re-enters at Review on a draft written against
        // the old criteria, a revision is asked for, then the revision is accepted. The revision must
        // carry the same parent the run reports.
        Mode = StoreMode.StoredDraftAwaitingReview;
        AcceptedParent = OldCriteriaId;
        Llm.Enqueue(RequestChanges); // the revision
        for (var i = 0; i < 8; i++) Reviews.Enqueue(ApproveDocumentReview);
        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = await BuildHostAsync(capture, publisher, realReview: false);

        var runId = await StartAsync(provider);
        await DecideAsync(provider, publisher, """{"kind":"request-revision","notes":"name the file"}""", requests: 1);
        await DecideAsync(provider, publisher, """{"kind":"accept"}""", requests: 2);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, runId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be("completed");
        LlmVariables.Should().HaveCount(1, "only the revision calls the model");
        var stored = capture.PersistedDocument(Guid.Parse((string)state.Output["documentId"]));
        stored.GetProperty("parentDocumentId").GetString().Should().Be(OldCriteriaId.ToString(),
            "a re-entry keeps the stored draft's lineage, revisions included");
        state.Output["parentDocumentId"].Should().Be(OldCriteriaId.ToString(),
            "the run reports the parent the accepted document carries");
    }

    [Test]
    public async Task AReviewAcceptedByAnotherRun_BetweenTheReads_EmitsNoSecondVerdict()
    {
        // Review of #754 round 3 (finding 2): this run reads Produce, another run accepts the same
        // change's review, then the lifecycle child reads Complete. No model call ran here, so no
        // verdict is emitted; the other run emitted it.
        Mode = StoreMode.AcceptedBetweenReads;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("completed");
        LlmVariables.Should().BeEmpty();
        capture.EventTypes().Should().NotContain(DiffReviewEvents.Verdict,
            "the run that produced and accepted the review emitted its verdict");
    }

    [Test]
    public async Task AReviewAcceptedByAnotherRun_ReportsTheParentTheAcceptedDocumentCarries()
    {
        // Review of #754 round 4 (finding 2): this run never read the stored draft, so the parent must
        // come from the lifecycle's terminal document, not the issue's current criteria.
        Mode = StoreMode.AcceptedBetweenReads;
        AcceptedParent = OldCriteriaId;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("completed");
        state.Output["documentId"].Should().Be(AcceptedReviewId.ToString());
        state.Output["parentDocumentId"].Should().Be(OldCriteriaId.ToString(),
            "the run reports the parent the accepted document carries");
    }

    [Test]
    public async Task ARunThatStarted_AndReusedAnotherRunsReview_EndsWithAReusedEvent()
    {
        // Review of #754 round 4 (finding 3): a run that emitted STARTED must end with a terminal event.
        Mode = StoreMode.AcceptedBetweenReads;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("completed");
        capture.EventTypes().Should().Contain(DiffReviewEvents.Started)
            .And.Contain(DiffReviewEvents.Reused)
            .And.NotContain(DiffReviewEvents.Verdict);
        capture.Event(DiffReviewEvents.Reused).GetProperty("tags").GetProperty("documentId").GetString()
            .Should().Be(AcceptedReviewId.ToString(), "the event names the review it reused");
    }

    [Test]
    public async Task AFailedReadInTheLifecycleChild_EndsFailed_WithTheStoreError()
    {
        // Review of #754 round 3 (finding 3): the parent's read works, the child's throws.
        Mode = StoreMode.ChildReviewReadFails;
        var capture = new CapturingHandler();
        await using var provider = await BuildHostAsync(capture, new CapturingPublisher(), realReview: false);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, await StartAsync(provider), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("failed", "the review never ran; nothing was escalated to anyone");
        ((string)state.Output["error"]).Should().Contain("child review read HTTP 503");
        capture.EventTypes().Should().Contain(DiffReviewEvents.Failed).And.NotContain(DiffReviewEvents.Verdict);
        LlmVariables.Should().BeEmpty();
    }

    // ── harness ──────────────────────────────────────────────────────

    /// <summary>Answers the <paramref name="requests"/>-th acceptance request with <paramref name="decisionJson"/>.</summary>
    private static async Task DecideAsync(IServiceProvider provider, CapturingPublisher publisher, string decisionJson, int requests)
    {
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Count >= requests, $"acceptance request {requests}", TimeSpan.FromSeconds(30));
        var session = publisher.Last!.DecisionSessionId;
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        await DocumentDecisionResumeEndpoint.Resume(
            new DocumentDecisionResumeEndpoint.ResumeRequest(
                SessionId: session, TenantId: Tenant, DecisionJson: decisionJson, Feedback: null,
                DeciderId: null, DeciderDisplay: null, Channel: "orchestrator", RulesReference: "system-default@1"),
            provider.GetRequiredService<IBookmarkStore>(),
            provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>(),
            CancellationToken.None);
    }

    private static async Task<string> StartAsync(
        IServiceProvider provider, string rulesJson = "", Dictionary<string, object>? overrides = null)
    {
        var input = new Dictionary<string, object>
        {
            ["repository"] = Repository,
            ["prNumber"] = 42,
            ["commitSha"] = "9f2c1ab",
            ["issueNumber"] = 7,
            ["tenantId"] = Tenant,
            ["prDescription"] = "Export reports as CSV",
            ["diff"] = Diff,
            ["acceptanceRulesJson"] = rulesJson,
        };
        foreach (var (k, v) in overrides ?? new()) input[k] = v;

        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        var run = await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId(DiffReviewWorkflow.DefinitionId),
            Input = input,
        });
        return run.WorkflowInstanceId;
    }

    private static async Task AcceptAsync(IServiceProvider provider, CapturingPublisher publisher)
    {
        await ElsaRuntimeHarness.UntilAsync(() => publisher.Last is not null, "the review acceptance request", TimeSpan.FromSeconds(30));
        var session = publisher.Last!.DecisionSessionId;
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        await DocumentDecisionResumeEndpoint.Resume(
            new DocumentDecisionResumeEndpoint.ResumeRequest(
                SessionId: session,
                TenantId: Tenant,
                DecisionJson: """{"kind":"accept"}""",
                Feedback: null,
                DeciderId: null,
                DeciderDisplay: null,
                Channel: "orchestrator",
                RulesReference: "system-default@1"),
            provider.GetRequiredService<IBookmarkStore>(),
            provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>(),
            CancellationToken.None);
    }

    private static async Task<ServiceProvider> BuildHostAsync(
        CapturingHandler capture, CapturingPublisher publisher, bool realReview)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(publisher);
        services.AddSingleton<IAcceptanceRequestPublisher>(publisher);
        services.AddSingleton<ILifecycleReEntryService, Store>();

        services.AddSingleton<Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowRuntime();
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.AddActivitiesFrom<EmitDocumentEventActivity>();
            elsa.AddWorkflow<DiffReviewWorkflow>();
            elsa.AddWorkflow<DocumentLifecycleWorkflow>();
            elsa.AddWorkflow<StubLlmCallWorkflow>();
            if (realReview)
            {
                elsa.AddWorkflow<DocumentReviewWorkflow>();
                elsa.AddWorkflow<SingleReviewerWorkflow>();
                elsa.AddWorkflow<PanelReviewWorkflow>();
            }
            else
            {
                elsa.AddWorkflow<StubDocumentReviewWorkflow>();
            }
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tamma:ApiUrl"] = "http://tamma.test",
                ["Engine:CallbackUrl"] = "http://engine.test",
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(capture) { BaseAddress = new Uri("http://tamma.test") },
            NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance,
            config));

        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    /// <summary>The issue has accepted acceptance criteria; this change's review starts fresh unless the mode says otherwise.</summary>
    private sealed class Store : ILifecycleReEntryService
    {
        public Task<LifecycleResumePosition> ReconstructAsync(Guid? tenantId, string issueId, string documentTypeKey, CancellationToken ct)
        {
            if (Mode == StoreMode.ReviewReadFails && documentTypeKey == "review")
                throw new InvalidOperationException("review read HTTP 503");
            var reviewRead = documentTypeKey == "review" && issueId == ScopedId ? Interlocked.Increment(ref ReviewReads) : 0;
            if (Mode == StoreMode.ChildReviewReadFails && reviewRead == 2)
                throw new InvalidOperationException("child review read HTTP 503");
            if (Mode == StoreMode.AcceptedBetweenReads && reviewRead == 2)
                return Task.FromResult(Complete(documentTypeKey, AcceptedReviewId));
            if (Mode == StoreMode.StoredDraftAwaitingReview && reviewRead > 0)
                return Task.FromResult(new LifecycleResumePosition
                {
                    DocumentTypeKey = documentTypeKey, ResumeAt = LifecycleResumeStage.Review,
                    ExistingDocumentId = AcceptedReviewId, Basis = "validated draft",
                });
            if (Mode is StoreMode.ApprovedBefore or StoreMode.AcceptedWithNullIssues
                && documentTypeKey == "review" && issueId == ScopedId)
                return Task.FromResult(Complete(documentTypeKey, AcceptedReviewId));
            if (Mode == StoreMode.PendingAccept && documentTypeKey == "review" && issueId == ScopedId)
                return Task.FromResult(new LifecycleResumePosition
                {
                    DocumentTypeKey = documentTypeKey, ResumeAt = LifecycleResumeStage.Accept,
                    ExistingDocumentId = AcceptedReviewId, Basis = "reviewed draft",
                });
            if (Mode == StoreMode.CriteriaReadFails && documentTypeKey == "acceptance-criteria")
                throw new InvalidOperationException("the document store is unreachable");
            if (Mode is StoreMode.AlreadyAccepted or StoreMode.AcceptedReviewMissing or StoreMode.AcceptedReviewEmpty
                && documentTypeKey == "review" && issueId == ScopedId)
                return Task.FromResult(Complete(documentTypeKey, AcceptedReviewId));
            if (Mode == StoreMode.AcceptedWithoutACommit && documentTypeKey == "review" && issueId == NoCommitKey)
                return Task.FromResult(Complete(documentTypeKey, AcceptedReviewId));
            return Task.FromResult(
                documentTypeKey == "acceptance-criteria" && issueId == BaseIssueId ? Complete(documentTypeKey, CriteriaId)
                : LifecycleResumePosition.Fresh(documentTypeKey, "fresh"));
        }

        private static LifecycleResumePosition Complete(string type, Guid id) => new()
        {
            DocumentTypeKey = type,
            ResumeAt = LifecycleResumeStage.Complete,
            ExistingDocumentId = id,
            Basis = "accepted " + type,
        };

        public Task<DocumentEnvelope?> GetDocumentBodyAsync(Guid? tenantId, Guid documentId, CancellationToken ct)
        {
            if (documentId == AcceptedReviewId && Mode == StoreMode.AcceptedReviewMissing)
                return Task.FromResult<DocumentEnvelope?>(null);
            var (type, json) = documentId == CriteriaId ? ("acceptance-criteria", AcceptedCriteria)
                : documentId == AcceptedReviewId ? ("review", Mode == StoreMode.AcceptedReviewEmpty ? "{}" : RequestChanges)
                : ("", "");
            if (documentId == AcceptedReviewId && Mode is StoreMode.ApprovedBefore or StoreMode.AcceptedWithNullIssues)
                json = """{"subject":""" + Subject + ""","decision":"approve","summary":"fine","issues":"""
                    + (Mode == StoreMode.AcceptedWithNullIssues ? "null}" : "[]}");
            return Task.FromResult<DocumentEnvelope?>(type.Length == 0 ? null : new DocumentEnvelope
            {
                Id = documentId,
                Type = type,
                SchemaVersion = 1,
                IssueId = type == "review" ? ScopedId : BaseIssueId,
                CorrelationId = type == "review" ? ScopedId : BaseIssueId,
                ParentDocumentId = type == "review" ? AcceptedParent : null,
                ProducedBy = DocumentProducer.Create("senior_developer", "review-diff", "diff-review"),
                State = type != "review" ? DocumentState.Accepted
                    : Mode == StoreMode.PendingAccept ? DocumentState.Reviewed
                    : Mode == StoreMode.StoredDraftAwaitingReview ? DocumentState.Validated
                    : DocumentState.Accepted,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Payload = JsonDocument.Parse(json).RootElement.Clone(),
            });
        }
    }

    /// <summary>
    /// The model: the producer cell (review-diff) answers from the <see cref="Llm"/> queue; any reviewer
    /// cell approves the review document. Every call records its (role, action).
    /// </summary>
    public class StubLlmCallWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "llm-call";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) },
                    new SetOutput { Id = "OutResponse", OutputName = new("llmResponse"), OutputValue = new(ctx =>
                    {
                        var role = ctx.GetInput<string>("agentRole") ?? "";
                        var action = ctx.GetInput<string>("action") ?? "";
                        LlmPairs.Enqueue((role, action));
                        if (action != "review-diff")
                            return (object)ApproveDocumentReview;
                        LlmVariables.Enqueue(JsonSerializer.Serialize(ctx.GetInput<object>("variables")));
                        LlmIssueIds.Enqueue(ctx.GetInput<string>("issueId") ?? "");
                        return (object)(Llm.TryDequeue(out var v) ? v : "{}");
                    }) },
                },
            };
        }
    }

    public class StubDocumentReviewWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "document-review";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) },
                    new SetOutput { Id = "OutReview", OutputName = new("reviewJson"),
                        OutputValue = new(_ => (object)(Reviews.TryDequeue(out var v) ? v : "{}")) },
                },
            };
        }
    }

    private sealed class CapturingPublisher : IAcceptanceRequestPublisher
    {
        private readonly ConcurrentQueue<AcceptanceRequest> _requests = new();
        public AcceptanceRequest? Last => _requests.LastOrDefault();
        public int Count => _requests.Count;

        public Task PublishAsync(AcceptanceRequest request, CancellationToken ct)
        {
            _requests.Enqueue(request);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly List<string> _bodies = new();

        private List<JsonElement> Events()
        {
            lock (_bodies) return ElsaRuntimeHarness.EventsIn(_bodies).ToList();
        }

        public List<string?> EventTypes() => Events().Select(e => e.GetProperty("eventType").GetString()).ToList();

        public JsonElement Event(string type) => Events().Single(e => e.GetProperty("eventType").GetString() == type);

        /// <summary>The last stored envelope with this id (POST /api/engine/documents).</summary>
        public JsonElement PersistedDocument(Guid id)
        {
            lock (_bodies)
            {
                foreach (var body in Enumerable.Reverse(_bodies))
                {
                    using var outer = JsonDocument.Parse(body);
                    if (outer.RootElement.ValueKind != JsonValueKind.Object
                        || !outer.RootElement.TryGetProperty("envelopeJson", out var env) || env.ValueKind != JsonValueKind.String)
                        continue;
                    using var envelope = JsonDocument.Parse(env.GetString()!);
                    if (envelope.RootElement.TryGetProperty("id", out var eid) && eid.GetString() == id.ToString())
                        return envelope.RootElement.Clone();
                }
            }
            throw new InvalidOperationException($"no stored document {id}");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Tamma.Activities.Tests.Workflows.TenantRulesRoute.SystemDefault(request) is { } tenantRules) return tenantRules;
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
            if (body.Length > 0) lock (_bodies) _bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{\"ok\":true,\"persisted\":1}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
