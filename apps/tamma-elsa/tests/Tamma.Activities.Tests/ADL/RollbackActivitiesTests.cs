using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Core.Deploy;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// Story 41-31 — the pure parts of the rollback activities: the approval wait's answer
/// and window, the target lookup's failure handling and event, the history page parser,
/// and the pipeline's rollback dispatch variables.
/// </summary>
[TestFixture]
public class RollbackActivitiesTests
{
    private const string Tenant = "41314131-4131-4131-4131-413141314131";
    private const string Repo = "acme/shop";

    // ── WaitForRollbackApprovalActivity ──

    [TestCase("approve")]
    [TestCase(" APPROVE ")]
    public void OnlyApprove_Approves(string decision)
        => WaitForRollbackApprovalActivity.Normalize(decision)
            .Should().Be((WaitForRollbackApprovalActivity.OutcomeApprove, WaitForRollbackApprovalActivity.DecisionApprove));

    [TestCase("reject")]
    [TestCase("approved")]
    [TestCase("yes")]
    [TestCase("")]
    [TestCase(null)]
    public void AnythingElse_Rejects(string? decision)
        => WaitForRollbackApprovalActivity.Normalize(decision)
            .Should().Be((WaitForRollbackApprovalActivity.OutcomeReject, WaitForRollbackApprovalActivity.DecisionReject));

    [Test]
    public void TheWindow_DefaultsToTwoHours_AndIsNeverBelowAMinute()
    {
        WaitForRollbackApprovalActivity.ResolveTimeoutMinutes(null).Should().Be(120);
        WaitForRollbackApprovalActivity.ResolveTimeoutMinutes(30).Should().Be(30);
        WaitForRollbackApprovalActivity.ResolveTimeoutMinutes(0).Should().Be(1);
        WaitForRollbackApprovalActivity.ResolveTimeoutMinutes(-5).Should().Be(1);
    }

    [Test]
    public void TheBookmark_IsScopedToTenantAndApproval()
    {
        var a = WaitForRollbackApprovalActivity.BookmarkName(Tenant, "run-1");
        a.Should().StartWith(WaitForRollbackApprovalActivity.Gate + "-");
        a.Should().NotBe(WaitForRollbackApprovalActivity.BookmarkName(Tenant, "run-2"));
        a.Should().NotBe(WaitForRollbackApprovalActivity.BookmarkName("99999999-9999-9999-9999-999999999999", "run-1"));
        a.Should().Be(WaitForRollbackApprovalActivity.BookmarkName(Tenant, "run-1"));
    }

    // ── ResolveLastKnownGoodReleaseActivity ──

    [Test]
    public async Task NoReader_IsAFailedRead_NotNoKnownGoodRelease()
    {
        var r = await ResolveLastKnownGoodReleaseActivity.ResolveAsync(
            null, null, Repo, null, RollbackTarget.Mode.LeaveLiveRelease, CancellationToken.None);
        r.Outcome.Should().Be(RollbackTarget.OutcomeQueryFailed);
        r.IsResolved.Should().BeFalse();
    }

    [Test]
    public async Task AThrowingReader_IsAFailedRead_WithItsMessage()
    {
        var r = await ResolveLastKnownGoodReleaseActivity.ResolveAsync(
            new ThrowingReader(), null, Repo, null, RollbackTarget.Mode.LeaveLiveRelease, CancellationToken.None);
        r.Outcome.Should().Be(RollbackTarget.OutcomeQueryFailed);
        r.Reason.Should().Contain("HTTP 503");
    }

    [Test]
    public async Task NoRepository_IsAFailedRead()
    {
        var r = await ResolveLastKnownGoodReleaseActivity.ResolveAsync(
            new ThrowingReader(), null, " ", null, RollbackTarget.Mode.LeaveLiveRelease, CancellationToken.None);
        r.Outcome.Should().Be(RollbackTarget.OutcomeQueryFailed);
    }

