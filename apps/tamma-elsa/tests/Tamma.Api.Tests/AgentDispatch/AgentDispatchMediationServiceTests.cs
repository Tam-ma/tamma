using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Git;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Tests.PromptStore.Published;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.AgentDispatch;

/// <summary>
/// Story 38-2 / Epic 31 P3 — <see cref="AgentDispatchMediationService"/>
/// composition (guard → driver resolution → platform-through-the-abstraction →
/// one DCB event).
///
/// <para><b>P3 note.</b> The pre-swap fixture faked the GitHub-only
/// <c>IGitHubActionsClient</c>. The SETUP moved onto <see cref="IPlatformResolver"/>
/// + <see cref="IGitPlatformActionsClient"/>; every BEHAVIORAL assertion (the
/// guard-first fail-closed order, the typed key-free failure taxonomy with
/// preserved platformStatusCode, only-429-retries dispatch, found=false
/// keep-waiting polls, AC7 terminal-only poll events, the exactly-one-event
/// invariant + tag shapes, credential safety, the exception-guard
/// PLATFORM_ERROR path) is unchanged from the pre-swap fixture — that is the
/// parity claim this file pins. New pins: the typed
/// <c>capability_unsupported</c> dispatch code and the "dispatch accepted but
/// uncorrelated" success arm.</para>
/// </summary>
[TestFixture]
public class AgentDispatchMediationServiceTests
{
    private const string Repo = "acme/widgets";
    private readonly Guid _tenant = Guid.NewGuid();

    private Mock<IGitRepoAuthorizer> _authorizer = null!;
    private Mock<IPlatformResolver> _resolver = null!;
    private Mock<IInstallationRepository> _installations = null!;
    private Mock<IGitPlatformClient> _client = null!;
    private FakePlatformActionsClient _actions = null!;
    private Mock<IActionsResultAggregator> _aggregator = null!;
    private RecordingEventRepository _events = null!;
    private AgentDispatchMediationService _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _authorizer = new Mock<IGitRepoAuthorizer>(MockBehavior.Strict);
        _resolver = new Mock<IPlatformResolver>(MockBehavior.Loose);
        _installations = new Mock<IInstallationRepository>(MockBehavior.Loose);
        _client = new Mock<IGitPlatformClient>(MockBehavior.Loose);
        _actions = new FakePlatformActionsClient();
        _aggregator = new Mock<IActionsResultAggregator>(MockBehavior.Loose);
        _events = new RecordingEventRepository();

        // Default: the workflow-file probe finds the file.
        _client
            .Setup(c => c.GetFileContentAsync(It.IsAny<GetFileContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<byte[]>.FromOk(new byte[] { 1 }));

        ResolveDriver();

        _sut = new AgentDispatchMediationService(
            _authorizer.Object, _resolver.Object, _installations.Object, _aggregator.Object, _events,
            NullLogger<AgentDispatchMediationService>.Instance);
    }

    private void ResolveDriver() => _resolver
        .Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(new MediationDriverResolution(
            new FakePlatformDriver(_client.Object, _actions),
            MediationCredentialSource.TenantInstallation));

    private void NoDriver() => _resolver
        .Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync((MediationDriverResolution?)null);

    private void Allow() => _authorizer
        .Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(GitRepoAuthorization.Allow());

    private void Deny() => _authorizer
        .Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(GitRepoAuthorization.Deny("not authorized"));

    private static DispatchAgentRunRequest DispatchBody() => new()
    { WorkflowFileName = "tamma-agent.yml", Ref = "tamma/issue-7", CorrelationId = "wf-1" };

    // ===================================================================
    // Story 40-3 (AC1) — a successful suspending dispatch writes the durable row
    // ===================================================================

