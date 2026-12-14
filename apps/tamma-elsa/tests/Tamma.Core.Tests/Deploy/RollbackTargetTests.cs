using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Deploy;

namespace Tamma.Core.Tests.Deploy;

/// <summary>
/// Story 41-31 — picking the release to roll back to from the deploy history (the DCB stream),
/// never from git tags: a tag records what was cut, a production deploy success records what
/// Tamma actually shipped and confirmed.
/// </summary>
[TestFixture]
public class RollbackTargetTests
{
    private const string Repo = "acme/shop";
    private long _seq;

    [SetUp]
    public void SetUp() => _seq = 0;

    private DeployHistoryEvent ProdSuccess(string sha, string repo = Repo, string stage = "production")
        => new(++_seq, $"evt-{_seq}", RollbackTarget.StageSuccessType,
            new Dictionary<string, string> { ["repository"] = repo, ["stage"] = stage, ["mergeSha"] = sha },
            new Dictionary<string, string> { ["status"] = "success" });

    private DeployHistoryEvent RolledBack(string from, string to, string source = RollbackTarget.SourceStandalone)
        => new(++_seq, $"evt-{_seq}", RollbackTarget.RollbackSuccessType,
            new Dictionary<string, string> { ["repository"] = Repo, ["stage"] = "production", ["mergeSha"] = from },
            new Dictionary<string, string> { ["targetRef"] = to, ["source"] = source });

    private DeployHistoryEvent PipelineSuccess(string sha, string tag)
        => new(++_seq, $"evt-{_seq}", RollbackTarget.PipelineSuccessType,
            new Dictionary<string, string> { ["repository"] = Repo, ["mergeSha"] = sha },
            new Dictionary<string, string> { ["releaseTag"] = tag });

    private static RollbackTargetResolution Standalone(IEnumerable<DeployHistoryEvent> history, string? badRef = null)
        => RollbackTarget.Resolve(history, Repo, badRef, RollbackTarget.Mode.LeaveLiveRelease);

    // ── standalone: the live release is the bad one ──

    [Test]
    public void LiveReleaseIsBad_ResolvesTheOneDeployedBeforeIt()
    {
        var history = new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc") };

        var r = Standalone(history);

        r.Outcome.Should().Be(RollbackTarget.OutcomeResolved);
        r.TargetRef.Should().Be("bbb");
        r.FromRef.Should().Be("ccc");
        r.ResolvedFromEventId.Should().Be("evt-2");
    }

    [Test]
    public void NamedBadRelease_ThatIsLive_ResolvesTheOneBeforeIt()
    {
        var r = Standalone(new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc") }, badRef: "ccc");
        r.TargetRef.Should().Be("bbb");
    }

    [Test]
    public void NamedBadRelease_ThatIsNotLive_IsRefused()
    {
        // Rolling back "from" a release that is not running would move production somewhere
        // nobody asked for. Stop instead of guessing.
        var r = Standalone(new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc") }, badRef: "bbb");

        r.Outcome.Should().Be(RollbackTarget.OutcomeNoKnownGood);
        r.TargetRef.Should().BeEmpty();
        r.Reason.Should().Contain("not the release running in production");
    }

    [Test]
    public void OnlyNonProductionSuccesses_HaveNoKnownGoodRelease()
    {
        var r = Standalone(new[] { ProdSuccess("aaa", stage: "dev"), ProdSuccess("bbb", stage: "staging") });
        r.Outcome.Should().Be(RollbackTarget.OutcomeNoKnownGood);
    }

    [Test]
    public void EmptyHistory_HasNoKnownGoodRelease()
    {
        var r = Standalone(Array.Empty<DeployHistoryEvent>());
        r.Outcome.Should().Be(RollbackTarget.OutcomeNoKnownGood);
        r.TargetRef.Should().BeEmpty();
    }

    [Test]
    public void ASingleProductionRelease_HasNothingToGoBackTo()
    {
        var r = Standalone(new[] { ProdSuccess("aaa") });
        r.Outcome.Should().Be(RollbackTarget.OutcomeNoKnownGood);
        r.FromRef.Should().Be("aaa");
    }

    [Test]
    public void OtherRepositories_AreIgnored_AndTheRepositoryMatchIgnoresCase()
    {
        var history = new[]
        {
            ProdSuccess("aaa", repo: "ACME/Shop"),
            ProdSuccess("zzz", repo: "acme/other"),
            ProdSuccess("bbb"),
        };

        var r = Standalone(history);

        r.TargetRef.Should().Be("aaa");
        r.FromRef.Should().Be("bbb");
    }

    [Test]
    public void TheSameCommitDeployedTwice_IsSkipped_NotRolledBackToItself()
    {
        var r = Standalone(new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("aaa") });

        r.FromRef.Should().Be("aaa");
        r.TargetRef.Should().Be("bbb");
    }

    [Test]
    public void AfterARollback_TheRestoredReleaseIsLive_AndTheReleaseRolledAwayFromIsNeverATarget()
    {
        // aaa → bbb → ccc deployed; ccc was rolled back to bbb; now bbb is bad too.
        var history = new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc"), RolledBack("ccc", "bbb") };

        var r = Standalone(history);

        r.FromRef.Should().Be("bbb", "the rollback made bbb the live release");
        r.TargetRef.Should().Be("aaa", "ccc was rolled away from and is not known good");
    }

    [Test]
    public void AReleaseRolledAwayFrom_ThenDeployedAgain_CountsAgain()
    {
        // ccc rolled back to bbb, then a fixed ccc deployed again; a later problem goes back to bbb.
        var history = new[]
        {
            ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc"), RolledBack("ccc", "bbb"),
            ProdSuccess("ccc"), ProdSuccess("ddd"),
        };

        var r = Standalone(history);

        r.FromRef.Should().Be("ddd");
        r.TargetRef.Should().Be("ccc", "ccc was deployed and confirmed again after the rollback");
    }

    [Test]
    public void APipelineRollback_DoesNotCondemnItsRelease()
    {
        // The pipeline rolls back a deploy that never went live; that sha is not "rolled away from".
        var history = new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), RolledBack("xxx", "bbb", RollbackTarget.SourcePipeline), ProdSuccess("ccc") };