    [TestCase("return-to-live", RollbackTarget.Mode.ReturnToLiveRelease)]
    [TestCase("leave-live", RollbackTarget.Mode.LeaveLiveRelease)]
    [TestCase(null, RollbackTarget.Mode.LeaveLiveRelease)]
    [TestCase("garbage", RollbackTarget.Mode.LeaveLiveRelease)]
    public void ParseMode_DefaultsToLeavingTheLiveRelease(string? mode, RollbackTarget.Mode expected)
        => ResolveLastKnownGoodReleaseActivity.ParseMode(mode).Should().Be(expected);

    [Test]
    public void AResolvedTarget_IsASuccessEvent_TaggedLikeOtherDeployEvents()
    {
        var resolution = new RollbackTargetResolution(RollbackTarget.OutcomeResolved, "bbb", "v1.2.0", "evt-2", "ccc", "");
        var e = ResolveLastKnownGoodReleaseActivity.BuildEvent(resolution, Repo, Tenant, RollbackTarget.SourceStandalone);

        e.EventType.Should().Be(DeployEvents.RollbackTargetResolved);
        e.Status.Should().Be("success");
        e.Tags!["repository"].Should().Be(Repo);
        e.Tags["mergeSha"].Should().Be("ccc");
        e.Tags["stage"].Should().Be("production");
        e.Tags["tenantId"].Should().Be(Tenant);
        e.Data["targetRef"].Should().Be("bbb");
        e.Data["targetTag"].Should().Be("v1.2.0");
        e.Data["source"].Should().Be(RollbackTarget.SourceStandalone);
    }

    [Test]
    public void AnUnresolvedTarget_IsALoudErrorEvent_WithTheReason()
    {
        var e = ResolveLastKnownGoodReleaseActivity.BuildEvent(
            RollbackTarget.QueryFailed("HTTP 503"), Repo, null, RollbackTarget.SourcePipeline);

        e.EventType.Should().Be(DeployEvents.RollbackTargetUnresolved);
        e.Status.Should().Be("error");
        e.Error.Should().Contain("HTTP 503");
        e.Tags!.Should().NotContainKey("tenantId");
        DeployEvents.IsFailureType(e.EventType).Should().BeTrue();
    }

    // ── HttpDeployHistoryReader.ParsePage ──

    [Test]
    public void ParsePage_ReadsEventsAndTheCursor()
    {
        const string body = """
            {"events":[{"id":"e1","type":"DEPLOY.STAGE.SUCCESS","sequenceNumber":42,
              "tags":{"repository":"acme/shop","stage":"production","mergeSha":"abc","issueNumber":7},
              "data":{"releaseTag":"v1","nested":{"a":1}}}],
             "nextCursor":42,"hasMore":true}
            """;
        var (events, next) = HttpDeployHistoryReader.ParsePage(body);

        next.Should().Be(42);
        var e = events.Should().ContainSingle().Subject;
        e.Sequence.Should().Be(42);
        e.EventId.Should().Be("e1");
        e.Type.Should().Be("DEPLOY.STAGE.SUCCESS");
        e.Tags["mergeSha"].Should().Be("abc");
        e.Tags["issueNumber"].Should().Be("7");
        e.Data["releaseTag"].Should().Be("v1");
        e.Data["nested"].Should().Be("{\"a\":1}");
    }

    [Test]
    public void ParsePage_LastPage_HasNoCursor()
        => HttpDeployHistoryReader.ParsePage("""{"events":[],"nextCursor":null,"hasMore":false}""").NextCursor.Should().BeNull();

    [TestCase("not json")]
    [TestCase("""{"items":[]}""")]
    [TestCase("[]")]
    public void ParsePage_AnUnexpectedBody_IsAFailedRead(string body)
    {
        var act = () => HttpDeployHistoryReader.ParsePage(body);
        act.Should().Throw<Exception>();
    }

    // ── review M3: HttpDeployHistoryReader stops at a page limit, and says so ──

    [Test]
    public async Task ReadAsync_AllTypesEnded_IsACompleteHistory()
    {
        var reader = Reader(_ => """{"events":[],"nextCursor":null,"hasMore":false}""");
        (await reader.ReadAsync(Guid.NewGuid(), Repo, CancellationToken.None)).IsComplete.Should().BeTrue();
    }

