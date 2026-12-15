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

    // ── the history of one repository only ──

    [Test]
    public void The_same_name_on_another_host_is_another_repositorys_history()
    {
        // acme/shop on GitHub and acme/shop on a Gitea server share owner/repo but not releases.
        var history = new[]
        {
            ProdSuccess("gh-1", "https://github.com/acme/shop"),
            ProdSuccess("gt-1", "http://gitea:3000/acme/shop"),
            ProdSuccess("gh-2", "https://github.com/acme/shop"),
            ProdSuccess("gt-2", "http://gitea:3000/acme/shop"),
        };

        var r = RollbackTarget.Resolve(history, "https://github.com/acme/shop", null, RollbackTarget.Mode.LeaveLiveRelease);

        r.FromRef.Should().Be("gh-2");
        r.TargetRef.Should().Be("gh-1", "the Gitea deploys are not this repository's releases");
        RollbackTarget.LiveRelease(history, "http://gitea:3000/acme/shop").Should().Be("gt-2");
        RollbackTarget.LiveRelease(history, Repo).Should().Be("gh-2", "a bare name is the repository on the default host");
    }

    [Test]
    public void Nested_groups_with_the_same_last_two_parts_are_two_repositories()
    {
        var history = new[]
        {
            ProdSuccess("a-1", "https://gitlab.com/a/x/app"),
            ProdSuccess("b-1", "https://gitlab.com/b/x/app"),
            ProdSuccess("a-2", "https://gitlab.com/a/x/app"),
            ProdSuccess("b-2", "https://gitlab.com/b/x/app"),
        };

        var r = RollbackTarget.Resolve(history, "https://gitlab.com/a/x/app", null, RollbackTarget.Mode.LeaveLiveRelease);

        r.TargetRef.Should().Be("a-1");
        RollbackTarget.CheckStillLive(new DeployHistory(history), "https://gitlab.com/b/x/app", "b-2")
            .Should().Be(RollbackTarget.LiveUnchanged);
    }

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
    // ── review H1: an explicit target still reads the live release from history ──

    private static RollbackTargetResolution Explicit(IEnumerable<DeployHistoryEvent> history, string target, string? badRef = null)
        => RollbackTarget.ResolveWithin(new DeployHistory(history.ToList()), Repo, badRef, RollbackTarget.Mode.LeaveLiveRelease, target);

    [Test]
    public void ExplicitTarget_TakesTheBadReleaseFromTheLiveOne()
    {
        var r = Explicit(new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc") }, "aaa");
        r.Outcome.Should().Be(RollbackTarget.OutcomeResolved);
        r.TargetRef.Should().Be("aaa");
        r.FromRef.Should().Be("ccc", "the success event must name the release rolled away from");
    }

    [Test]
    public void ExplicitTarget_ThatIsTheLiveRelease_IsRefused()
        => Explicit(new[] { ProdSuccess("aaa"), ProdSuccess("bbb") }, "bbb").Outcome
            .Should().Be(RollbackTarget.OutcomeInvalidTarget);

    [Test]
    public void ExplicitTarget_ThatIsTheGivenBadRelease_IsRefused()
        => Explicit(Array.Empty<DeployHistoryEvent>(), "abc123", badRef: "abc123").Outcome
            .Should().Be(RollbackTarget.OutcomeInvalidTarget);

    [Test]
    public void ExplicitTarget_WithABadReleaseThatIsNotLive_IsRefused()
    {
        var r = Explicit(new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc") }, "aaa", badRef: "bbb");
        r.Outcome.Should().Be(RollbackTarget.OutcomeInvalidTarget);
        r.Reason.Should().Contain("ccc");
    }

    [Test]
    public void ExplicitTarget_WithNoHistory_KeepsTheGivenBadRelease()
    {
        var r = Explicit(Array.Empty<DeployHistoryEvent>(), "aaa", badRef: "zzz");
        r.Outcome.Should().Be(RollbackTarget.OutcomeResolved);
        r.FromRef.Should().Be("zzz");
    }

    [Test]
    public void ExplicitTarget_IsNamedByItsReleaseTag()
    {
        var history = new[] { ProdSuccess("aaa"), PipelineSuccess("aaa", "v1.0.0"), ProdSuccess("bbb") };
        Explicit(history, "aaa").TargetTag.Should().Be("v1.0.0");
    }

    // ── review M3: a history cut short is never read as "nothing found" ──

    [Test]
    public void ACutShortHistory_StillResolves_WhenTheAnswerIsInsideTheWindow()
    {
        var history = new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc") };
        var r = RollbackTarget.ResolveWithin(new DeployHistory(history, Horizon: 2), Repo, null, RollbackTarget.Mode.LeaveLiveRelease);
        r.Outcome.Should().Be(RollbackTarget.OutcomeResolved);
        r.TargetRef.Should().Be("bbb");
    }

    [Test]
    public void ACutShortHistory_IsAFailedRead_WhenTheAnswerMayBeOutsideTheWindow()
    {
        // aaa (seq 1) is older than what every type was read back to: it is not looked at.
        var history = new[] { ProdSuccess("aaa"), ProdSuccess("bbb") };
        var r = RollbackTarget.ResolveWithin(new DeployHistory(history, Horizon: 2), Repo, null, RollbackTarget.Mode.LeaveLiveRelease);
        r.Outcome.Should().Be(RollbackTarget.OutcomeQueryFailed);
        r.TargetRef.Should().BeEmpty();
    }

    [Test]
    public void ACutShortHistory_WithNoLiveReleaseInTheWindow_IsAFailedRead_ForAnExplicitTarget()
    {
        var history = new[] { ProdSuccess("aaa") };
        RollbackTarget.ResolveWithin(new DeployHistory(history, Horizon: 5), Repo, null, RollbackTarget.Mode.LeaveLiveRelease, "aaa")
            .Outcome.Should().Be(RollbackTarget.OutcomeQueryFailed);
    }

    [Test]
    public void ACompleteHistory_WithNothingToGoBackTo_IsStillNoKnownGoodRelease()
        => RollbackTarget.ResolveWithin(new DeployHistory(new[] { ProdSuccess("aaa") }), Repo, null, RollbackTarget.Mode.LeaveLiveRelease)
            .Outcome.Should().Be(RollbackTarget.OutcomeNoKnownGood);

    // ── review M2: is the release still live after the approval wait? ──

    [Test]
    public void StillLive_WhenNothingShippedSince()
        => RollbackTarget.CheckStillLive(new DeployHistory(new[] { ProdSuccess("aaa"), ProdSuccess("bbb") }), Repo, "bbb")
            .Should().Be(RollbackTarget.LiveUnchanged);

    [Test]
    public void Superseded_WhenAnotherReleaseShippedDuringTheWait()
        => RollbackTarget.CheckStillLive(new DeployHistory(new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), ProdSuccess("ccc") }), Repo, "bbb")
            .Should().Be(RollbackTarget.LiveSuperseded);

    [Test]
    public void Superseded_WhenSomeoneElseRolledBackDuringTheWait()
        => RollbackTarget.CheckStillLive(new DeployHistory(new[] { ProdSuccess("aaa"), ProdSuccess("bbb"), RolledBack("bbb", "aaa") }), Repo, "bbb")
            .Should().Be(RollbackTarget.LiveSuperseded);

    [Test]
    public void StillLive_WithNoHistoryAtAll_WhenNothingWasKnownBefore()
        => RollbackTarget.CheckStillLive(new DeployHistory(Array.Empty<DeployHistoryEvent>()), Repo, "")
            .Should().Be(RollbackTarget.LiveUnchanged);

    [Test]
    public void StillLive_IsAFailedRead_WhenTheWindowHasNoLiveRelease()
        => RollbackTarget.CheckStillLive(new DeployHistory(new[] { ProdSuccess("aaa") }, Horizon: 9), Repo, "aaa")
            .Should().Be(RollbackTarget.OutcomeQueryFailed);
}
