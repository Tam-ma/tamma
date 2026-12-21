using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Activities.Policy;
using Tamma.Core.Deploy;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 43-19 — full-runtime execution proof of staged deploy gates (Dev → Staging → Production).
/// Runs the REAL <see cref="DeploymentPipelineWorkflow"/> on Elsa's runtime with:
/// <list type="bullet">
///   <item>real <see cref="CheckActionGateActivity"/> calling a fake <see cref="TammaApiClient"/>
///     governance-evaluate endpoint driven by a per-test dial / policy table;</item>
///   <item>real stage-scoped <see cref="WaitForDeploymentApprovalActivity"/> suspending on
///     <c>adl-deploy-{dev|staging|prod}-approval-…</c> bookmarks;</item>
///   <item>real <see cref="DeploymentApprovalResumeEndpoint.Resume"/> driving each bookmark; and</item>
///   <item>a stub <c>llm-call</c> workflow recording which stages were actually dispatched.</item>
/// </list>
///
/// <para>Proves AC1 (Dev 70 / Staging 85 dial gating), AC2 (two-stage suspend/resume where approving Dev
/// does NOT release Staging), and denied hard-stop behavior end to end.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class DeploymentPipelineStagedGateExecutionTests
{
    private const string Tenant = "43194319-4319-4319-4319-431943194319";
    private const string Repo = "acme/staged-app";
    private const string MergeSha = "deadbeef1234";
    private const int Issue = 4319;

    // Shared per-test recording state read by the stub llm-call workflow.
    private static readonly ConcurrentQueue<string> DispatchedStages = new();

    // How many deploys of a stage fail before one succeeds; a stage not listed always succeeds.
    private static readonly ConcurrentDictionary<string, int> FailuresLeft = new();
    private static readonly ConcurrentQueue<string> EmittedEvents = new();

    [SetUp]
    public void SetUp()
    {
        while (DispatchedStages.TryDequeue(out _)) { }
        while (EmittedEvents.TryDequeue(out _)) { }
        FailuresLeft.Clear();
    }

    // ====================================================================
    // Issue #734: a stage that fails every retry still ends with its outputs
    // ====================================================================

    private const int Always = int.MaxValue;
    private const int DeploysAtTheCap = 4; // the first deploy + 3 retries

    private static GovernanceEvaluateResponse Automated(string actionKey) => new(
        Outcome: GovernanceEvaluateResponse.OutcomeAutomated, Action: actionKey, Enforced: true, Reason: "automated");

    [TestCase("dev", "[]", "")]
    [TestCase("staging", "[\"dev\"]", "")]
    [TestCase("production", "[\"dev\",\"staging\"]", "success")]
    [TestCase("production", "[\"dev\",\"staging\"]", "failed")]
    public async Task AStageThatFailsEveryRetry_StillWritesTheOutputs(string stage, string completed, string rollback)
    {
        FailuresLeft[stage] = Always;
        if (rollback == "failed") FailuresLeft["rollback"] = Always;
        await using var provider = await BuildHostAsync(Automated);

        var instanceId = await StartPipelineAsync(provider);
        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);

        DispatchedStages.Count(s => s == stage).Should().Be(DeploysAtTheCap);
        DispatchedStages.Count(s => s == "rollback").Should().Be(rollback == "" ? 0 : 1);
        EmittedEvents.Count(e => e == DeployEvents.StageFailed).Should().Be(1, "only the last try fails the stage");
        EmittedEvents.Count(e => e == DeployEvents.PipelineFailed).Should().Be(1);
        EmittedEvents.Should().NotContain(DeployEvents.PipelineSuccess);
        state.Output.Should().ContainKey("deploymentStatus", "a caller must be able to tell a failed deploy from a crash");
        state.Output["deploymentStatus"].Should().Be($"failed:{stage}");
        state.Output["completedStages"].Should().Be(completed);
        state.Output["rollbackStatus"].Should().Be(rollback);
    }

    [Test]
    public async Task EveryStageSucceedingOnItsLastRetry_EndsInSuccess()
    {
        foreach (var stage in new[] { "dev", "staging", "production" }) FailuresLeft[stage] = DeploysAtTheCap - 1;
        await using var provider = await BuildHostAsync(Automated);

        var instanceId = await StartPipelineAsync(provider);
        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);

        state.Output["deploymentStatus"].Should().Be("success");
        state.Output["completedStages"].Should().Be("[\"dev\",\"staging\",\"production\"]");
        DispatchedStages.Should().HaveCount(3 * DeploysAtTheCap);
        EmittedEvents.Count(e => e == DeployEvents.StageSuccess).Should().Be(3);
        EmittedEvents.Should().NotContain(DeployEvents.StageFailed);
    }

    [Test]
    public async Task AStageApprovedByAPerson_ThatThenFailsEveryRetry_StillWritesTheOutputs()
    {
        FailuresLeft["production"] = Always;
        await using var provider = await BuildHostAsync(RequiresHuman);
        var instanceId = await StartPipelineAsync(provider);
        foreach (var stage in new[] { "dev", "staging", "production" })
        {
            await WaitForBookmarkAsync(provider, WaitForDeploymentApprovalActivity.BookmarkName(Tenant, Repo, Issue, MergeSha, stage));
            (await ResumeAsync(provider, stage, "approve")).Should().Be(StatusCodes.Status200OK);
        }

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);
        state.Output.Should().ContainKey("deploymentStatus");
        state.Output["deploymentStatus"].Should().Be("failed:production");
        state.Output["rollbackStatus"].Should().Be("success");
        DispatchedStages.Count(s => s == "production").Should().Be(DeploysAtTheCap, "one approval covers the retries");
    }

    // ====================================================================
    // AC2: Two-stage suspend/resume — approving Dev MUST NOT release Staging
    // ====================================================================

    [Test]
    public async Task BelowDevAndStagingDial_SuspendsAtEachStageSeparately_ApprovingDevDoesNotReleaseStaging()
    {
        // Dial 65 (< 70 Dev, < 85 Staging, < 90 Prod): all three gates require human approval.
        var evaluatedKeys = new ConcurrentQueue<string>();
        await using var provider = await BuildHostAsync(actionKey =>
        {
            evaluatedKeys.Enqueue(actionKey);
            return new GovernanceEvaluateResponse(
                Outcome: GovernanceEvaluateResponse.OutcomeRequiresHuman,
                Action: actionKey,
                Enforced: true,
                Reason: $"dial 65 below {actionKey}");
        });

        var instanceId = await StartPipelineAsync(provider);

        // 1. Suspends on Dev bookmark — NOT Staging, NOT Prod.
        var devBookmark = WaitForDeploymentApprovalActivity.BookmarkName(Tenant, Repo, Issue, MergeSha, "dev");
        await WaitForBookmarkAsync(provider, devBookmark);

        // Wrong-stage resumes MUST 404 and leave Dev suspended.
        (await ResumeAsync(provider, "staging", "approve")).Should().Be(StatusCodes.Status404NotFound);
        (await ResumeAsync(provider, "production", "approve")).Should().Be(StatusCodes.Status404NotFound);
        DispatchedStages.Should().BeEmpty("Dev has not been approved yet");

        // 2. Approve Dev → Dev deploys → pipeline suspends on Staging (proving Dev approval did NOT release Staging).
        (await ResumeAsync(provider, "dev", "approve")).Should().Be(StatusCodes.Status200OK);

        var stagingBookmark = WaitForDeploymentApprovalActivity.BookmarkName(Tenant, Repo, Issue, MergeSha, "staging");
        await WaitForBookmarkAsync(provider, stagingBookmark);

        DispatchedStages.ToArray().Should().Equal(new[] { "dev" },
            "approving Dev must deploy Dev and stop at Staging's own gate — never releasing Staging");

        // Dev bookmark is burned (404), and Prod is not waiting yet (404).
        (await ResumeAsync(provider, "dev", "approve")).Should().Be(StatusCodes.Status404NotFound);
        (await ResumeAsync(provider, "production", "approve")).Should().Be(StatusCodes.Status404NotFound);

        // 3. Approve Staging → Staging deploys → pipeline suspends on Prod.
        (await ResumeAsync(provider, "staging", "approve")).Should().Be(StatusCodes.Status200OK);

        var prodBookmark = WaitForDeploymentApprovalActivity.BookmarkName(Tenant, Repo, Issue, MergeSha, "production");
        await WaitForBookmarkAsync(provider, prodBookmark);

        DispatchedStages.ToArray().Should().Equal(new[] { "dev", "staging" },
            "approving Staging must deploy Staging and stop at Production's gate");

        // 4. Approve Prod (omitting stage to also pin backward-compatible default) → completes.
        (await ResumeAsync(provider, stage: null, "approve")).Should().Be(StatusCodes.Status200OK);

        var finalState = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);
        finalState.Output["deploymentStatus"].Should().Be("success");
        finalState.Output["completedStages"].Should().Be("[\"dev\",\"staging\",\"production\"]");
        DispatchedStages.ToArray().Should().Equal(new[] { "dev", "staging", "production" });
        evaluatedKeys.ToArray().Should().Equal(
            new[] { "effect:deploy.dev", "effect:deploy.staging", "effect:deploy.prod" });
    }

    // ====================================================================
    // AC1: Dial 78 → Dev (70) auto-runs; Staging (85) waits — and rejecting Staging stops cleanly
    // ====================================================================

    [Test]
    public async Task DialAt78_DevAutoRuns_StagingSuspends_RejectingStagingFailsPipelineWithoutDeployingStaging()
    {
        var evaluatedKeys = new ConcurrentQueue<string>();
        await using var provider = await BuildHostAsync(actionKey =>
        {
            evaluatedKeys.Enqueue(actionKey);
            // Simulate dial = 78 against catalog levels: deploy.dev = 70 (automates), deploy.staging = 85 (waits).
            var outcome = actionKey == "effect:deploy.dev"
                ? GovernanceEvaluateResponse.OutcomeAutomated
                : GovernanceEvaluateResponse.OutcomeRequiresHuman;
            return new GovernanceEvaluateResponse(
                Outcome: outcome,
                Action: actionKey,
                Enforced: true,
                Reason: "dial=78");
        });

        var instanceId = await StartPipelineAsync(provider);

        // Dev must auto-deploy without creating a Dev bookmark, then suspend at Staging.
        var stagingBookmark = WaitForDeploymentApprovalActivity.BookmarkName(Tenant, Repo, Issue, MergeSha, "staging");
        await WaitForBookmarkAsync(provider, stagingBookmark);

        DispatchedStages.ToArray().Should().Equal(new[] { "dev" },
            "dial 78 >= deploy.dev (70) must automate Dev without a human wait");

        // Reject Staging → pipeline fails at staging, never deploys Staging or Prod.
        (await ResumeAsync(provider, "staging", "reject")).Should().Be(StatusCodes.Status200OK);

        var finalState = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);
        finalState.Output["deploymentStatus"].Should().Be("failed:staging");
        finalState.Output["completedStages"].Should().Be("[\"dev\"]");
        DispatchedStages.ToArray().Should().Equal(new[] { "dev" },
            "a rejected Staging gate must never deploy Staging or Production");
        evaluatedKeys.ToArray().Should().Equal(new[] { "effect:deploy.dev", "effect:deploy.staging" });
    }

    // ====================================================================
    // Denial hard-stop on Dev: zero bookmarks, zero deploys, failed:dev
    // ====================================================================

    private static GovernanceEvaluateResponse RequiresHuman(string actionKey) => new(
        Outcome: GovernanceEvaluateResponse.OutcomeRequiresHuman, Action: actionKey, Enforced: true, Reason: "dial below every stage");

    [Test]
    public async Task NobodyDecides_TheGateEscalates_KeepsWaiting_AndAnExplicitCancelEndsIt()
    {
        await using var provider = await BuildHostAsync(RequiresHuman);
        var instanceId = await StartPipelineAsync(provider);
        var dev = WaitForDeploymentApprovalActivity.BookmarkName(Tenant, Repo, Issue, MergeSha, "dev");
        await WaitForBookmarkAsync(provider, dev);

        // The escalation window is a durable timer; fire it instead of waiting 24h.
        await ElsaRuntimeHarness.FireTimerAsync(provider, instanceId);
        await ElsaRuntimeHarness.UntilAsync(async () =>
            (await ElsaRuntimeHarness.BookmarksAsync(provider, instanceId)).Any(b => b.Name != dev), "the next reminder is armed");

        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        (await client.ExportStateAsync()).Status.Should().NotBe(WorkflowStatus.Finished,
            "an undecided approval escalates; it does not fail work that is already merged");
        (await ElsaRuntimeHarness.BookmarksAsync(provider, instanceId, dev)).Should().ContainSingle("the gate is still resumable");

        (await ResumeAsync(provider, "dev", WaitForDeploymentApprovalActivity.DecisionCancel)).Should().Be(StatusCodes.Status200OK);
        var finalState = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);
        finalState.Output["deploymentStatus"].Should().Be("failed:dev");
        DispatchedStages.Should().BeEmpty("a cancelled approval never deploys");
    }

    [Test]
    public async Task A_late_approval_after_the_escalation_still_deploys()
    {
        await using var provider = await BuildHostAsync(actionKey => actionKey == "effect:deploy.dev"
            ? RequiresHuman(actionKey)
            : new GovernanceEvaluateResponse(Outcome: GovernanceEvaluateResponse.OutcomeDenied, Action: actionKey, Enforced: true, Reason: "stop after dev"));
        var instanceId = await StartPipelineAsync(provider);
        await WaitForBookmarkAsync(provider, WaitForDeploymentApprovalActivity.BookmarkName(Tenant, Repo, Issue, MergeSha, "dev"));
        await ElsaRuntimeHarness.FireTimerAsync(provider, instanceId);

        (await ResumeAsync(provider, "dev", "approve")).Should().Be(StatusCodes.Status200OK);
        await ElsaRuntimeHarness.UntilAsync(() => DispatchedStages.Contains("dev"), "Dev deployed after the late approval");
    }

    // ====================================================================
    // Release deployment (no issue): the production gate is keyed on the release tag
    // ====================================================================

    private static GovernanceEvaluateResponse OnlyProdNeedsAPerson(string actionKey) => new(
        Outcome: actionKey == "effect:deploy.prod"
            ? GovernanceEvaluateResponse.OutcomeRequiresHuman
            : GovernanceEvaluateResponse.OutcomeAutomated,
        Action: actionKey, Enforced: true, Reason: "release run");

    [Test]
    public async Task ReleaseDeployment_ProdNeedsAPerson_SuspendsOnTheReleaseKey_AndApprovingByTagDeploys()
    {
        await using var provider = await BuildHostAsync(OnlyProdNeedsAPerson);
        var instanceId = await StartPipelineAsync(provider, releaseTag: "v2.1.0");

        var prod = WaitForDeploymentApprovalActivity.ReleaseBookmarkName(Tenant, Repo, "v2.1.0", "production");
        await WaitForBookmarkAsync(provider, prod);
        DispatchedStages.ToArray().Should().Equal(new[] { "dev", "staging" });

        // The issue-shaped key cannot reach a release gate, and another tag misses too.
        (await ResumeAsync(provider, "production", "approve")).Should().Be(StatusCodes.Status404NotFound);
        (await ResumeAsync(provider, "production", "approve", releaseTag: "v2.0.0")).Should().Be(StatusCodes.Status404NotFound);

        (await ResumeAsync(provider, "production", "approve", releaseTag: "v2.1.0")).Should().Be(StatusCodes.Status200OK);

        var finalState = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);
        finalState.Output["deploymentStatus"].Should().Be("success");
        finalState.Output["releaseTag"].Should().Be("v2.1.0", "the release flow already cut it; no second release");
        DispatchedStages.ToArray().Should().Equal(new[] { "dev", "staging", "production" });
    }

    [Test]
    public async Task ReleaseDeployment_RejectingByTag_FailsProdWithoutDeploying()
    {
        await using var provider = await BuildHostAsync(OnlyProdNeedsAPerson);
        var instanceId = await StartPipelineAsync(provider, releaseTag: "v2.1.0");
        await WaitForBookmarkAsync(provider,
            WaitForDeploymentApprovalActivity.ReleaseBookmarkName(Tenant, Repo, "v2.1.0", "production"));

        (await ResumeAsync(provider, "production", "reject", releaseTag: "v2.1.0")).Should().Be(StatusCodes.Status200OK);

        var finalState = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);
        finalState.Output["deploymentStatus"].Should().Be("failed:production");
        DispatchedStages.ToArray().Should().Equal(new[] { "dev", "staging" }, "a rejected release never reaches production");
    }

    [Test]
    public async Task ReleaseDeployment_NobodyDecides_EscalatesAsNeedsHuman_AndKeepsTheReleaseGate()
    {
        await using var provider = await BuildHostAsync(OnlyProdNeedsAPerson);
        var instanceId = await StartPipelineAsync(provider, releaseTag: "v2.1.0");
        var prod = WaitForDeploymentApprovalActivity.ReleaseBookmarkName(Tenant, Repo, "v2.1.0", "production");
        await WaitForBookmarkAsync(provider, prod);

        await ElsaRuntimeHarness.FireTimerAsync(provider, instanceId);
        await ElsaRuntimeHarness.UntilAsync(async () =>
            (await ElsaRuntimeHarness.BookmarksAsync(provider, instanceId)).Any(b => b.Name != prod), "the next reminder is armed");

        (await ElsaRuntimeHarness.BookmarksAsync(provider, instanceId, prod)).Should().ContainSingle("the release gate is still answerable");
        (await ResumeAsync(provider, "production", WaitForDeploymentApprovalActivity.DecisionCancel, releaseTag: "v2.1.0"))
            .Should().Be(StatusCodes.Status200OK);
        (await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId)).Output["deploymentStatus"].Should().Be("failed:production");
    }

    [Test]
    public async Task DevGateDenied_HardStopsImmediately_NeverSuspendsOrDeploys()
    {
        await using var provider = await BuildHostAsync(actionKey =>
            new GovernanceEvaluateResponse(
                Outcome: GovernanceEvaluateResponse.OutcomeDenied,
                Action: actionKey,
                Enforced: true,
                Reason: "deploy.dev disabled by admin"));

        var instanceId = await StartPipelineAsync(provider);
        var finalState = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);

        finalState.Output["deploymentStatus"].Should().Be("failed:dev");
        finalState.Output["completedStages"].Should().Be("[]");
        DispatchedStages.Should().BeEmpty("a denied Dev gate must never deploy anything");

        var bookmarks = await provider.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter(), CancellationToken.None);
        bookmarks.Should().BeEmpty("a denied gate must hard-stop, not park at an approvable wait");
    }

    // ====================================================================
    // The operator's Deployment:RequireProdApproval applies to every start, not only the ADL loop's
    // ====================================================================

    [TestCase(true, true, TestName = "The operator flag forces the prod wait even when the run did not ask for it")]
    [TestCase(false, false, TestName = "Without the operator flag an automated prod stage does not wait")]
    public async Task The_operator_prod_approval_flag_applies_to_a_run_started_without_it(bool operatorFlag, bool expectWait)
    {
        await using var provider = await BuildHostAsync(actionKey => new GovernanceEvaluateResponse(
            Outcome: GovernanceEvaluateResponse.OutcomeAutomated, Action: actionKey, Enforced: true, Reason: "automated"),
            new Dictionary<string, string?> { ["Deployment:RequireProdApproval"] = operatorFlag ? "true" : "false" });

        var instanceId = await StartPipelineAsync(provider); // requireProdApproval = false in the input

        if (expectWait)
        {
            await WaitForBookmarkAsync(provider, WaitForDeploymentApprovalActivity.BookmarkName(Tenant, Repo, Issue, MergeSha, "production"));
            DispatchedStages.Should().NotContain("production", "prod waits for a person");
            (await ResumeAsync(provider, "production", "approve")).Should().Be(StatusCodes.Status200OK);
        }
        var finalState = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);
        finalState.Output["deploymentStatus"].Should().Be("success");
        DispatchedStages.Should().Contain("production");
    }

    [TestCase(false, null, false)]
    [TestCase(true, null, true)]
    [TestCase(false, "true", true)]
    [TestCase(false, "false", false)]
    [TestCase(true, "false", true)]
    public void A_run_needs_prod_approval_when_it_asks_or_the_operator_requires_it(bool requested, string? configured, bool expected)
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(configured is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["Deployment:RequireProdApproval"] = configured })
            .Build();
        ProdApprovalPolicy.Required(requested, config).Should().Be(expected);
        ProdApprovalPolicy.Required(requested, null).Should().Be(requested);
    }

    // ====================================================================
    // Harness helpers
    // ====================================================================

    private static async Task<ServiceProvider> BuildHostAsync(
        Func<string, GovernanceEvaluateResponse> evaluate, IDictionary<string, string?>? configuration = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma-api.test" })
            .AddInMemoryCollection(configuration ?? new Dictionary<string, string?>())
            .Build();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(config);
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowRuntime();
            elsa.AddWorkflow<DeploymentPipelineWorkflow>();
            elsa.AddWorkflow<StubLlmDeployWorkflow>();
            elsa.AddActivity<CheckActionGateActivity>();
            elsa.AddActivity<WaitForDeploymentApprovalActivity>();
            elsa.AddActivity<EmitDeploymentEventActivity>();
            elsa.AddActivity<CreateReleaseActivity>();
            elsa.AddActivity<ResolveLastKnownGoodReleaseActivity>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        services.AddSingleton<IDeployHistoryReader, EmptyHistory>();

        services.AddSingleton(_ =>
        {
            var http = new HttpClient(new FakeApiHandler(evaluate))
            {
                BaseAddress = new Uri("http://tamma-api.test"),
            };
            return new TammaApiClient(http, NullLogger<TammaApiClient>.Instance, config);
        });

        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    private static async Task<string> StartPipelineAsync(IServiceProvider provider, string? releaseTag = null)
    {
        var runtime = provider.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync();
        var request = new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId("deployment-pipeline"),
            Input = new Dictionary<string, object>
            {
                ["repository"] = Repo,
                ["mergeSha"] = MergeSha,
                ["issueNumber"] = Issue,
                ["branchName"] = "main",
                ["mode"] = "business",
                ["tenantId"] = Tenant,
                ["requireProdApproval"] = false,
            },
        };
        if (releaseTag is not null)
        {
            // The release flow's shape: no issue, the tag it already cut.
            request.Input!["issueNumber"] = 0;
            request.Input!["releaseTag"] = releaseTag;
        }
        await client.CreateAndRunInstanceAsync(request);
        return client.WorkflowInstanceId;
    }

    private static Task WaitForBookmarkAsync(IServiceProvider provider, string bookmarkName)
    {
        var store = provider.GetRequiredService<IBookmarkStore>();
        return ElsaRuntimeHarness.UntilAsync(async () =>
        {
            var found = await store.FindManyAsync(new BookmarkFilter { Name = bookmarkName }, CancellationToken.None);
            return found.Any();
        }, $"bookmark '{bookmarkName}'");
    }

    private static async Task<int> ResumeAsync(
        IServiceProvider provider, string? stage, string decision, string? releaseTag = null)
    {
        var req = new DeploymentApprovalResumeEndpoint.ResumeRequest(
            IssueNumber: releaseTag is null ? Issue : 0,
            Decision: decision,
            Feedback: $"test {decision} {stage ?? "default"}",
            Approver: "test-operator@acme.test",
            TenantId: Tenant,
            Repository: Repo,
            MergeSha: releaseTag is null ? MergeSha : null,
            Stage: stage,
            ReleaseTag: releaseTag);

        var result = await DeploymentApprovalResumeEndpoint.Resume(
            req,
            provider.GetRequiredService<IBookmarkStore>(),
            provider.GetRequiredService<IWorkflowRuntime>(),
            NullLoggerFactory.Instance,
            CancellationToken.None);

        return (result as IStatusCodeHttpResult)?.StatusCode ?? 0;
    }

    private sealed class EmptyHistory : IDeployHistoryReader
    {
        public Task<DeployHistory> ReadAsync(Guid? tenantId, string repository, CancellationToken ct)
            => Task.FromResult(new DeployHistory(Array.Empty<DeployHistoryEvent>()));

        public Task<DeployHistory> ReadRollbackEventsAsync(Guid? tenantId, string repository, CancellationToken ct)
            => Task.FromResult(new DeployHistory(Array.Empty<DeployHistoryEvent>()));
    }

    /// <summary>Stub <c>llm-call</c> workflow that records the stage dispatched and reports success,
    /// or a failure while <see cref="FailuresLeft"/> has any for that stage.</summary>
    private sealed class StubLlmDeployWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "llm-call";
            builder.Version = 1;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput
                    {
                        OutputName = new("llmResponse"),
                        OutputValue = new(ctx =>
                        {
                            var vars = ctx.GetInput<IDictionary<string, object>>("variables");
                            var stage = vars != null && vars.TryGetValue("stage", out var s)
                                ? s?.ToString() ?? ""
                                : "";
                            if (ctx.GetInput<string>("action") == "rollback") stage = "rollback";
                            DispatchedStages.Enqueue(stage);
                            if (FailuresLeft.TryGetValue(stage, out var left) && left > 0)
                            {
                                FailuresLeft[stage] = left - 1;
                                return (object)"{\"status\":\"failed\"}";
                            }
                            return (object)"{\"status\":\"success\"}";
                        }),
                    },
                },
            };
        }
    }

    /// <summary>Fake Tamma.Api handler answering governance evaluate + release create + events.</summary>
    private sealed class FakeApiHandler(Func<string, GovernanceEvaluateResponse> evaluate) : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";

            if (path.EndsWith("/api/v1/governance/evaluate", StringComparison.OrdinalIgnoreCase))
            {
                var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "{}";
                var req = JsonSerializer.Deserialize<GovernanceEvaluateRequest>(body, Json);
                var actionKey = req?.Action ?? "";
                var decision = evaluate(actionKey);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(decision, Json), Encoding.UTF8, "application/json"),
                };
            }

            if (path.Contains("/releases", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        "{\"tagName\":\"deploy-deadbee\",\"htmlUrl\":\"https://github.com/acme/staged-app/releases/tag/deploy-deadbee\"}",
                        Encoding.UTF8, "application/json"),
                };
            }

            if (request.Content is not null)
            {
                var events = await request.Content.ReadAsStringAsync(ct);
                foreach (var e in ElsaRuntimeHarness.EventsIn(new List<string> { events }))
                    EmittedEvents.Enqueue(e.GetProperty("eventType").GetString() ?? "");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