    [Test]
    public async Task ReadAsync_APageLimitHitWithMoreToRead_SetsTheHorizon_AtTheOldestEventRead()
    {
        // Production deploys never end (every page has a next cursor); the other types end at once.
        var requests = 0;
        var reader = Reader(url =>
        {
            if (!url.Contains(Uri.EscapeDataString(RollbackTarget.StageSuccessType)))
                return """{"events":[],"nextCursor":null,"hasMore":false}""";
            var seq = 1000 - Interlocked.Increment(ref requests);
            return $$$"""{"events":[{"id":"e{{{seq}}}","type":"DEPLOY.STAGE.SUCCESS","sequenceNumber":{{{seq}}},"tags":{"repository":"other/repo"}}],"nextCursor":{{{seq}}},"hasMore":true}""";
        });

        var history = await reader.ReadAsync(Guid.NewGuid(), Repo, CancellationToken.None);

        requests.Should().Be(HttpDeployHistoryReader.MaxPagesPerType);
        history.IsComplete.Should().BeFalse();
        history.Horizon.Should().Be(1000 - HttpDeployHistoryReader.MaxPagesPerType,
            "events of another repository still mark how far back the read went");
        history.Events.Should().BeEmpty("only this repository's events are kept");
    }

    [Test]
    public async Task ResolveAsync_ACutShortHistory_WithNothingInTheWindow_IsAFailedRead_NotNoKnownGoodRelease()
    {
        var reader = new FixedReader(new DeployHistory(Array.Empty<DeployHistoryEvent>(), Horizon: 50));
        var r = await ResolveLastKnownGoodReleaseActivity.ResolveAsync(reader, null, Repo, null, RollbackTarget.Mode.LeaveLiveRelease, CancellationToken.None);
        r.Outcome.Should().Be(RollbackTarget.OutcomeQueryFailed);
    }

    private static HttpDeployHistoryReader Reader(Func<string, string> body)
        => new(new HandlerFactory(new BodyHandler(body)),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HttpDeployHistoryReader>.Instance);

    private sealed class BodyHandler(Func<string, string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body(request.RequestUri!.ToString())),
            });
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FixedReader(DeployHistory history) : IDeployHistoryReader
    {
        public Task<DeployHistory> ReadAsync(Guid? tenantId, string repository, CancellationToken ct) => Task.FromResult(history);

        public Task<DeployHistory> ReadRollbackEventsAsync(Guid? tenantId, string repository, CancellationToken ct) => Task.FromResult(history);
    }

    // ── DeploymentPipelineWorkflow.StageDispatchVariables ──

    [Test]
    public void ADeploy_CarriesNoRollbackFields()
    {
        var vars = DeploymentPipelineWorkflow.StageDispatchVariables("staging", true, Repo, "sha", 7, "main", "[\"dev\"]", "ignored");
        vars["operation"].Should().Be("deploy");
        vars.Should().NotContainKeys("targetRef", "targetTag", "reason");
    }

    [Test]
    public void ARollback_CarriesTheTargetAndAReason()
    {
        var vars = DeploymentPipelineWorkflow.StageDispatchVariables("production", false, Repo, "sha", 7, "main", "[]", "good-sha");
        vars["operation"].Should().Be("rollback");
        vars["targetRef"].Should().Be("good-sha");
        vars["targetTag"].Should().Be("");
        vars["reason"].ToString().Should().Contain("production");
    }

    [Test]
    public void ARollbackWithNoTarget_SendsAnEmptyTarget_SoThePromptAsksTheAgentToFindIt()
        => DeploymentPipelineWorkflow.StageDispatchVariables("production", false, Repo, "sha", 7, "main", "[]", null)["targetRef"]
            .Should().Be("");

    private sealed class ThrowingReader : IDeployHistoryReader
    {
        public Task<DeployHistory> ReadAsync(Guid? tenantId, string repository, CancellationToken ct)
            => throw new HttpRequestException("HTTP 503");

        public Task<DeployHistory> ReadRollbackEventsAsync(Guid? tenantId, string repository, CancellationToken ct)
            => throw new HttpRequestException("HTTP 503");
    }
}
