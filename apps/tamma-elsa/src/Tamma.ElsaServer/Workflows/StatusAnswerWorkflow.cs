using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Tamma.Activities.StatusAnswer;
using Tamma.Core.StatusAnswer;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story D15-26 Part A — Live <c>status-answer</c> workflow (<c>DefinitionId = "status-answer"</c>).
///
/// <para>5-step pipeline with deterministic computed claim verification (NOT model-judged):
/// <list type="number">
///   <item><c>Classify</c> (<c>orchestrator</c>): determine what the status question is about and which live sources bear on it.</item>
///   <item><c>Gather</c> (<c>researcher</c>, read-only level 0): read live sources in this turn.</item>
///   <item><c>Reconcile</c> (<c>researcher</c>): live source wins over docs/PR bodies; newest event wins; list stale artifacts.</item>
///   <item><c>Answer</c> (<c>orchestrator</c>): compose done / waiting (and on whom) / next with full links, or "not found in X, Y".</item>
///   <item><c>VerifyClaims</c> (computed done check): every state claim must match a source read in <c>Gather</c> during this run;
///     unsourced claims fail and loop back to <c>Gather</c> (up to <see cref="MaxGatherAttempts"/>).</item>
///   <item><c>FixStale</c> (<c>orchestrator</c> bookkeeping): update or flag each stale PR body or doc label.</item>
/// </list></para>
///
/// <para><b>Forbidden actions:</b> never invokes <c>agent.ask.person</c> and holds zero human-wait bookmarks.</para>
/// </summary>
public sealed class StatusAnswerWorkflow : WorkflowBase
{
    public const string DefinitionId = StatusAnswerPolicy.WorkflowDefinitionId;
    public const int MaxGatherAttempts = StatusAnswerPolicy.MaxGatherAttempts;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Status Answer";
        builder.DefinitionId = "status-answer";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Answer status-shaped questions from live sources read in this turn, reconcile against stale docs/PR bodies, verify every claim deterministically, and fix/flag stale artifacts";

        // ── Inputs ─────────────────────────────────────────────────────
        var runId              = builder.WithVariable<string>("RunId", "").Persisted();
        var question           = builder.WithVariable<string>("Question", "").Persisted();
        var repository         = builder.WithVariable<string>("Repository", "").Persisted();
        var issueId            = builder.WithVariable<string>("IssueId", "").Persisted();
        var pullRequestNumber  = builder.WithVariable<int>("PullRequestNumber", 0).Persisted();
        var workflowInstanceId = builder.WithVariable<string>("WorkflowInstanceId", "").Persisted();
        var tenantId           = builder.WithVariable<string>("TenantId", "").Persisted();
        var actingUserId       = builder.WithVariable<string>("ActingUserId", "").Persisted();
        var conversationId     = builder.WithVariable<string>("ConversationId", "").Persisted();

        // ── Pipeline state ─────────────────────────────────────────────
        var classificationJson     = builder.WithVariable<string>("ClassificationJson", "{}").Persisted();
        var gatheredSourcesJson    = builder.WithVariable<string>("GatheredSourcesJson", "[]").Persisted();
        var checkedKindsJson       = builder.WithVariable<string>("CheckedKindsJson", "[]").Persisted();
        var missingSourcesJson     = builder.WithVariable<string>("MissingSourcesJson", "[]").Persisted();
        var gatherAttempt          = builder.WithVariable<int>("GatherAttempt", 1).Persisted();
        var reconcileResultJson    = builder.WithVariable<string>("ReconcileResultJson", "{}").Persisted();
        var staleArtifactsJson     = builder.WithVariable<string>("StaleArtifactsJson", "[]").Persisted();
        var answerDraftJson        = builder.WithVariable<string>("AnswerDraftJson", "{}").Persisted();
        var renderedReply          = builder.WithVariable<string>("RenderedReply", "").Persisted();
        var claimsPassed           = builder.WithVariable<bool>("ClaimsPassed", false).Persisted();
        var claimCheckJson         = builder.WithVariable<string>("ClaimCheckJson", "{}").Persisted();
        var staleFixesJson         = builder.WithVariable<string>("StaleFixesJson", "[]").Persisted();
        var finalReply             = builder.WithVariable<string>("FinalReply", "").Persisted();