    private (AgentDispatchMediationService Sut, Mock<IAgentRunWaitRecorder> Recorder) WithRecorder()
    {
        var recorder = new Mock<IAgentRunWaitRecorder>();
        recorder.Setup(r => r.RecordAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<DispatchAgentRunRequest>(),
                It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return (new AgentDispatchMediationService(
            _authorizer.Object, _resolver.Object, _installations.Object, _aggregator.Object, _events,
            NullLogger<AgentDispatchMediationService>.Instance, recorder.Object), recorder);
    }

    private static DispatchAgentRunRequest SuspendingBody() => DispatchBody() with
    {
        BookmarkName = "agent-run-x", WorkflowInstanceId = "inst-1", BookmarkTenantId = "t",
    };

    [Test]
    public async Task Trigger_Success_WithBookmark_RecordsTheWaitRow()
    {
        Allow();
        var (sut, recorder) = WithRecorder();
        var body = SuspendingBody();

        var result = await sut.TriggerRunAsync(_tenant, Repo, body);

        result.Success.Should().BeTrue();
        recorder.Verify(r => r.RecordAsync(_tenant, Repo, body, result.DispatchedAt, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Trigger_AcceptedUncorrelated_WithBookmark_RecordsTheWaitRow()
    {
        Allow();
        _actions.OnDispatch = (_, _, _) => PlatformResult<WorkflowRun>.FromError(
            new PlatformError.Unknown("dispatch accepted (204) but the created run could not be correlated"));
        var (sut, recorder) = WithRecorder();

        await sut.TriggerRunAsync(_tenant, Repo, SuspendingBody());

        recorder.Verify(r => r.RecordAsync(_tenant, Repo, It.IsAny<DispatchAgentRunRequest>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Trigger_Failure_NeverRecordsAWaitRow()
    {
        Allow();
        _client
            .Setup(c => c.GetFileContentAsync(It.IsAny<GetFileContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<byte[]>.FromError(new PlatformError.NotFound()));
        var (sut, recorder) = WithRecorder();

        var result = await sut.TriggerRunAsync(_tenant, Repo, SuspendingBody());

        result.Success.Should().BeFalse();
        recorder.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Trigger_Success_WithoutBookmark_RecordsNothing()
    {
        Allow();
        var (sut, recorder) = WithRecorder();

        await sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        recorder.VerifyNoOtherCalls();
    }

    // ===================================================================
    // task=review needs a runner with review mode (1.1.0+)
    // ===================================================================

    private void InstalledWorkflow(string content) => _client
        .Setup(c => c.GetFileContentAsync(It.IsAny<GetFileContentRequest>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(PlatformResult<byte[]>.FromOk(System.Text.Encoding.UTF8.GetBytes(content)));

    // A review is dispatched on the base branch; the branch it reviews is only an input.
    private const string BaseBranch = "main";
    private const string WorkBranch = "tamma/issue-7";

    private static DispatchAgentRunRequest ReviewBody() => DispatchBody() with
    {
        Ref = BaseBranch,
        Inputs = new Dictionary<string, string> { ["task"] = "review", ["branch_name"] = WorkBranch },
    };

    // ===================================================================
    // Final acceptance's exact strings: the last verdict on this issue is sent back
    // (Desktop #574: the mutation runs happen once)
    // ===================================================================

    private static readonly string MovedSha = Tamma.Core.Acceptance.ExactStrings.Sha256("Moved.");

    private DomainEvent ExactVerdict(int issue, string outcome, long sequence, string repo = Repo) => new()
    {
        Type = Tamma.Activities.AgentDispatch.Models.AgentRunTestEventTypes.ExactStringChecked,
        TenantId = _tenant,
        SequenceNumber = sequence,
        IssueNumber = issue,
        Tags = JsonSerializer.Serialize(new { repository = repo, issueNumber = issue.ToString() }),
        Data = JsonSerializer.Serialize(new
        {
            id = "ASK-1.1", outcome, places = 1, capHit = false, textSha256 = MovedSha, changeSha256 = new string('c', 64),
            files = new[] { new { path = "src/app.js", sha256 = new string('a', 64) } }, reused = false,
        }),
    };

    private static DispatchAgentRunRequest ExactReviewBody() => ReviewBody() with
    {
        Inputs = new Dictionary<string, string>
        {
            ["task"] = "review", ["branch_name"] = WorkBranch, ["issue_number"] = "7",
            // A previous verdict in the caller's plan is never kept: only a recorded one is.
            ["plan_json"] = """{"baseBranch":"main","exactStrings":[{"id":"ASK-1.1","item":"ASK-1","text":"Moved.","previous":{"outcome":"proven","files":[]}},{"id":"ASK-1.2","item":"ASK-1","text":"Other"}]}""",
        },
    };

    [Test]
    public async Task Trigger_ReviewWithExactStrings_SendsTheLastVerdictOnThisIssue()
    {
        Allow();
        InstalledWorkflow($"# tamma-runner-version: {new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version}\n");
        _events.Stored.AddRange(new[]
        {
            ExactVerdict(7, "not_proven", 10),
            ExactVerdict(7, "proven", 20),
            ExactVerdict(8, "not_proven", 30),
            ExactVerdict(7, "not_proven", 40, repo: "acme/other"),
            ExactVerdict(7, "not_measured", 50),
        });

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ExactReviewBody());

        result.Success.Should().BeTrue();
        _events.QueriedTenants.Should().Equal(_tenant);
        _events.QueriedIssues.Should().Equal(7);
        var strings = JsonDocument.Parse(_actions.DispatchCalls.Single().Request.Inputs["plan_json"]).RootElement.GetProperty("exactStrings");
        var previous = strings[0].GetProperty("previous");
        previous.GetProperty("outcome").GetString().Should().Be("proven", "the newest verdict about the code on this repository and issue");
        previous.GetProperty("files")[0].GetProperty("path").GetString().Should().Be("src/app.js");
        previous.GetProperty("change_sha256").GetString().Should().Be(new string('c', 64));
        strings[1].TryGetProperty("previous", out _).Should().BeFalse("no verdict was recorded for this string");
    }

    [Test]
    public async Task Trigger_ReviewWithExactStrings_WhenTheVerdictsCannotBeRead_KeepsNoneAndStillDispatches()
    {
        Allow();
        InstalledWorkflow($"# tamma-runner-version: {new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version}\n");
        _events.QueryFails = true;

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ExactReviewBody());

        result.Success.Should().BeTrue();
        var strings = JsonDocument.Parse(_actions.DispatchCalls.Single().Request.Inputs["plan_json"]).RootElement.GetProperty("exactStrings");
        strings[0].TryGetProperty("previous", out _).Should().BeFalse("the runner measures every string again");
    }

    [Test]
    public async Task Trigger_ReviewWithExactStrings_WhenTheVerdictsDoNotFitTheInputs_KeepsNoneAndStillDispatches()
    {
        Allow();
        InstalledWorkflow($"# tamma-runner-version: {new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version}\n");
        var many = Enumerable.Range(0, 400).Select(i => new { path = $"src/f{i:D4}/{new string('p', 120)}.js", sha256 = new string('a', 64) }).ToArray();
        var big = ExactVerdict(7, "proven", 10);
        big.Data = JsonSerializer.Serialize(new { id = "ASK-1.1", outcome = "proven", places = 1, capHit = false, textSha256 = MovedSha, changeSha256 = new string('c', 64), files = many, reused = false });
        _events.Stored.Add(big);

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ExactReviewBody());

        result.Success.Should().BeTrue();
        var strings = JsonDocument.Parse(_actions.DispatchCalls.Single().Request.Inputs["plan_json"]).RootElement.GetProperty("exactStrings");
        strings[0].TryGetProperty("previous", out _).Should().BeFalse("a plan over GitHub's input limit would not dispatch");
    }

    [TestCase("# tamma-runner-version: 1.0.0\nname: Tamma Agent\n")]
    [TestCase("# tamma-runner-version: 1.1.0\nname: Tamma Agent\n")]
    [TestCase("name: Tamma Agent\n")]
    [TestCase("# tamma-runner-version: banana\n")]
    public async Task Trigger_Review_OnARunnerWithoutReviewMode_IsRefused_NeverDispatched(string installed)
    {
        Allow();
        InstalledWorkflow(installed);

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ReviewBody());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated);
        result.FailureReason.Should().Contain("1.2.0");
        _actions.DispatchCalls.Should().BeEmpty("an old runner implements and pushes, or runs the reviewed branch's own scripts");
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.RunTriggeredFailed);
    }

    [Test]
    public async Task Trigger_Review_WhenTheRunnerCannotBeRead_IsRefused()
    {
        Allow();
        _client
            .Setup(c => c.GetFileContentAsync(It.IsAny<GetFileContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<byte[]>.FromError(new PlatformError.Unknown("boom")));

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ReviewBody());

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated);
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [TestCase("1.2.0")]
    [TestCase("1.2.3")]
    [TestCase("2.0.0")]
    public async Task Trigger_Review_OnAReviewCapableRunner_Dispatches(string version)
    {
        Allow();
        InstalledWorkflow($"# tamma-runner-version: {version}\nname: Tamma Agent\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ReviewBody());

        result.Success.Should().BeTrue();
        _actions.DispatchCalls.Should().ContainSingle();
    }

    [Test]
    public async Task Trigger_Implement_OnAnOldRunner_StillDispatches()
    {
        Allow();
        InstalledWorkflow("# tamma-runner-version: 1.0.0\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo,
            DispatchBody() with { Inputs = new Dictionary<string, string> { ["task"] = "implement" } });

        result.Success.Should().BeTrue();
    }

    // ===================================================================
    // task=security-scan needs a runner with the scan (1.2.0+)
    // ===================================================================

    private static DispatchAgentRunRequest ScanBody() => DispatchBody() with
    {
        Ref = BaseBranch,
        Inputs = new Dictionary<string, string> { ["task"] = "security-scan", ["branch_name"] = WorkBranch },
    };

    // ===================================================================
    // A review or scan never runs the workflow of the branch it judges
    // ===================================================================

    [TestCase("review")]
    [TestCase("security-scan")]
    public async Task Trigger_ReadOnlyTask_OnTheBranchItJudges_IsRefused_NeverDispatched(string task)
    {
        Allow();
        InstalledWorkflow($"# tamma-runner-version: {new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version}\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody() with
        {
            Ref = WorkBranch,
            Inputs = new Dictionary<string, string> { ["task"] = task, ["branch_name"] = WorkBranch },
        });

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        result.FailureReason.Should().Contain("base branch");
        _actions.DispatchCalls.Should().BeEmpty("the branch under review would supply the workflow that judges it");
    }

    private void DefaultBranchIs(string branch) => _client
        .Setup(c => c.GetRepoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(PlatformResult<Tamma.Platforms.Abstractions.Models.Repo>.FromOk(
            new Tamma.Platforms.Abstractions.Models.Repo("github.com", "o", "r", branch, false, null, "", "")));

    private static DispatchAgentRunRequest DefaultBranchReview(string task = "review") => DispatchBody() with
    {
        Ref = BaseBranch,
        Inputs = new Dictionary<string, string> { ["task"] = task, ["branch_name"] = BaseBranch },
    };

    [Test]
    public async Task Trigger_Review_OfTheDefaultBranchItself_IsDispatched_OnRunner170()
    {
        // Final acceptance on a split parent: the children are merged, so the trusted
        // default branch is what is judged.
        Allow();
        DefaultBranchIs(BaseBranch);
        InstalledWorkflow("# tamma-runner-version: 1.7.0\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DefaultBranchReview());

        result.Success.Should().BeTrue(result.FailureReason);
        _actions.DispatchCalls.Should().ContainSingle();
    }

    [Test]
    public async Task Trigger_Review_OfTheDefaultBranchItself_OnAnOlderRunner_IsRefused()
    {
        Allow();
        DefaultBranchIs(BaseBranch);
        InstalledWorkflow("# tamma-runner-version: 1.6.0\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DefaultBranchReview());

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated);
        result.FailureReason.Should().Contain("1.7.0");
        _actions.DispatchCalls.Should().BeEmpty("an older runner refuses a review with no diff");
    }

    [Test]
    public async Task Trigger_ReadOnlyTask_OnItsOwnBranch_ThatIsNotTheDefault_IsRefused()
    {
        Allow();
        DefaultBranchIs("trunk");
        InstalledWorkflow("# tamma-runner-version: 1.7.0\n");

        var review = await _sut.TriggerRunAsync(_tenant, Repo, DefaultBranchReview());
        review.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);

        DefaultBranchIs(BaseBranch);
        var scan = await _sut.TriggerRunAsync(_tenant, Repo, DefaultBranchReview("security-scan"));
        scan.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected, "only a review may judge the default branch itself");
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [TestCase("review")]
    [TestCase("security-scan")]
    public async Task Trigger_ReadOnlyTask_WithNoBranchToCompare_IsRefused(string task)
    {
        Allow();
        var result = await _sut.TriggerRunAsync(_tenant, Repo,
            DispatchBody() with { Inputs = new Dictionary<string, string> { ["task"] = task } });

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        _actions.DispatchCalls.Should().BeEmpty("it cannot be shown that the run is not on the branch it judges");
    }

    [TestCase("review")]
    [TestCase("security-scan")]
    public async Task Trigger_ReadOnlyTask_ProbesTheRunnerVersionOnTheBaseBranch_AndDispatchesThere(string task)
    {
        Allow();
        // The branch under review claims a new runner; the base branch has an old one.
        _client
            .Setup(c => c.GetFileContentAsync(It.Is<GetFileContentRequest>(r => r.Ref == WorkBranch), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<byte[]>.FromOk(System.Text.Encoding.UTF8.GetBytes("# tamma-runner-version: 9.9.9\n")));
        _client
            .Setup(c => c.GetFileContentAsync(It.Is<GetFileContentRequest>(r => r.Ref == BaseBranch), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<byte[]>.FromOk(System.Text.Encoding.UTF8.GetBytes("# tamma-runner-version: 1.0.0\n")));
        var body = DispatchBody() with
        {
            Ref = BaseBranch,
            Inputs = new Dictionary<string, string> { ["task"] = task, ["branch_name"] = WorkBranch },
        };

        var refused = await _sut.TriggerRunAsync(_tenant, Repo, body);

        refused.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated,
            "the version that counts is the base branch's; a crafted branch cannot pass the gate by claiming one");
        _client.Verify(c => c.GetFileContentAsync(It.Is<GetFileContentRequest>(r => r.Ref == WorkBranch), It.IsAny<CancellationToken>()), Times.Never);

        InstalledWorkflow($"# tamma-runner-version: {new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version}\n");
        var dispatched = await _sut.TriggerRunAsync(_tenant, Repo, body);

        dispatched.Success.Should().BeTrue();
        var call = _actions.DispatchCalls.Should().ContainSingle().Subject;
        call.Request.Ref.Should().Be(BaseBranch, "the base branch's workflow file runs");
        call.Request.Inputs!["branch_name"].Should().Be(WorkBranch, "the branch under review is passed as data");
    }

    [Test]
    public void Discovery_PicksTheRunThatNamesTheSession_AndNeverAnotherSessionsRun()
    {
        var t0 = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        static WorkflowRun Run(string id, DateTimeOffset at, string? title) =>
            new(id, "completed", "success", "u", at, at, null, ".github/workflows/tamma-agent.yml", "workflow_dispatch", title);
        var runs = new[] // newest first, all on the shared base branch
        {
            Run("3", t0.AddSeconds(40), "Tamma agent — issue #9 (review) [adl-9-review-security-0]"),
            Run("2", t0.AddSeconds(20), "Tamma agent — issue #7 (review) [adl-7-review-security-0]"),
            Run("1", t0.AddMinutes(-30), "Tamma agent — issue #7 (review) [adl-7-review-security-0]"),
        };

        AgentDispatchMediationService.PickDiscoveredRun(runs, t0.UtcDateTime, "adl-7-review-security-0")!.RunId.Should().Be("2");
        AgentDispatchMediationService.PickDiscoveredRun(runs, t0.UtcDateTime, "adl-9-review-security-0")!.RunId.Should().Be("3");
        AgentDispatchMediationService.PickDiscoveredRun(runs, t0.UtcDateTime, "adl-8-review-security-0").Should().BeNull(
            "a run that names another session is never taken as this one's");

        // An older runner's run names no session: taken by dispatch time, as before.
        var untitled = new[] { Run("5", t0.AddSeconds(5), "Tamma agent — issue #7 (implement)") };
        AgentDispatchMediationService.PickDiscoveredRun(untitled, t0.UtcDateTime, "adl-7-task-0")!.RunId.Should().Be("5");
    }

    [TestCase("# tamma-runner-version: 1.1.0\nname: Tamma Agent\n")]
    [TestCase("# tamma-runner-version: 1.0.0\nname: Tamma Agent\n")]
    [TestCase("name: Tamma Agent\n")]
    public async Task Trigger_SecurityScan_OnARunnerWithoutTheScan_IsRefused_NeverDispatched(string installed)
    {
        Allow();
        InstalledWorkflow(installed);

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ScanBody());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated);
        result.FailureReason.Should().Contain("1.2.0").And.Contain("security scan");
        _actions.DispatchCalls.Should().BeEmpty("an older runner would run the scan task as an implement run with write access");
    }

    [TestCase("1.2.0")]
    [TestCase("2.0.0")]
    public async Task Trigger_SecurityScan_OnAScanCapableRunner_Dispatches(string version)
    {
        Allow();
        InstalledWorkflow($"# tamma-runner-version: {version}\nname: Tamma Agent\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ScanBody());

        result.Success.Should().BeTrue();
        _actions.DispatchCalls.Should().ContainSingle();
    }

    // Conflict resolution runs the trusted base workflow and requires runner 1.4.0.
    private static DispatchAgentRunRequest ResolveBody() => DispatchBody() with
    {
        Ref = BaseBranch,
        Inputs = new Dictionary<string, string> { ["task"] = "resolve-conflicts", ["branch_name"] = WorkBranch },
    };

    [TestCase("# tamma-runner-version: 1.3.0\nname: Tamma Agent\n")]
    [TestCase("name: Tamma Agent\n")]
    public async Task Trigger_ResolveConflicts_OnAnOlderRunner_IsRefused(string installed)
    {
        Allow();
        InstalledWorkflow(installed);

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ResolveBody());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated);
        result.FailureReason.Should().Contain("1.4.0").And.Contain("Upgrade to runner 1.25.0");
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [Test]
    public async Task Trigger_ResolveConflicts_OnTheBase_With_A_1_4_Runner_Dispatches()
    {
        Allow();
        InstalledWorkflow("# tamma-runner-version: 1.4.0\nname: Tamma Agent\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, ResolveBody());

        result.Success.Should().BeTrue();
        _actions.DispatchCalls.Should().ContainSingle();
    }

    // The debug flows' read-only investigation needs runner 1.8.0: older runners push.
    private static DispatchAgentRunRequest InvestigateBody() => DispatchBody() with
    {
        Ref = BaseBranch,
        Inputs = new Dictionary<string, string> { ["task"] = "investigate", ["branch_name"] = BaseBranch },
    };

    [TestCase("# tamma-runner-version: 1.7.0\nname: Tamma Agent\n")]
    [TestCase("name: Tamma Agent\n")]
    public async Task Trigger_Investigate_OnAnOlderRunner_IsRefused(string installed)
    {
        Allow();
        InstalledWorkflow(installed);

        var result = await _sut.TriggerRunAsync(_tenant, Repo, InvestigateBody());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated);
        result.FailureReason.Should().Contain("1.8.0");
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [Test]
    public async Task Trigger_Investigate_With_A_1_8_Runner_Dispatches()
    {
        Allow();
        InstalledWorkflow("# tamma-runner-version: 1.8.0\nname: Tamma Agent\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, InvestigateBody());

        result.Success.Should().BeTrue();
        _actions.DispatchCalls.Should().ContainSingle();
    }

    [Test]
    public void TheShippedRunner_SupportsInvestigate()
    {
        var shipped = new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version;
        AgentDispatchMediationService.RunnerSupports(shipped, AgentDispatchMediationService.InvestigateRunnerVersion).Should().BeTrue();
    }

    [Test]
    public void TheShippedRunner_SupportsResolveConflicts()
    {
        var shipped = new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version;
        AgentDispatchMediationService.RunnerSupports(shipped, AgentDispatchMediationService.ResolveConflictsRunnerVersion).Should().BeTrue();
    }

    // db flow: database and migration-review tasks need runner 1.9.0; an older one would
    // run them as "implement the plan" with write access.
    private static DispatchAgentRunRequest DbBody(string task) => DispatchBody() with
    {
        Ref = BaseBranch,
        Inputs = new Dictionary<string, string> { ["task"] = task, ["branch_name"] = BaseBranch },
    };

    [TestCase("db-read")]
    [TestCase("db-write")]
    [TestCase("review-migration")]
    [TestCase("write-migration")]
    public async Task Trigger_DbFlowTask_OnAnOlderRunner_IsRefused(string task)
    {
        Allow();
        InstalledWorkflow("# tamma-runner-version: 1.8.0\nname: Tamma Agent\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DbBody(task));

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated);
        result.FailureReason.Should().Contain("1.9.0");
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [Test]
    public async Task Trigger_DbFlowTask_On_A_1_9_Runner_Dispatches()
    {
        Allow();
        InstalledWorkflow("# tamma-runner-version: 1.9.0\nname: Tamma Agent\n");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DbBody("db-dry-run"));

        result.Success.Should().BeTrue();
        _actions.DispatchCalls.Should().ContainSingle();
    }

    [Test]
    public void TheShippedRunner_SupportsTheDbFlow()
    {
        var shipped = new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version;
        AgentDispatchMediationService.RunnerSupports(shipped, AgentDispatchMediationService.DbFlowRunnerVersion).Should().BeTrue();
        AgentDispatchMediationService.IsDbFlowTask(new Dictionary<string, string> { ["task"] = "implement" }).Should().BeFalse();
    }

    [Test]
    public void TheShippedRunner_SupportsBothReadOnlyTasks()
    {
        var shipped = new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version;
        AgentDispatchMediationService.RunnerSupports(shipped, AgentDispatchMediationService.ReviewRunnerVersion).Should().BeTrue();
        AgentDispatchMediationService.RunnerSupports(shipped, AgentDispatchMediationService.SecurityScanRunnerVersion).Should().BeTrue();
        AgentDispatchMediationService.RequiredRunnerVersion(new Dictionary<string, string> { ["task"] = "implement" }).Should().BeNull();
    }

    // The engine's is-supported check and this refusal must name the same platforms: the
    // engine skips the review panel (with an audit event) exactly where a review would be refused.
    [TestCase("review")]
    [TestCase("security-scan")]
    public async Task ReadOnlyTasks_AreRefusedOnExactlyThePlatformsTheEngineSkips(string task)
    {
        Allow();
        InstalledWorkflow($"# tamma-runner-version: {new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version}\n");
        foreach (var kind in Enum.GetValues<PlatformKind>())
        {
            _actions.DispatchCalls.Clear();
            _resolver
                .Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MediationDriverResolution(
                    new FakePlatformDriver(_client.Object, _actions) { Kind = kind },
                    MediationCredentialSource.TenantInstallation));

            var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody() with
            {
                Ref = BaseBranch,
                Inputs = new Dictionary<string, string> { ["task"] = task, ["branch_name"] = WorkBranch },
            });

            var engineSkips = Tamma.Activities.ADL.CheckReadOnlyRunSupportedActivity.PlatformsWithoutReadOnlyRuns
                .Contains(Tamma.Platforms.PlatformResolver.ToWireKind(kind));
            result.Success.Should().Be(!engineSkips, $"{kind} / {task}");
            if (engineSkips)
            {
                result.FailureCode.Should().Be(AgentDispatchFailureCodes.CapabilityUnsupported,
                    "RUNNER_OUTDATED means \"upgrade the runner\"; there is none to upgrade here");
                result.FailureReason.Should().Contain("no read-only");
                _actions.DispatchCalls.Should().BeEmpty();
            }
        }
    }

    // ===================================================================
    // Cross-tenant guard (AC2) — FIRST, fail-closed
    // ===================================================================

    [Test]
    public async Task Trigger_GuardDenied_403Code_PlatformNeverCalled_OneFailedEvent()
    {
        Deny();

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RepoNotAuthorized);
        result.CredentialSource.Should().BeNull("no driver is resolved on a guard denial");
        _actions.DispatchCalls.Should().BeEmpty("the guard runs BEFORE any platform call");
        _resolver.Verify(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);

        _events.Appended.Should().ContainSingle();
        var evt = _events.Appended.Single();
        evt.Type.Should().Be(AgentDispatchEventTypes.RunTriggeredFailed);
        evt.Tags.Should().Contain(AgentDispatchFailureCodes.RepoNotAuthorized);
        result.ToHttpResult().Let(StatusOf).Should().Be(403);
    }

    [Test]
    public async Task GetRun_GuardDenied_403_PlatformNeverCalled()
    {
        Deny();

        var result = await _sut.GetRunAsync(_tenant, Repo, 55, "wf-1");

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RepoNotAuthorized);
        _actions.GetRunCalls.Should().Be(0);
        result.ToHttpResult().Let(StatusOf).Should().Be(403);
    }

    [Test]
    public async Task Collect_GuardDenied_403_AggregatorNeverCalled()
    {
        Deny();

        var result = await _sut.CollectResultsAsync(_tenant, Repo, 55, new CollectAgentRunRequest { CorrelationId = "wf-1" });

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RepoNotAuthorized);
        _aggregator.Verify(a => a.AggregateAsync(
            It.IsAny<IGitPlatformDriver>(), It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<CollectAgentRunRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        result.ToHttpResult().Let(StatusOf).Should().Be(403);
    }

    // ===================================================================
    // Dispatch (AC4/AC6) — happy + typed failures
    // ===================================================================

    [Test]
    public async Task Trigger_Success_EmitsOneSuccessEvent_InstallationLabel()
    {
        Allow();

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.Success.Should().BeTrue();
        result.CredentialSource.Should().Be(AgentDispatchCredentialSources.Installation);
        _actions.DispatchCalls.Should().HaveCount(1);
        _actions.DispatchCalls[0].Owner.Should().Be("acme");
        _actions.DispatchCalls[0].Repo.Should().Be("widgets");
        result.WorkflowRunUrl.Should().Be("https://ci/run/1",
            "P1's pollable-run dispatch lets mediation surface the run URL (pre-swap: always null)");

        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.RunTriggeredSuccess);
        result.ToHttpResult().Let(StatusOf).Should().Be(200);
        AssertTags(_events.Appended.Single(), AgentDispatchEventTypes.RunTriggerOperation, "installation", "wf-1");
    }

    [Test]
    public async Task Trigger_DispatchAcceptedButUncorrelated_IsSuccess_NoRunUrl()
    {
        // The GitHub driver's typed "dispatch accepted (204) but the created
        // run could not be correlated" — the dispatch HAPPENED; pre-swap this
        // was the plain 204 success with no run URL (monitor discovers it).
        Allow();
        _actions.OnDispatch = (_, _, _) => PlatformResult<WorkflowRun>.FromError(
            new PlatformError.Unknown("dispatch accepted (204) but the created run could not be correlated"));

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.Success.Should().BeTrue();
        result.WorkflowRunUrl.Should().BeNull();
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.RunTriggeredSuccess);
    }

    [Test]
    public async Task Trigger_WorkflowMissing_200SuccessFalse_WorkflowNotFound()
    {
        Allow();
        _client
            .Setup(c => c.GetFileContentAsync(It.IsAny<GetFileContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<byte[]>.FromError(new PlatformError.NotFound()));

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.WorkflowNotFound);
        // Story 40-1 AC7 — the dead end now names the install action, not a bare "add the template".
        result.FailureReason.Should().Contain($"POST /api/v1/repos/{Repo}/runner/install");
        _actions.DispatchCalls.Should().BeEmpty();
        result.ToHttpResult().Let(StatusOf).Should().Be(200, "expected platform failures ride inside 200 success:false");
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.RunTriggeredFailed);
    }

    [Test]
    public async Task Trigger_NoDriverResolved_200SuccessFalse_ActionsNotConfigured()
    {
        Allow();
        NoDriver();

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.ActionsNotConfigured);
        result.ToHttpResult().Let(StatusOf).Should().Be(200, "no 503 token path — the credential is internal to the driver");
    }

    [Test]
    public async Task Trigger_DriverWithoutActionsSurface_ActionsNotConfigured()
    {
        Allow();
        _resolver
            .Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediationDriverResolution(
                new FakePlatformDriver(_client.Object, actions: null),
                MediationCredentialSource.TenantInstallation));

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.ActionsNotConfigured);
    }

    [Test]
    public async Task Trigger_403_DispatchRejected_PreservesPlatformStatusCode()
    {
        Allow();
        _actions.OnDispatch = (_, _, _) => PlatformResult<WorkflowRun>.FromError(new PlatformError.PermissionDenied());

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        result.PlatformStatusCode.Should().Be(403);
        ((int)StatusOf(result.ToHttpResult())).Should().BeLessThan(500, "a raw 5xx must NEVER leak");
    }

    [Test]
    public async Task Trigger_CapabilityUnsupported_SurfacesExactTypedCode()
    {
        Allow();
        _actions.OnDispatch = (_, _, _) => PlatformResult<WorkflowRun>.FromError(
            new PlatformError.InvalidRequest(PlatformErrorText.CapabilityUnsupportedCode, "no CI dispatch here"));

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.CapabilityUnsupported,
            "the typed refusal must never be coarsened into PLATFORM_ERROR (plan §4)");
    }

    [Test]
    public async Task Trigger_RetriesOnRateLimit_ThenSucceeds()
    {
        Allow();
        var attempts = 0;
        _actions.OnDispatch = (_, _, _) =>
        {
            attempts++;
            return attempts < 2
                ? PlatformResult<WorkflowRun>.FromError(new PlatformError.RateLimited(null))
                : PlatformResult<WorkflowRun>.FromOk(FakePlatformActionsClient.Run(id: "9", status: "queued", conclusion: null));
        };

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.Success.Should().BeTrue();
        attempts.Should().Be(2);
    }

    [Test]
    public async Task Trigger_503_DoesNotRetry_SingleAttempt_TypedFailure()
    {
        // Review finding 4 — a 503 may arrive AFTER the platform already queued
        // the run, so the NON-idempotent dispatch must NOT auto-retry it (only
        // a rate-limit is retried). One attempt ⇒ one typed PLATFORM_ERROR.
        Allow();
        var attempts = 0;
        _actions.OnDispatch = (_, _, _) => { attempts++; return PlatformResult<WorkflowRun>.FromServiceUnavailable(); };

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        attempts.Should().Be(1, "an ambiguous 5xx dispatch must be tried exactly once (may already be queued)");
        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.PlatformError);
        result.PlatformStatusCode.Should().Be(503);
        ((int)StatusOf(result.ToHttpResult())).Should().BeLessThan(500, "a raw 5xx must NEVER leak");
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.RunTriggeredFailed);
    }

    // ===================================================================
    // Discover / poll (AC4)
    // ===================================================================

    [Test]
    public async Task GetRun_Found_Returns200_Found_OnePolledEvent()
    {
        Allow();
        _actions.RunsById["55"] = FakePlatformActionsClient.Run(id: "55", status: "completed", conclusion: "success", url: "https://gh/run/55");

        var result = await _sut.GetRunAsync(_tenant, Repo, 55, "wf-1");

        result.Success.Should().BeTrue();
        result.Found.Should().BeTrue();
        result.RunId.Should().Be(55);
        result.Status.Should().Be("completed");
        result.Conclusion.Should().Be("success");
        result.ToHttpResult().Let(StatusOf).Should().Be(200);
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.RunPolledSuccess);
    }

    [Test]
    public async Task GetRun_NotVisibleYet_Returns200_FoundFalse_NoEvent()
    {
        Allow(); // RunsById empty ⇒ GetRunStatusAsync answers NotFound.

        var result = await _sut.GetRunAsync(_tenant, Repo, 55, "wf-1");

        result.Success.Should().BeTrue("a not-yet-visible run is a successful poll the monitor keeps waiting on");
        result.Found.Should().BeFalse();
        result.ToHttpResult().Let(StatusOf).Should().Be(200);
        _events.Appended.Should().BeEmpty("AC7 — a non-terminal (not-found) poll emits no DCB event");
    }

    [Test]
    public async Task GetRun_InProgress_Returns200_Found_NoEvent()
    {
        Allow();
        _actions.RunsById["55"] = FakePlatformActionsClient.Run(id: "55", status: "in_progress", conclusion: null, url: "https://gh/run/55");

        var result = await _sut.GetRunAsync(_tenant, Repo, 55, "wf-1");

        result.Success.Should().BeTrue();
        result.Found.Should().BeTrue();
        result.Status.Should().Be("in_progress");
        _events.Appended.Should().BeEmpty("AC7 — a routine in-progress poll emits no DCB event");
    }

    [Test]
    public async Task Discover_InProgressRun_ReturnsLatest_NoEvent()
    {
        Allow();
        _actions.DefaultListRuns = new[]
        {
            FakePlatformActionsClient.Run(id: "77", status: "in_progress", conclusion: null),
        };

        var result = await _sut.DiscoverRunAsync(_tenant, Repo, "tamma/issue-7", DateTime.UtcNow.AddMinutes(-1), "wf-1", null);

        result.Found.Should().BeTrue();
        result.RunId.Should().Be(77);
        _events.Appended.Should().BeEmpty("AC7 — discovering an in-progress run is a non-terminal poll (no event)");
    }

    [Test]
    public async Task Discover_TerminalRun_EmitsOnePolledEvent()
    {
        Allow();
        _actions.DefaultListRuns = new[]
        {
            FakePlatformActionsClient.Run(id: "88", status: "completed", conclusion: "success"),
        };

        var result = await _sut.DiscoverRunAsync(_tenant, Repo, "tamma/issue-7", DateTime.UtcNow.AddMinutes(-1), "wf-1", null);

        result.Found.Should().BeTrue();
        result.RunId.Should().Be(88);
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.RunPolledSuccess);
    }

    [Test]
    public async Task Discover_RunOlderThanDispatchWindow_FoundFalse()
    {
        Allow();
        _actions.DefaultListRuns = new[]
        {
            FakePlatformActionsClient.Run(id: "12", status: "completed", conclusion: "success",
                started: DateTimeOffset.UtcNow.AddHours(-2)),
        };

        var result = await _sut.DiscoverRunAsync(_tenant, Repo, "tamma/issue-7", DateTime.UtcNow.AddMinutes(-1), "wf-1", null);

        result.Found.Should().BeFalse("a stale run from before the dispatch window is not OUR run");
    }

    [Test]
    public async Task Discover_ListsOnlyDispatchRunsOfTheRunnerFile_ByDefault()
    {
        Allow();

        await _sut.DiscoverRunAsync(_tenant, Repo, "tamma/issue-7", DateTime.UtcNow.AddMinutes(-1), "wf-1", null);

        _actions.LastListRequest.Should().NotBeNull();
        _actions.LastListRequest!.Branch.Should().Be("tamma/issue-7");
        _actions.LastListRequest.WorkflowFileName.Should().Be(AgentDispatchMediationService.DefaultWorkflowFile);
        _actions.LastListRequest.Event.Should().Be("workflow_dispatch");
    }

    [Test]
    public async Task Discover_UsesTheGivenWorkflowFile_AndReportsTheRunsPathAndEvent()
    {
        Allow();
        _actions.DefaultListRuns = new[]
        {
            FakePlatformActionsClient.Run(id: "88", status: "completed", conclusion: "success") with
            {
                WorkflowPath = ".github/workflows/custom-agent.yml",
                Event = "workflow_dispatch",
            },
        };

        var result = await _sut.DiscoverRunAsync(_tenant, Repo, "tamma/issue-7", DateTime.UtcNow.AddMinutes(-1), "wf-1", "custom-agent.yml");

        _actions.LastListRequest!.WorkflowFileName.Should().Be("custom-agent.yml");
        result.Found.Should().BeTrue();
        result.WorkflowPath.Should().Be(".github/workflows/custom-agent.yml");
        result.Event.Should().Be("workflow_dispatch");
    }

    [Test]
    public async Task Discover_OnAPlatformThatCannotFilterByWorkflow_IsAnExplicitFailure()
    {
        Allow();
        _actions.OnListRuns = _ => PlatformResult<IReadOnlyList<WorkflowRun>>.FromError(
            new PlatformError.InvalidRequest(PlatformErrorText.CapabilityUnsupportedCode, "no workflow files"));

        var result = await _sut.DiscoverRunAsync(_tenant, Repo, "tamma/issue-7", DateTime.UtcNow.AddMinutes(-1), "wf-1", null);

        result.Success.Should().BeFalse("an unfiltered pipeline could be anything — never report it as the agent's run");
        result.Found.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.CapabilityUnsupported);
    }

    [Test]
    public async Task Discover_GuardDenied_403_PlatformNeverCalled_OneFailedEvent()
    {
        Deny();

        var result = await _sut.DiscoverRunAsync(_tenant, Repo, "tamma/issue-7", DateTime.UtcNow.AddMinutes(-1), "wf-1", null);

        result.Success.Should().BeFalse();
        result.Found.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RepoNotAuthorized);
        _actions.ListRunsCalls.Should().Be(0, "the guard runs BEFORE any platform read");
        result.ToHttpResult().Let(StatusOf).Should().Be(403);
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.RunPolledFailed);
    }

    // ===================================================================
    // Collect (AC4)
    // ===================================================================

    [Test]
    public async Task Collect_DelegatesToAggregator_WithTheResolvedDriver_EmitsOneCollectedEvent()
    {
        Allow();
        _aggregator
            .Setup(a => a.AggregateAsync(
                It.IsAny<IGitPlatformDriver>(), It.IsAny<Guid?>(), "acme", "widgets", 99,
                It.IsAny<CollectAgentRunRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResultsResult { Success = true, AgentSuccess = true, PrNumber = 7, CredentialSource = "installation" });

        var result = await _sut.CollectResultsAsync(_tenant, Repo, 99, new CollectAgentRunRequest { CorrelationId = "wf-1" });

        result.Success.Should().BeTrue();
        result.AgentSuccess.Should().BeTrue();
        result.PrNumber.Should().Be(7);
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(AgentDispatchEventTypes.ResultsCollectedSuccess);
        result.ToHttpResult().Let(StatusOf).Should().Be(200);
    }

    // ===================================================================
    // Installation resolution (webhook wait-key scoping) — NO DCB event
    // ===================================================================

    [Test]
    public async Task ResolveInstallation_Allowed_ReturnsId_NoEvent()
    {
        Allow();
        _installations
            .Setup(i => i.GetByRepoFullNameAsync(Repo))
            .ReturnsAsync(new GitHubInstallation { InstallationId = 4242, TenantId = _tenant });

        var result = await _sut.ResolveInstallationAsync(_tenant, Repo, "wf-1");

        result.Success.Should().BeTrue();
        result.InstallationId.Should().Be(4242);
        _events.Appended.Should().BeEmpty("an installation lookup is not a run-lifecycle audit event");
    }

    [Test]
    public async Task ResolveInstallation_GuardDenied_403()
    {
        Deny();

        var result = await _sut.ResolveInstallationAsync(_tenant, Repo, "wf-1");

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RepoNotAuthorized);
    }

    // ===================================================================
    // Exception guard (AC6) — PLATFORM_ERROR, never a raw 5xx, one event
    // ===================================================================

    [Test]
    public async Task GuardThrows_TypedPlatformError_OneFailedEvent_No5xx()
    {
        _authorizer
            .Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("installation lookup DB down"));

        Func<Task> act = async () => await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());
        await act.Should().NotThrowAsync("a guard exception must never surface as a raw 5xx");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());
        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.PlatformError);
        result.ToHttpResult().Let(StatusOf).Should().Be(200);
        _events.Appended.Should().OnlyContain(e => e.Type == AgentDispatchEventTypes.RunTriggeredFailed);
        _events.Appended.Should().HaveCount(2);
    }

    [Test]
    public async Task Trigger_TaskCanceled_NotCallerCancellation_TypedPlatformError_OneFailedEvent_No5xx()
    {
        // Review finding 5 — an HttpClient/dispatch TIMEOUT surfaces as a
        // TaskCanceledException whose token is NOT the caller's ct. It must NOT rethrow
        // (raw 500 + skipped FAILED event); it is a typed PLATFORM_ERROR with one event.
        _authorizer
            .Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("HttpClient timeout"));

        using var uncanceled = new CancellationTokenSource(); // NOT cancelled → not a caller cancellation

        Func<Task> act = async () => await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody(), uncanceled.Token);
        await act.Should().NotThrowAsync("a non-caller TaskCanceledException must not surface as a raw 5xx");

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody(), uncanceled.Token);
        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.PlatformError);
        result.ToHttpResult().Let(StatusOf).Should().Be(200);
        _events.Appended.Should().OnlyContain(e => e.Type == AgentDispatchEventTypes.RunTriggeredFailed);
        _events.Appended.Should().HaveCount(2);
    }

    [Test]
    public async Task Trigger_CallerCancellation_Propagates()
    {
        // The counterpart to finding 5 — a genuine CALLER cancellation still propagates.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _authorizer
            .Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        Func<Task> act = async () => await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _events.Appended.Should().BeEmpty("a caller cancellation is not a platform failure — no FAILED event");
    }

    // ===================================================================
    // Credential safety (AC3/AC7) — only the "installation" label surfaces
    // ===================================================================

    [Test]
    public async Task CredentialSafety_OnlyInstallationLabel_NoTokenInEventsOrResult()
    {
        Allow();

        var result = await _sut.TriggerRunAsync(_tenant, Repo, DispatchBody());

        result.CredentialSource.Should().Be("installation");
        var serialized = JsonSerializer.Serialize(result);
        serialized.Should().NotContain("ghs_").And.NotContain("ghp_");
        foreach (var evt in _events.Appended)
        {
            (evt.Tags + evt.Data + evt.Metadata).Should().NotContain("ghs_").And.NotContain("ghp_");
        }
    }

    // ===================================================================
    // Helpers
    // ===================================================================

    private static void AssertTags(DomainEvent evt, string operation, string credentialSource, string correlationId)
    {
        using var doc = JsonDocument.Parse(evt.Tags);
        var root = doc.RootElement;
        root.GetProperty("repo").GetString().Should().Be(Repo);
        root.GetProperty("operation").GetString().Should().Be(operation);
        root.GetProperty("credentialSource").GetString().Should().Be(credentialSource);
        root.GetProperty("correlationId").GetString().Should().Be(correlationId);
        root.TryGetProperty("tenantId", out _).Should().BeTrue();
    }

    private static int StatusOf(Microsoft.AspNetCore.Http.IResult result)
    {
        var prop = result.GetType().GetProperty("StatusCode");
        var value = prop?.GetValue(result);
        return value is int code ? code : 200;
    }

    // ===================================================================
    // The role and action on a dispatch: validated, and the tenant's prompt
    // rides in plan_json. Neither set ⇒ the inputs go out unchanged.
    // ===================================================================

    private sealed class FakePromptRenderer : IAgentRunPromptRenderer
    {
        public List<(Guid Tenant, string Role, string Action, IReadOnlyDictionary<string, string> Vars)> Calls { get; } = new();
        public Func<string, string, string> Render { get; set; } = (role, action) => $"PROMPT {role}/{action}";

        public Task<string> RenderAsync(Guid tenantId, string role, string action,
            IReadOnlyDictionary<string, string> variables, CancellationToken ct)
        {
            Calls.Add((tenantId, role, action, variables));
            return Task.FromResult(Render(role, action));
        }
    }

    private AgentDispatchMediationService WithRenderer(IAgentRunPromptRenderer? renderer) => new(
        _authorizer.Object, _resolver.Object, _installations.Object, _aggregator.Object, _events,
        NullLogger<AgentDispatchMediationService>.Instance, promptRenderer: renderer);

    private static DispatchAgentRunRequest CodingBody(string? role, string? action) => DispatchBody() with
    {
        Inputs = new Dictionary<string, string>
        {
            ["task"] = "implement",
            ["branch_name"] = "tamma/issue-7",
            ["plan_json"] = "{\"id\":\"t1\",\"description\":\"add the endpoint\"}",
            ["agent_config_json"] = "use NUnit",
        },
        Role = role,
        Action = action,
        WorkItemJson = "{\"title\":\"Add endpoint\"}",
    };

    [Test]
    public async Task Trigger_WithRoleAndAction_PutsTheResolvedPromptInPlanJson()
    {
        Allow();
        InstalledWorkflow($"# tamma-runner-version: {new Tamma.Api.Services.Runner.EmbeddedRunnerTemplate().Version}\n");
        var renderer = new FakePromptRenderer();

        var result = await WithRenderer(renderer).TriggerRunAsync(_tenant, Repo, CodingBody("devops", "implement-infrastructure"));

        result.Success.Should().BeTrue();
        renderer.Calls.Should().ContainSingle();
        renderer.Calls[0].Tenant.Should().Be(_tenant);
        renderer.Calls[0].Vars["currentTask"].Should().Contain("add the endpoint");
        renderer.Calls[0].Vars["conventions"].Should().Be("use NUnit");
        renderer.Calls[0].Vars["workItemJson"].Should().Contain("Add endpoint");

        var plan = JsonDocument.Parse(_actions.DispatchCalls.Single().Request.Inputs["plan_json"]).RootElement;
        plan.GetProperty("id").GetString().Should().Be("t1", "the task slice is kept");
        plan.GetProperty(AgentRunRolePrompt.RoleKey).GetString().Should().Be("devops");
        plan.GetProperty(AgentRunRolePrompt.ActionKey).GetString().Should().Be("implement-infrastructure");
        plan.GetProperty(AgentRunRolePrompt.PromptKey).GetString().Should().Be("PROMPT devops/implement-infrastructure");
    }

    [Test]
    public async Task Trigger_WithoutRoleOrAction_SendsTheInputsUnchanged()
    {
        Allow();
        var renderer = new FakePromptRenderer();
        var body = CodingBody(null, null);

        var result = await WithRenderer(renderer).TriggerRunAsync(_tenant, Repo, body);

        result.Success.Should().BeTrue();
        renderer.Calls.Should().BeEmpty();
        _actions.DispatchCalls.Single().Request.Inputs["plan_json"].Should().Be(body.Inputs["plan_json"]);
    }

    [TestCase("developer", null)]
    [TestCase(null, "implement-feature")]
    [TestCase("wizard", "implement-feature")]
    [TestCase("developer", "make-coffee")]
    [TestCase("product_owner", "implement-infrastructure")]
    public async Task Trigger_WithAnInvalidRoleActionPair_IsRejected_AndNothingIsDispatched(string? role, string? action)
    {
        Allow();
        var renderer = new FakePromptRenderer();

        var result = await WithRenderer(renderer).TriggerRunAsync(_tenant, Repo, CodingBody(role, action));

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        renderer.Calls.Should().BeEmpty();
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [Test]
    public async Task Trigger_WhenThePromptCannotBeResolved_FailsClosed()
    {
        Allow();
        var renderer = new FakePromptRenderer { Render = (_, _) => throw new InvalidOperationException("no prompt row") };

        var result = await WithRenderer(renderer).TriggerRunAsync(_tenant, Repo, CodingBody("developer", "implement-feature"));

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        result.FailureReason.Should().Contain("developer/implement-feature").And.NotContain("no prompt row");
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [Test]
    public async Task Trigger_WithRoleButNoPromptStore_FailsClosed()
    {
        Allow();

        var result = await WithRenderer(null).TriggerRunAsync(_tenant, Repo, CodingBody("developer", "implement-feature"));

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [TestCase("# tamma-runner-version: 1.4.0\n")]
    [TestCase("name: Tamma Agent\n")]
    public async Task Trigger_WithRoleAndAnOldOrUnmarkedRunner_RequiresUpgrade(string workflow)
    {
        Allow();
        InstalledWorkflow(workflow);

        var result = await WithRenderer(new FakePromptRenderer())
            .TriggerRunAsync(_tenant, Repo, CodingBody("developer", "implement-feature"));

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.RunnerOutdated);
        result.FailureReason.Should().Contain("1.5.0");
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [TestCase("review")]
    [TestCase("security-scan")]
    [TestCase("resolve-conflicts")]
    public async Task Trigger_WithRoleOnASpecializedTask_RejectsTheIgnoredRole(string task)
    {
        Allow();
        var body = CodingBody("developer", "implement-feature");
        body.Inputs["task"] = task;

        var result = await WithRenderer(new FakePromptRenderer()).TriggerRunAsync(_tenant, Repo, body);

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [Test]
    public async Task Trigger_WithCallerSuppliedRoleMetadata_RejectsThePlan()
    {
        Allow();
        var body = CodingBody(null, null);
        body.Inputs["plan_json"] = """{"tammaPrompt":"caller-supplied instructions"}""";

        var result = await _sut.TriggerRunAsync(_tenant, Repo, body);

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [Test]
    public async Task Trigger_WhenTheCombinedInputsExceedTheLimit_RejectsTheDispatch()
    {
        Allow();
        var body = CodingBody("developer", "implement-feature");
        body.Inputs["agent_config_json"] = new string('c', 35_000);
        var renderer = new FakePromptRenderer { Render = (_, _) => new string('p', 35_000) };

        var result = await WithRenderer(renderer).TriggerRunAsync(_tenant, Repo, body);

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        result.FailureReason.Should().Contain("65535");
        _actions.DispatchCalls.Should().BeEmpty();
    }

    [TestCase("prompt")]
    [TestCase("plan")]
    [TestCase("work item")]
    [TestCase("config")]
    public async Task Trigger_WithACredentialInTheRoleInputs_DoesNotSendOrEchoIt(string source)
    {
        Allow();
        const string credential = "ghp_012345678901234567890123456789012345";
        var body = CodingBody("developer", "implement-feature");
        var renderer = new FakePromptRenderer();
        switch (source)
        {
            case "prompt":
                renderer.Render = (_, _) => credential;
                break;
            case "plan":
                body.Inputs["plan_json"] = JsonSerializer.Serialize(new { text = credential });
                break;
            case "work item":
                body = body with { WorkItemJson = """{"password":"arbitrary credential value"}""" };
                break;
            case "config":
                body.Inputs["agent_config_json"] = JsonSerializer.Serialize(new { text = credential });
                break;
        }

        var result = await WithRenderer(renderer).TriggerRunAsync(_tenant, Repo, body);

        result.FailureCode.Should().Be(AgentDispatchFailureCodes.DispatchRejected);
        result.FailureReason.Should().NotContain(credential).And.NotContain("arbitrary credential value");
        _actions.DispatchCalls.Should().BeEmpty();
    }

    private static Mock<IAgentResolverService> AgentWithSystemPrompt(string systemPrompt)
    {
        var agents = new Mock<IAgentResolverService>(MockBehavior.Strict);
        agents.Setup(a => a.ResolveForRoleAsync("developer", "implement-feature", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedAgentConfig
            {
                Role = "developer",
                Handle = "dev",
                Provider = "anthropic",
                Model = "m",
                SystemPrompt = systemPrompt,
            });
        return agents;
    }

    [Test]
    public async Task PromptRenderer_UsesOnlyTheActingTenantsOverride()
    {
        var tenantWithoutOverride = Guid.NewGuid();
        var repo = new Mock<IPromptRepository>(MockBehavior.Strict);
        repo.Setup(r => r.GetByTenantAsync(_tenant, "role-action", "developer", "implement-feature"))
            .ReturnsAsync(new PromptOverride { Template = "Tenant override for {{role}}.", SystemPrompt = "Tenant preamble." });
        repo.Setup(r => r.GetByTenantAsync(tenantWithoutOverride, "role-action", "developer", "implement-feature"))
            .ReturnsAsync((PromptOverride?)null);
        repo.Setup(r => r.GetByTenantAsync(tenantWithoutOverride, "role-system", "developer", null))
            .ReturnsAsync((PromptOverride?)null);
        var renderer = new PromptStoreAgentRunPromptRenderer(
            new PromptStoreService(repo.Object, MadeUpPrompts.State()), AgentWithSystemPrompt("Agent preamble.").Object);
        var variables = AgentRunRolePrompt.Variables("developer", null, null);

        var own = await renderer.RenderAsync(_tenant, "developer", "implement-feature", variables, default);
        var other = await renderer.RenderAsync(tenantWithoutOverride, "developer", "implement-feature", variables, default);

        own.Should().Be("Agent preamble.\n\nTenant override for developer.");
        other.Should().StartWith("Agent preamble.\n\nMade-up task developer/implement-feature.").And.NotContain("Tenant override");
    }

    [Test]
    public void ThePlansValues_ArePromptVariables_AndNeverReplaceTheRunsOwn()
    {
        var variables = AgentRunRolePrompt.Variables("developer", "the issue", new Dictionary<string, string>
        {
            ["plan_json"] = """{"task":"revert","change":{"sha":"abc"},"runs":3,"none":null,"role":"admin","workItemJson":"other"}""",
        });

        variables["task"].Should().Be("revert");
        variables["change"].Should().Be("""{"sha":"abc"}""");
        variables["runs"].Should().Be("3");
        variables.Should().NotContainKey("none", "a prompt that needs it must fail before the run");
        variables["role"].Should().Be("developer");
        variables["workItemJson"].Should().Be("the issue");
    }

    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[1]")]
    [TestCase("""{"a":1,"a":2}""")]
    public void APlanThatIsNotAnObject_AddsNoVariables(string plan)
        => AgentRunRolePrompt.Variables("developer", null, new Dictionary<string, string> { ["plan_json"] = plan })
            .Should().HaveCount(6).And.Contain("codeContext", "", "a value is data; the stored prompt has the instructions");

    [Test]
    public void TheEngineKnowsEveryFailureCodeOfTheApi() =>
        Tamma.Activities.AgentDispatch.AgentRunFailure.ApiCodes.Should().BeEquivalentTo(
            typeof(AgentDispatchFailureCodes).GetFields().Select(f => (string)f.GetRawConstantValue()!));

    [Test]
    public async Task PromptRenderer_TakesTheSystemPartFromTheTenantsChosenAgent()
    {
        // A coding run answers with the same identity as a model call for the role: the
        // chosen agent's prompt, not the store's role prompt beside the task template.
        var repo = new Mock<IPromptRepository>(MockBehavior.Strict);
        repo.Setup(r => r.GetByTenantAsync(_tenant, "role-action", "developer", "implement-feature"))
            .ReturnsAsync((PromptOverride?)null);
        repo.Setup(r => r.GetByTenantAsync(_tenant, "role-system", "developer", null))
            .ReturnsAsync(new PromptOverride { Template = "Store role prompt." });
        var renderer = new PromptStoreAgentRunPromptRenderer(
            new PromptStoreService(repo.Object, MadeUpPrompts.State()), AgentWithSystemPrompt("Custom agent prompt.").Object);

        var prompt = await renderer.RenderAsync(
            _tenant, "developer", "implement-feature", AgentRunRolePrompt.Variables("developer", null, null), default);

        prompt.Should().StartWith("Custom agent prompt.\n\n").And.NotContain("Store role prompt.");
    }

    [Test]
    public async Task PromptRenderer_RendersAndChecksTheAgentsOwnSystemPrompt()
    {
        var repo = new Mock<IPromptRepository>();
        PromptStoreAgentRunPromptRenderer Renderer(string systemPrompt) => new(
            new PromptStoreService(repo.Object, MadeUpPrompts.State()), AgentWithSystemPrompt(systemPrompt).Object);
        var variables = AgentRunRolePrompt.Variables("developer", null, null);

        var prompt = await Renderer("Made-up agent for {{role}}.").RenderAsync(_tenant, "developer", "implement-feature", variables, default);
        prompt.Should().StartWith("Made-up agent for developer.\n\n");

        var act = () => Renderer("Made-up agent for {{teamName}}.").RenderAsync(_tenant, "developer", "implement-feature", variables, default);
        var error = (await act.Should().ThrowAsync<Tamma.Core.TammaError>()).Which;
        error.Code.Should().Be(PromptStoreService.MissingVariableCode);
        error.Message.Should().Contain("teamName").And.NotContain("Made-up agent");
    }

    [Test]
    public async Task PromptRenderer_FailsWhenTheTenantHasNoAgentForTheRole()
    {
        var agents = new Mock<IAgentResolverService>(MockBehavior.Strict);
        agents.Setup(a => a.ResolveForRoleAsync("developer", "implement-feature", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Tamma.Core.TammaError("AGENT.RESOLVE.NO_ENABLED_DEFAULT", "no agent"));
        var renderer = new PromptStoreAgentRunPromptRenderer(
            new PromptStoreService(new Mock<IPromptRepository>(MockBehavior.Strict).Object, MadeUpPrompts.State()), agents.Object);

        var act = () => renderer.RenderAsync(
            _tenant, "developer", "implement-feature", AgentRunRolePrompt.Variables("developer", null, null), default);

        await act.Should().ThrowAsync<Tamma.Core.TammaError>();
    }

    [TestCase("[1,2]")]
    [TestCase("""{"id":1,"id":2}""")]
    public void AddToPlan_RejectsAnAmbiguousOrNonObjectPlan(string plan)
    {
        AgentRunRolePrompt.AddToPlan(plan, "developer", "implement-feature", "p").Error.Should().NotBeNull();
    }

    private sealed class RecordingEventRepository : IEventRepository
    {
        public ConcurrentBag<DomainEvent> Appended { get; } = new();
        public List<DomainEvent> Stored { get; } = new();
        public List<Guid> QueriedTenants { get; } = new();
        public bool QueryFails { get; set; }

        public List<int?> QueriedIssues { get; } = new();

        public Task<(IReadOnlyList<DomainEvent> Events, int? Total)> QueryEventsAsync(
            Guid tenantId, string? type, bool typeIsPrefix, string? correlationId, string? actor,
            DateTimeOffset? from, DateTimeOffset? to, long? cursor, int limit, bool includeTotal = false)
            => Task.FromResult(((IReadOnlyList<DomainEvent>)Array.Empty<DomainEvent>(), (int?)null));

        public Task<List<DomainEvent>> QueryAsync(Guid? tenantId, string? type, int? issueNumber, int limit)
        {
            QueriedTenants.Add(tenantId!.Value);
            QueriedIssues.Add(issueNumber);
            if (QueryFails) throw new InvalidOperationException("the event store is down");
            return Task.FromResult(Stored
                .Where(e => e.TenantId == tenantId && e.Type == type && (issueNumber is null || e.IssueNumber == issueNumber))
                .OrderByDescending(e => e.SequenceNumber).Take(limit).ToList());
        }

        public Task<DomainEvent> AppendAsync(DomainEvent evt)
        {
            Appended.Add(evt);
            return Task.FromResult(evt);
        }

        public Task<DomainEvent?> GetByIdAsync(Guid id) => Task.FromResult<DomainEvent?>(null);
        public Task<DomainEvent?> GetLastByTypeAsync(Guid tenantId, string type) => Task.FromResult<DomainEvent?>(null);
        public Task ClearAsync(Guid tenantId) => Task.CompletedTask;
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> QueryWithPaginationAsync(
            Guid? tenantId, string? type, int? issueNumber, int limit, int offset)
            => Task.FromResult(((IReadOnlyList<DomainEvent>)new List<DomainEvent>(), 0));
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> ListByTenantAsync(
            Guid tenantId, string? typePrefix, int limit, int offset)
            => Task.FromResult(((IReadOnlyList<DomainEvent>)new List<DomainEvent>(), 0));
    }
}

/// <summary>Fluent one-liner helper to pipe an IResult through StatusOf.</summary>
internal static class AgentDispatchTestPipe
{
    public static TOut Let<TIn, TOut>(this TIn value, Func<TIn, TOut> f) => f(value);
}