        Standalone(history).TargetRef.Should().Be("bbb");
    }

    [Test]
    public void ARollbackEventWithoutATarget_IsIgnored()
    {
        // Rollbacks recorded before Story 41-31 carry no targetRef: they say nothing about what is live.
        var history = new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), RolledBack("bbb", "") };

        var r = Standalone(history);

        r.FromRef.Should().Be("bbb");
        r.TargetRef.Should().Be("aaa");
    }

    [Test]
    public void TheTarget_IsNamedByItsReleaseTag_WhenThePipelineRecordedOne()
    {
        var history = new[] { ProdSuccess("aaa"), PipelineSuccess("aaa", "v1.4.0"), ProdSuccess("bbb"), PipelineSuccess("bbb", "v1.5.0") };

        var r = Standalone(history);

        r.TargetRef.Should().Be("aaa");
        r.TargetTag.Should().Be("v1.4.0");
    }

    [Test]
    public void TheTargetTag_IsEmpty_WhenNoReleaseWasRecorded()
    {
        Standalone(new[] { ProdSuccess("aaa"), ProdSuccess("bbb") }).TargetTag.Should().BeEmpty();
    }

    [Test]
    public void HistoryOrder_IsTheSequence_NotTheInputOrder()
    {
        var history = new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc") }.Reverse();
        Standalone(history).TargetRef.Should().Be("bbb");
    }

    // ── pipeline: the failed deploy never went live, so go back to what is live ──

    [Test]
    public void PipelineMode_ResolvesTheLiveRelease()
    {
        var history = new[] { ProdSuccess("aaa"), ProdSuccess("bbb") };

        var r = RollbackTarget.Resolve(history, Repo, "failedsha", RollbackTarget.Mode.ReturnToLiveRelease);

        r.Outcome.Should().Be(RollbackTarget.OutcomeResolved);
        r.TargetRef.Should().Be("bbb");
        r.FromRef.Should().Be("failedsha");
    }

    [Test]
    public void PipelineMode_WithNoProductionHistory_HasNoKnownGoodRelease()
    {
        var r = RollbackTarget.Resolve(Array.Empty<DeployHistoryEvent>(), Repo, "failedsha", RollbackTarget.Mode.ReturnToLiveRelease);
        r.Outcome.Should().Be(RollbackTarget.OutcomeNoKnownGood);
    }

    [Test]
    public void PipelineMode_NeverResolvesToTheFailedDeployItself()
    {
        // A failed redeploy of the commit that is already live: nothing else to go back to.
        var r = RollbackTarget.Resolve(new[] { ProdSuccess("aaa") }, Repo, "aaa", RollbackTarget.Mode.ReturnToLiveRelease);
        r.Outcome.Should().Be(RollbackTarget.OutcomeNoKnownGood);
    }

    // ── read failure stays distinct from "nothing found" ──

    [Test]
    public void AReadFailure_IsItsOwnOutcome_NotNoKnownGoodRelease()
    {
        var r = RollbackTarget.QueryFailed("HTTP 503");

        r.Outcome.Should().Be(RollbackTarget.OutcomeQueryFailed);
        r.IsResolved.Should().BeFalse();
        r.Reason.Should().Contain("HTTP 503");
    }

    [Test]
    public void OnlyResolved_IsResolved()
    {
        Standalone(new[] { ProdSuccess("aaa"), ProdSuccess("bbb") }).IsResolved.Should().BeTrue();
        Standalone(Array.Empty<DeployHistoryEvent>()).IsResolved.Should().BeFalse();
    }
}