        // ── Read Inputs ────────────────────────────────────────────────
        var readInputs = new SetVariable
        {
            Id = "ReadInputs",
            Name = "Read Inputs",
            Variable = runId,
            Value = new(ctx =>
            {
                question.Set(ctx, ctx.GetInput<string>("question") ?? string.Empty);
                repository.Set(ctx, ctx.GetInput<string>("repository") ?? string.Empty);
                issueId.Set(ctx, ctx.GetInput<string>("issueId") ?? string.Empty);
                pullRequestNumber.Set(ctx, ctx.GetInput<int>("pullRequestNumber"));
                workflowInstanceId.Set(ctx, ctx.GetInput<string>("workflowInstanceId") ?? string.Empty);
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? string.Empty);
                actingUserId.Set(ctx, ctx.GetInput<string>("initiatedBy") ?? string.Empty);
                conversationId.Set(ctx, ctx.GetInput<string>("conversationId") ?? string.Empty);
                gatherAttempt.Set(ctx, 1);
                return Guid.NewGuid().ToString("D");
            }),
        };
        readInputs.SetDisplayText("Read Inputs");

        // ── Step 1: Classify (orchestrator) ────────────────────────────
        var classify = new ClassifyStatusQuestionActivity
        {
            Id = "Classify",
            Name = "Classify Status Question",
            Question = new(ctx => question.Get(ctx) ?? string.Empty),
            Repository = new(ctx => repository.Get(ctx)),
            IssueId = new(ctx => issueId.Get(ctx)),
            PullRequestNumber = new(ctx => pullRequestNumber.Get(ctx)),
            WorkflowInstanceId = new(ctx => workflowInstanceId.Get(ctx)),
            ClassificationJson = new(classificationJson),
        };
        classify.SetDisplayText("1. Classify (Orchestrator)");

        // ── Step 2: Gather (researcher, read-only level 0) ─────────────
        var gather = new GatherLiveStatusSourcesActivity
        {
            Id = "Gather",
            Name = "Gather Live Sources",
            RunId = new(ctx => runId.Get(ctx) ?? string.Empty),
            TenantId = new(ctx => tenantId.Get(ctx) ?? string.Empty),
            ActingUserId = new(ctx => actingUserId.Get(ctx) ?? string.Empty),
            ClassificationJson = new(ctx => classificationJson.Get(ctx) ?? "{}"),
            ExistingSourcesJson = new(ctx => gatheredSourcesJson.Get(ctx) ?? "[]"),
            ExistingCheckedKindsJson = new(ctx => checkedKindsJson.Get(ctx) ?? "[]"),
            MissingSourcesJson = new(ctx => missingSourcesJson.Get(ctx) ?? "[]"),
            Attempt = new(ctx => gatherAttempt.Get(ctx)),
            GatheredSourcesJson = new(gatheredSourcesJson),
            CheckedKindsJson = new(checkedKindsJson),
            NextAttempt = new(gatherAttempt),
        };
        gather.SetDisplayText("2. Gather Live Sources (Researcher, Read-Only)");

        // ── Step 3: Reconcile (researcher) ─────────────────────────────
        var reconcile = new ReconcileStatusSourcesActivity
        {
            Id = "Reconcile",
            Name = "Reconcile Live Sources",
            GatheredSourcesJson = new(ctx => gatheredSourcesJson.Get(ctx) ?? "[]"),
            CheckedKindsJson = new(ctx => checkedKindsJson.Get(ctx) ?? "[]"),
            ReconcileResultJson = new(reconcileResultJson),
            StaleArtifactsJson = new(staleArtifactsJson),
        };
        reconcile.SetDisplayText("3. Reconcile (Researcher)");

        // ── Step 4: Answer (orchestrator) ──────────────────────────────
        var answer = new ComposeStatusAnswerActivity
        {
            Id = "Answer",
            Name = "Compose Status Answer",
            RunId = new(ctx => runId.Get(ctx) ?? string.Empty),
            ClassificationJson = new(ctx => classificationJson.Get(ctx) ?? "{}"),
            ReconcileResultJson = new(ctx => reconcileResultJson.Get(ctx) ?? "{}"),
            Attempt = new(ctx => Math.Max(1, gatherAttempt.Get(ctx) - 1)),
            ForceDeterministic = new(false),
            AnswerDraftJson = new(answerDraftJson),
            RenderedReply = new(renderedReply),
        };
        answer.SetDisplayText("4. Answer (Orchestrator)");

        // ── Computed Done Check (deterministic, NOT model-judged) ──────
        var verifyClaims = new VerifyStatusAnswerClaimsActivity
        {
            Id = "VerifyClaims",
            Name = "Verify Claims Against Gather",
            AnswerDraftJson = new(ctx => answerDraftJson.Get(ctx) ?? "{}"),
            GatheredSourcesJson = new(ctx => gatheredSourcesJson.Get(ctx) ?? "[]"),
            ReconcileResultJson = new(ctx => reconcileResultJson.Get(ctx) ?? "{}"),
            ClaimsPassed = new(claimsPassed),
            ClaimCheckJson = new(claimCheckJson),
            SuggestedMissingSourcesJson = new(missingSourcesJson),
        };
        verifyClaims.SetDisplayText("Computed Done Check (Claims Sourced)");

        var claimsVerifiedGate = new FlowDecision(ctx => claimsPassed.Get(ctx))
        {
            Id = "ClaimsVerifiedGate",
            Name = "Claims Verified?",
        };
        claimsVerifiedGate.SetDisplayText("Claims Verified?");

        // NextAttempt was already incremented by Gather (starts at 1 -> becomes 2 after attempt 1).
        // Allow retry while gatherAttempt <= MaxGatherAttempts.
        var canRetryGatherGate = new FlowDecision(ctx => gatherAttempt.Get(ctx) <= MaxGatherAttempts)
        {
            Id = "CanRetryGatherGate",
            Name = "Retry Gather?",
        };
        canRetryGatherGate.SetDisplayText("Retry Gather?");

        // Fail-closed fallback after MaxGatherAttempts: compose deterministically from verified sources only.
        var fallbackVerifiedAnswer = new ComposeStatusAnswerActivity
        {
            Id = "FallbackVerifiedAnswer",
            Name = "Fallback Verified Answer",
            RunId = new(ctx => runId.Get(ctx) ?? string.Empty),
            ClassificationJson = new(ctx => classificationJson.Get(ctx) ?? "{}"),
            ReconcileResultJson = new(ctx => reconcileResultJson.Get(ctx) ?? "{}"),
            Attempt = new(MaxGatherAttempts),
            ForceDeterministic = new(true),
            AnswerDraftJson = new(answerDraftJson),
            RenderedReply = new(renderedReply),
        };
        fallbackVerifiedAnswer.SetDisplayText("Fallback Verified Answer");

        // ── Step 5: Fix Stale (orchestrator bookkeeping) ───────────────
        var fixStale = new FixStaleStatusArtifactsActivity
        {
            Id = "FixStale",
            Name = "Fix Stale Artifacts",
            RunId = new(ctx => runId.Get(ctx) ?? string.Empty),
            TenantId = new(ctx => tenantId.Get(ctx) ?? string.Empty),
            ActingUserId = new(ctx => actingUserId.Get(ctx) ?? string.Empty),
            ConversationId = new(ctx => conversationId.Get(ctx) ?? string.Empty),
            StaleArtifactsJson = new(ctx => staleArtifactsJson.Get(ctx) ?? "[]"),
            ClassificationJson = new(ctx => classificationJson.Get(ctx) ?? "{}"),
            AnswerDraftJson = new(ctx => answerDraftJson.Get(ctx) ?? "{}"),
            StaleFixesJson = new(staleFixesJson),
            FinalReply = new(finalReply),
        };
        fixStale.SetDisplayText("5. Fix Stale (Orchestrator Bookkeeping)");

        // ── Set Outputs ────────────────────────────────────────────────
        var setRunIdOutput = new SetOutput { Id = "SetRunIdOutput", Name = "Set RunId Output", OutputName = new("runId"), OutputValue = new(ctx => (object)(runId.Get(ctx) ?? "")) };
        setRunIdOutput.SetDisplayText("Set RunId Output");

        var setStatusOutput = new SetOutput { Id = "SetStatusOutput", Name = "Set Status Output", OutputName = new("status"), OutputValue = new(ctx => (object)"completed") };
        setStatusOutput.SetDisplayText("Set Status Output");

        var setAnswerOutput = new SetOutput { Id = "SetAnswerOutput", Name = "Set Answer Output", OutputName = new("answer"), OutputValue = new(ctx => (object)(finalReply.Get(ctx) ?? renderedReply.Get(ctx) ?? "")) };
        setAnswerOutput.SetDisplayText("Set Answer Output");

        var setClaimsVerifiedOutput = new SetOutput { Id = "SetClaimsVerifiedOutput", Name = "Set ClaimsVerified Output", OutputName = new("claimsVerified"), OutputValue = new(ctx => (object)claimsPassed.Get(ctx)) };
        setClaimsVerifiedOutput.SetDisplayText("Set ClaimsVerified Output");

        var setGatherAttemptsOutput = new SetOutput { Id = "SetGatherAttemptsOutput", Name = "Set GatherAttempts Output", OutputName = new("gatherAttempts"), OutputValue = new(ctx => (object)Math.Max(1, gatherAttempt.Get(ctx) - 1)) };
        setGatherAttemptsOutput.SetDisplayText("Set GatherAttempts Output");

        var setStaleArtifactsOutput = new SetOutput { Id = "SetStaleArtifactsOutput", Name = "Set StaleArtifacts Output", OutputName = new("staleArtifactsJson"), OutputValue = new(ctx => (object)(staleArtifactsJson.Get(ctx) ?? "[]")) };
        setStaleArtifactsOutput.SetDisplayText("Set StaleArtifacts Output");

        var setStaleFixesOutput = new SetOutput { Id = "SetStaleFixesOutput", Name = "Set StaleFixes Output", OutputName = new("staleFixesJson"), OutputValue = new(ctx => (object)(staleFixesJson.Get(ctx) ?? "[]")) };
        setStaleFixesOutput.SetDisplayText("Set StaleFixes Output");

        var setOutputs = new Sequence
        {
            Id = "SetOutputs",
            Name = "Set Workflow Outputs",
            Activities =
            {
                setRunIdOutput,
                setStatusOutput,
                setAnswerOutput,
                setClaimsVerifiedOutput,
                setGatherAttemptsOutput,
                setStaleArtifactsOutput,
                setStaleFixesOutput,
            },
        };
        setOutputs.SetDisplayText("Set Workflow Outputs");

        var flowchart = new Flowchart
        {
            Id = "StatusAnswerFlowchart",
            Name = "Status Answer Flowchart",
            Start = readInputs,
            Activities =
            {
                readInputs,
                classify,
                gather,
                reconcile,
                answer,
                verifyClaims,
                claimsVerifiedGate,
                canRetryGatherGate,
                fallbackVerifiedAnswer,
                fixStale,
                setOutputs,
            },
            Connections =
            {
                new(readInputs, classify),
                new(classify, gather),
                new(gather, reconcile),
                new(reconcile, answer),
                new(answer, verifyClaims),
                new(verifyClaims, claimsVerifiedGate),
                new(new FlowEndpoint(claimsVerifiedGate, "True"), new FlowEndpoint(fixStale)),
                new(new FlowEndpoint(claimsVerifiedGate, "False"), new FlowEndpoint(canRetryGatherGate)),
                // Backward loop edge on unsourced claim: retry Gather!
                new(new FlowEndpoint(canRetryGatherGate, "True"), new FlowEndpoint(gather)),
                new(new FlowEndpoint(canRetryGatherGate, "False"), new FlowEndpoint(fallbackVerifiedAnswer)),
                new(fallbackVerifiedAnswer, fixStale),
                new(fixStale, setOutputs),
            },
        };

        // Explicit WaitAny join for the two mutually exclusive forward paths into FixStale.
        FlowJoins.WaitAny(flowchart, fixStale);

        builder.Root = flowchart;
    }
}
