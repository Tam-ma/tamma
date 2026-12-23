using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using System.Globalization;
using System.Text.Json;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.Standup;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-7 — Standup Synthesis: a thin binding over <see cref="DocumentLifecycleWorkflow"/> that
/// turns one repository's team events in a time window into a <c>findings</c> digest from the
/// <c>(scrum_master, synthesize-standup)</c> cell.
///
/// <para><b>Window.</b> <c>windowStartUtc</c>/<c>windowEndUtc</c>, or neither for the previous whole
/// UTC day. The events come from the API's event query (<see cref="FetchEventWindowActivity"/>), by
/// event family, for this repository only. A window with no events ends <c>skipped</c>
/// (<c>STANDUP.SYNTHESIS.SKIPPED</c>) before any model call.</para>
///
/// <para><b>Anchored citations.</b> The window's event ids go to the lifecycle as
/// <c>validationContextJson</c>; <c>Findings.ValidateWithContext</c> rejects a finding that cites no
/// event in the window (<c>CITATION_UNANCHORED</c>), and the repair notes reach the template's
/// <c>repairNotes</c> carrier.</para>
///
/// <para><b>Blockers.</b> A finding with a <c>blocker</c> names the role that owns it. Each one in the
/// accepted digest becomes one <c>STANDUP.BLOCKER.FLAGGED</c> event. Nothing is posted or assigned:
/// the digest and the events are the output (no publication node).</para>
///
/// <para><b>Same window, same digest.</b> The lifecycle key is <c>{repo}#standup@{start}..{end}</c>, so
/// a re-run of an accepted window re-reads the digest and emits nothing again.</para>
///
/// <para><b>Resumable.</b> <c>[ResumeBehavior(LatestStateReEntry)]</c> with a
/// <see cref="ComputeReEntryPositionActivity"/> node; no <see cref="Finish"/>, no <c>llm-call</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class StandupSynthesisWorkflow : WorkflowBase
{
    public const string DefinitionId = "standup-synthesis";

    private const string FindingsDocumentType = "findings";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Standup Synthesis";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Turn a repository's team events in a time window into a Findings digest via the generic document lifecycle; each blocker becomes a STANDUP.BLOCKER.FLAGGED event";

        // ── Inputs ─────────────────────────────────────────────────────
        var sessionId     = builder.WithVariable<Guid>().Persisted();
        var scopedIssueId = builder.WithVariable<string>("ScopedIssueId", "").Persisted();
        var previousKey   = builder.WithVariable<string>("PreviousKey", "").Persisted();
        var repository    = builder.WithVariable<string>("Repository", "").Persisted();
        var sprintPlanJson = builder.WithVariable<string>("SprintPlanJson", "").Persisted();
        var tenantId      = builder.WithVariable<string>("TenantId", "").Persisted();
        var windowStart   = builder.WithVariable<string>("WindowStartUtc", "").Persisted();
        var windowEnd     = builder.WithVariable<string>("WindowEndUtc", "").Persisted();
        var acceptanceRulesJson = builder.WithVariable<string>("AcceptanceRulesJson", "").Persisted();
        var decisionExpiryMinutes = builder.WithVariable<int>(
            "DecisionExpiryMinutes", LifecycleBindingHelper.DefaultDecisionExpiryMinutes).Persisted();

        // ── The window ─────────────────────────────────────────────────
        var eventsJson     = builder.WithVariable<string>("EventsJson", "[]").Persisted();
        var eventCount     = builder.WithVariable<int>().Persisted();
        var evidenceJson   = builder.WithVariable<string>("EvidenceContextJson", "").Persisted();
        var truncated      = builder.WithVariable<bool>().Persisted();
        var windowReadFailed = builder.WithVariable<bool>().Persisted();
        var windowReadError  = builder.WithVariable<string>("WindowReadError", "").Persisted();

        // ── The previous digest (context only) ─────────────────────────
        var previousFound = builder.WithVariable<bool>().Persisted();
        var previousJson  = builder.WithVariable<string>("PreviousDigestJson", "").Persisted();

        // ── 39-10 re-entry position ────────────────────────────────────
        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson  = builder.WithVariable<string>().Persisted();
        var reEntryReadFailed = builder.WithVariable<bool>().Persisted();
        var reEntryReadError  = builder.WithVariable<string>("ReEntryReadError", "").Persisted();

        // ── A digest for this window still waiting for a decision ──────
        var openSessionId   = builder.WithVariable<string>("OpenSessionId", "").Persisted();
        var openReadFailed  = builder.WithVariable<bool>().Persisted();
        var openReadError   = builder.WithVariable<string>("OpenReadError", "").Persisted();
        var positionStage   = builder.WithVariable<string>("PositionStage", "produce").Persisted();

        // ── Dispatched-workflow result + typed exit ────────────────────
        var lifecycleResult   = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var lifecycleAccepted = builder.WithVariable<bool>().Persisted();
        var exitOutcome       = builder.WithVariable<string>("ExitOutcome", "").Persisted();
        var exitDocId         = builder.WithVariable<string>("ExitDocId", "").Persisted();
        var digestJson        = builder.WithVariable<string>("DigestJson", "{}").Persisted();
        var findingCount      = builder.WithVariable<int>().Persisted();
        var blockerCount      = builder.WithVariable<int>().Persisted();
        var failureDetail     = builder.WithVariable<string>("FailureDetail", "").Persisted();
        var outputStatus      = builder.WithVariable<string>().Persisted();
        var inputsValid       = builder.WithVariable<bool>().Persisted();

        // ── Step 1: Read inputs ────────────────────────────────────────
        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = inputsValid,
            Value = new(ctx =>
            {
                var sid = ctx.GetInput<Guid>("sessionId");
                if (sid == Guid.Empty) sid = Guid.NewGuid();
                sessionId.Set(ctx, sid);

                var repo = ctx.GetInput<string>("repository") ?? "";
                repository.Set(ctx, repo);
                sprintPlanJson.Set(ctx, ctx.GetInput<string>("sprintPlanJson") ?? "");
                acceptanceRulesJson.Set(ctx, ctx.GetInput<string>("acceptanceRulesJson") ?? "");
                decisionExpiryMinutes.Set(ctx, LifecycleBindingHelper.ResolveDecisionExpiryMinutes(
                    ctx.GetInput<object>("decisionExpiryMinutes")));

                // A run with no verified tenant stops here, loudly, before any read.
                try
                {
                    tenantId.Set(ctx, TenantRunScope.Require(ctx.GetInput<string>("tenantId")).ToString("D"));
                }
                catch (InvalidOperationException ex)
                {
                    tenantId.Set(ctx, "");
                    return Fail(ctx, ex.Message);
                }

                var missing = StandupBindingHelper.DescribeMissingInput(repo);
                if (missing.Length > 0)
                    return Fail(ctx, missing);

                var window = StandupBindingHelper.ResolveWindow(
                    ctx.GetInput<string>("windowStartUtc"), ctx.GetInput<string>("windowEndUtc"), DateTimeOffset.UtcNow);
                if (window.Error.Length > 0)
                    return Fail(ctx, window.Error);

                windowStart.Set(ctx, window.Start.ToString("O", CultureInfo.InvariantCulture));
                windowEnd.Set(ctx, window.End.ToString("O", CultureInfo.InvariantCulture));
                scopedIssueId.Set(ctx, StandupBindingHelper.LifecycleIssueId(repo, window.Start, window.End));
                previousKey.Set(ctx, StandupBindingHelper.PreviousLifecycleIssueId(repo, window.Start, window.End));
                return true;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        bool Fail(Elsa.Expressions.Models.ExpressionExecutionContext ctx, string detail)
        {
            failureDetail.Set(ctx, detail);
            outputStatus.Set(ctx, "failed");
            return false;
        }

        var inputsValidGate = new FlowDecision(ctx => inputsValid.Get(ctx))
        { Id = "InputsValid", Name = "Inputs Valid?" };
        inputsValidGate.SetDisplayText("Inputs Valid?");

        // ── Step 2: 39-10 re-entry position (window key) ───────────────
        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            DocumentType = new(FindingsDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            PositionJson = new(reEntryPositionJson),
            ExistingDocumentJson = new(reEntryDocJson),
            // Review of #757: a failed store read ends on STANDUP.SYNTHESIS.FAILED, not a faulted run.
            CaptureReadFailure = new(true),
            ReadFailed = new(reEntryReadFailed),
            ReadError = new(reEntryReadError),
        };
        computeReEntry.SetDisplayText("Compute Re-Entry Position");

        var reEntryReadOk = new FlowDecision(ctx => !reEntryReadFailed.Get(ctx))
        { Id = "ReEntryReadOk", Name = "Re-Entry Read OK?" };
        reEntryReadOk.SetDisplayText("Re-Entry Read OK?");

        var recordReEntryReadFailure = new SetVariable
        {
            Id = "RecordReEntryReadFailure", Name = "Record Re-Entry Read Failure",
            Variable = failureDetail,
            Value = new(ctx =>
            {
                outputStatus.Set(ctx, "failed");
                return "The window's earlier digest could not be read from the document store ("
                    + reEntryReadError.Get(ctx) + "). No digest was written.";
            })
        };
        recordReEntryReadFailure.SetDisplayText("Record Re-Entry Read Failure");

        var readPositionStage = new SetVariable
        {
            Id = "ReadPositionStage", Name = "Read Position Stage",
            Variable = positionStage,
            Value = new(ctx =>
            {
                var position = DocumentLifecycleHelper.DeserializeReEntryPosition(reEntryPositionJson.Get(ctx));
                return position?.ResumeAt switch
                {
                    LifecycleResumeStage.Complete => "complete",
                    LifecycleResumeStage.Accept => "accept",
                    LifecycleResumeStage.Review => "review",
                    _ => "produce",
                };
            })
        };
        readPositionStage.SetDisplayText("Read Position Stage");

        // ── Step 3: FreshRun gate — a re-entry is not a new synthesis ──
        var freshRun = new FlowDecision(ctx => positionStage.Get(ctx) == "produce")
        { Id = "FreshRun", Name = "Fresh Run?" };
        freshRun.SetDisplayText("Fresh Run?");

        // A digest for this window that is still waiting for a decision: this run does not write a
        // second one (and send a second acceptance request); it says so and stops. A rejected,
        // expired or undelivered request is closed, so a re-run after it is a new attempt.
        var findOpenDecision = new FindOpenStandupDecisionActivity
        {
            Id = "FindOpenDecision", Name = "Find Open Decision",
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            OpenSessionId = new(openSessionId),
            ReadFailed = new(openReadFailed),
            ReadError = new(openReadError),
        };
        findOpenDecision.SetDisplayText("Find Open Decision");

        var openReadOk = new FlowDecision(ctx => !openReadFailed.Get(ctx))
        { Id = "OpenDecisionReadOk", Name = "Open Decision Read OK?" };
        openReadOk.SetDisplayText("Open Decision Read OK?");

        var recordOpenReadFailure = new SetVariable
        {
            Id = "RecordOpenDecisionReadFailure", Name = "Record Open Decision Read Failure",
            Variable = failureDetail,
            Value = new(ctx =>
            {
                outputStatus.Set(ctx, "failed");
                return "Earlier decisions for this window could not be read (" + openReadError.Get(ctx)
                    + "). No digest was written, so none is written twice.";
            })
        };
        recordOpenReadFailure.SetDisplayText("Record Open Decision Read Failure");

        var decisionPending = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(openSessionId.Get(ctx)))
        { Id = "DecisionPending", Name = "Decision Pending?" };
        decisionPending.SetDisplayText("Decision Pending?");

        var recordPending = new SetVariable
        {
            Id = "RecordPending", Name = "Record Pending",
            Variable = outputStatus,
            Value = new("pending"),
        };
        recordPending.SetDisplayText("Record Pending");

        var emitPending = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitStandupPending", Name = "Emit Standup Pending",
            EventType = new(StandupEvents.Skipped),
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => $"A digest for this window is waiting for a decision (session {openSessionId.Get(ctx)}); this run wrote nothing."),
            DataJson = new(ctx => StandupBindingHelper.BuildWindowDataJson(
                DateTimeOffset.Parse(windowStart.Get(ctx)!, CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(windowEnd.Get(ctx)!, CultureInfo.InvariantCulture), 0, false,
                reason: StandupBindingHelper.SkipDecisionPending)),
        };
        emitPending.SetDisplayText("Emit Standup Pending");

        // An accepted digest for this window is re-read, not re-synthesised: no window read, no
        // second lifecycle run, and no DIGEST or BLOCKER events a second time.
        var alreadyAccepted = new FlowDecision(ctx => positionStage.Get(ctx) == "complete")
        { Id = "AlreadyAccepted", Name = "Already Accepted?" };
        alreadyAccepted.SetDisplayText("Already Accepted?");

        var emitStarted = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitStandupStarted", Name = "Emit Standup Started",
            EventType = new(StandupEvents.Started),
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => $"{windowStart.Get(ctx)}..{windowEnd.Get(ctx)}"),
        };
        emitStarted.SetDisplayText("Emit Standup Started");

        // ── Step 4: Read the window ────────────────────────────────────
        var fetchWindow = new FetchEventWindowActivity
        {
            Id = "FetchEventWindow", Name = "Fetch Event Window",
            TenantId = new(ctx => tenantId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            WindowStartUtc = new(ctx => windowStart.Get(ctx)),
            WindowEndUtc = new(ctx => windowEnd.Get(ctx)),
            EventsJson = new(eventsJson),
            EventCount = new(eventCount),
            EvidenceContextJson = new(evidenceJson),
            Truncated = new(truncated),
            ReadFailed = new(windowReadFailed),
            ReadError = new(windowReadError),
        };
        fetchWindow.SetDisplayText("Fetch Event Window");

        // A failed read is not a quiet day: it ends failed, loudly. Nor is a read that was cut short
        // before any of this repository's events were reached.
        var windowReadOk = new FlowDecision(ctx =>
        {
            if (windowReadFailed.Get(ctx))
            {
                failureDetail.Set(ctx, $"The event window could not be read: {windowReadError.Get(ctx)}");
                outputStatus.Set(ctx, "failed");
                return false;
            }
            if (truncated.Get(ctx) && eventCount.Get(ctx) == 0)
            {
                failureDetail.Set(ctx, "The event window read was cut short before any of this repository's events "
                    + "were read; a cut-short read is never reported as a quiet day. No digest was written.");
                outputStatus.Set(ctx, "failed");
                return false;
            }
            return true;
        })
        { Id = "WindowReadOk", Name = "Window Read?" };
        windowReadOk.SetDisplayText("Window Read?");

        var windowHasMaterial = new FlowDecision(ctx =>
        {
            if (eventCount.Get(ctx) > 0) return true;
            outputStatus.Set(ctx, "skipped");
            return false;
        })
        { Id = "WindowHasMaterial", Name = "Any Events?" };
        windowHasMaterial.SetDisplayText("Any Events?");

        var emitSkipped = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitStandupSkipped", Name = "Emit Standup Skipped",
            EventType = new(StandupEvents.Skipped),
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new("No team events in the window; no digest was written."),
            DataJson = new(ctx => StandupBindingHelper.BuildWindowDataJson(
                DateTimeOffset.Parse(windowStart.Get(ctx)!, CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(windowEnd.Get(ctx)!, CultureInfo.InvariantCulture), 0, truncated.Get(ctx),
                reason: StandupBindingHelper.SkipNoEvents)),
        };
        emitSkipped.SetDisplayText("Emit Standup Skipped");

        // ── Step 5: the previous window's digest (context only; absent is fine) ──
        var fetchPrevious = new FetchLatestAcceptedDocumentActivity
        {
            Id = "FetchPreviousDigest", Name = "Fetch Previous Digest",
            IssueId = new(ctx => previousKey.Get(ctx)),
            DocumentTypeKey = new(FindingsDocumentType),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Found = new(previousFound),
            DocumentJson = new(previousJson),
        };
        fetchPrevious.SetDisplayText("Fetch Previous Digest");

        // ── Step 6: Dispatch the generic document lifecycle ────────────
        var dispatchLifecycle = new DispatchWorkflow
        {
            Id = "DispatchLifecycle", Name = "Dispatch Document Lifecycle",
            WorkflowDefinitionId = new("document-lifecycle"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["documentType"]          = FindingsDocumentType,
                ["producerRole"]          = AgentRole.ScrumMaster.ToWire(),
                ["producerAction"]        = AgentAction.SynthesizeStandup.ToWire(),
                ["producerVariablesJson"] = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["eventWindowJson"] = eventsJson.Get(ctx) ?? "[]",
                    ["sprintPlanJson"] = sprintPlanJson.Get(ctx) ?? "",
                    ["previousDigest"] = previousFound.Get(ctx) ? previousJson.Get(ctx) ?? "" : "",
                    ["repairNotes"] = "",
                }),
                // Repair and revise notes land in the declared carrier.
                ["feedbackVariableName"]  = "repairNotes",
                // Each finding must cite an event in this window.
                ["validationContextJson"] = evidenceJson.Get(ctx) ?? "",
                ["sessionId"]             = sessionId.Get(ctx),
                ["issueId"]               = scopedIssueId.Get(ctx) ?? "",
                ["documentRepository"] = repository.Get(ctx) ?? "",
                ["correlationId"]         = scopedIssueId.Get(ctx) ?? "",
                ["tenantId"]              = tenantId.Get(ctx) ?? "",
                ["acceptanceRulesJson"]   = acceptanceRulesJson.Get(ctx) ?? "",
                // Bounded wait: an unanswered digest escalates as decision-expired.
                ["decisionExpiryMinutes"] = decisionExpiryMinutes.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(lifecycleResult),
        };
        dispatchLifecycle.SetDisplayText("Dispatch Document Lifecycle");

        // ── Step 7: Read the typed lifecycle exit (fail-closed) ────────
        var readLifecycleExit = new SetVariable
        {
            Id = "ReadLifecycleExit", Name = "Read Lifecycle Exit",
            Variable = digestJson,
            Value = new(ctx =>
            {
                var exit = LifecycleBindingHelper.ReadLifecycleResult(lifecycleResult.Get(ctx));
                var accepted = LifecycleBindingHelper.IsAccepted(exit);
                var failure = CreationBindingHelper.BuildFailureDetail(exit);

                // Review of #757: "accepted" is only reported for a digest that is really there.
                if (accepted)
                {
                    var problem = StandupBindingHelper.DescribeAcceptedDigestProblem(exit.DocumentId, exit.DocumentJson);
                    if (problem.Length > 0)
                    {
                        accepted = false;
                        failure = problem;
                    }
                }

                lifecycleAccepted.Set(ctx, accepted);
                exitOutcome.Set(ctx, exit.Outcome ?? "");
                exitDocId.Set(ctx, exit.DocumentId ?? "");
                outputStatus.Set(ctx, accepted ? "completed" : LifecycleBindingHelper.IsAccepted(exit) ? "failed" : exit.Status);
                failureDetail.Set(ctx, failure);
                findingCount.Set(ctx, accepted ? StandupBindingHelper.CountFindings(exit.DocumentJson) : 0);
                return accepted ? exit.DocumentJson : "{}";
            })
        };
        readLifecycleExit.SetDisplayText("Read Lifecycle Exit");

        // A re-run of an accepted window reads the stored digest the re-entry read returned; it does
        // not run the lifecycle again (which would record a second re-entry).
        var readAcceptedDigest = new SetVariable
        {
            Id = "ReadAcceptedDigest", Name = "Read Accepted Digest",
            Variable = digestJson,
            Value = new(ctx =>
            {
                var (docId, body) = StandupBindingHelper.ReadStoredDocument(reEntryDocJson.Get(ctx));
                var problem = StandupBindingHelper.DescribeAcceptedDigestProblem(docId, body);
                var accepted = problem.Length == 0;
                lifecycleAccepted.Set(ctx, accepted);
                exitOutcome.Set(ctx, "");
                exitDocId.Set(ctx, docId);
                outputStatus.Set(ctx, accepted ? "completed" : "failed");
                failureDetail.Set(ctx, problem);
                findingCount.Set(ctx, accepted ? StandupBindingHelper.CountFindings(body) : 0);
                blockerCount.Set(ctx, accepted ? StandupBindingHelper.CountBlockers(body) : 0);
                return accepted ? body : "{}";
            })
        };
        readAcceptedDigest.SetDisplayText("Read Accepted Digest");

        var acceptedGate = new FlowDecision(ctx => lifecycleAccepted.Get(ctx))
        { Id = "LifecycleAccepted", Name = "Accepted?" };
        acceptedGate.SetDisplayText("Accepted?");

        var newlyAccepted = new FlowDecision(ctx => positionStage.Get(ctx) != "complete")
        { Id = "NewlyAccepted", Name = "Accepted In This Run?" };
        newlyAccepted.SetDisplayText("Accepted In This Run?");

        var emitBlockers = new EmitStandupBlockersActivity
        {
            Id = "EmitStandupBlockers", Name = "Emit Standup Blockers",
            DigestJson = new(ctx => digestJson.Get(ctx)),
            EvidenceContextJson = new(ctx => evidenceJson.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            WindowStartUtc = new(ctx => windowStart.Get(ctx)),
            WindowEndUtc = new(ctx => windowEnd.Get(ctx)),
            BlockerCount = new(blockerCount),
        };
        emitBlockers.SetDisplayText("Emit Standup Blockers");

        var emitDigest = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitStandupDigest", Name = "Emit Standup Digest",
            EventType = new(StandupEvents.Digest),
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => $"{findingCount.Get(ctx)} findings, {blockerCount.Get(ctx)} blockers"),
            DataJson = new(ctx => StandupBindingHelper.BuildWindowDataJson(
                DateTimeOffset.Parse(windowStart.Get(ctx)!, CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(windowEnd.Get(ctx)!, CultureInfo.InvariantCulture),
                eventCount.Get(ctx), truncated.Get(ctx), findingCount.Get(ctx), blockerCount.Get(ctx))),
        };
        emitDigest.SetDisplayText("Emit Standup Digest");

        var emitFailed = new EmitDomainLifecycleEventActivity
        {
            Id = "EmitStandupFailed", Name = "Emit Standup Failed",
            EventType = new(StandupEvents.Failed),
            IssueId = new(ctx => scopedIssueId.Get(ctx)),
            Repository = new(ctx => repository.Get(ctx)),
            CorrelationId = new(ctx => scopedIssueId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            DocumentId = new(ctx => exitDocId.Get(ctx)),
            Detail = new(ctx => failureDetail.Get(ctx)),
        };
        emitFailed.SetDisplayText("Emit Standup Failed");

        // ── Step 8: Expose output — the single terminal region ─────────
        var exposeOutput = new Sequence
        {
            Id = "ExposeOutput", Name = "Expose Output",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutputSessionId", Name = "Output Session Id", OutputName = new("sessionId"), OutputValue = new(ctx => (object)sessionId.Get(ctx).ToString()) }, "Output Session Id"),
                WithLabel(new SetOutput { Id = "OutputStatus", Name = "Output Status", OutputName = new("status"), OutputValue = new(ctx => (object)(outputStatus.Get(ctx) ?? "")) }, "Output Status"),
                WithLabel(new SetOutput { Id = "OutputOutcome", Name = "Output Outcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(exitOutcome.Get(ctx) ?? "")) }, "Output Outcome"),
                WithLabel(new SetOutput { Id = "OutputDocumentId", Name = "Output Document Id", OutputName = new("documentId"), OutputValue = new(ctx => (object)(exitDocId.Get(ctx) ?? "")) }, "Output Document Id"),
                WithLabel(new SetOutput { Id = "OutputDigest", Name = "Output Digest", OutputName = new("digestJson"), OutputValue = new(ctx => (object)(digestJson.Get(ctx) ?? "{}")) }, "Output Digest"),
                WithLabel(new SetOutput { Id = "OutputFindingCount", Name = "Output Finding Count", OutputName = new("findingCount"), OutputValue = new(ctx => (object)findingCount.Get(ctx)) }, "Output Finding Count"),
                WithLabel(new SetOutput { Id = "OutputBlockerCount", Name = "Output Blocker Count", OutputName = new("blockerCount"), OutputValue = new(ctx => (object)blockerCount.Get(ctx)) }, "Output Blocker Count"),
                WithLabel(new SetOutput { Id = "OutputEventCount", Name = "Output Event Count", OutputName = new("eventCount"), OutputValue = new(ctx => (object)eventCount.Get(ctx)) }, "Output Event Count"),
                WithLabel(new SetOutput { Id = "OutputTruncated", Name = "Output Truncated", OutputName = new("truncated"), OutputValue = new(ctx => (object)truncated.Get(ctx)) }, "Output Truncated"),
                WithLabel(new SetOutput { Id = "OutputError", Name = "Output Error", OutputName = new("error"), OutputValue = new(ctx => (object)(outputStatus.Get(ctx) == "failed" || (outputStatus.Get(ctx) is not ("skipped" or "pending") && !lifecycleAccepted.Get(ctx)) ? failureDetail.Get(ctx) ?? "" : "")) }, "Output Error"),
                WithLabel(new SetOutput { Id = "OutputPendingSession", Name = "Output Pending Session", OutputName = new("pendingDecisionSessionId"), OutputValue = new(ctx => (object)(openSessionId.Get(ctx) ?? "")) }, "Output Pending Session"),
            }
        };
        exposeOutput.SetDisplayText("Expose Output");

        // ── Build the flowchart ────────────────────────────────────────
        builder.Root = new Flowchart
        {
            Id = "StandupSynthesisFlowchart",
            Name = "Standup Synthesis Flowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, inputsValidGate, computeReEntry, reEntryReadOk, recordReEntryReadFailure,
                readPositionStage, freshRun, alreadyAccepted,
                findOpenDecision, openReadOk, recordOpenReadFailure, decisionPending, recordPending, emitPending,
                emitStarted, fetchWindow, windowReadOk, windowHasMaterial, emitSkipped, fetchPrevious,
                dispatchLifecycle, readLifecycleExit, readAcceptedDigest, acceptedGate, newlyAccepted,
                emitBlockers, emitDigest, emitFailed,
                exposeOutput,
            },
            Connections =
            {
                new(readInputs, inputsValidGate),
                new(new FlowEndpoint(inputsValidGate, "True"),  new FlowEndpoint(computeReEntry)),
                new(new FlowEndpoint(inputsValidGate, "False"), new FlowEndpoint(emitFailed)),
                new(computeReEntry, reEntryReadOk),
                new(new FlowEndpoint(reEntryReadOk, "True"),  new FlowEndpoint(readPositionStage)),
                new(new FlowEndpoint(reEntryReadOk, "False"), new FlowEndpoint(recordReEntryReadFailure)),
                new(recordReEntryReadFailure, emitFailed),
                new(readPositionStage, freshRun),

                new(new FlowEndpoint(freshRun, "True"),  new FlowEndpoint(findOpenDecision)),
                new(findOpenDecision, openReadOk),
                new(new FlowEndpoint(openReadOk, "True"),  new FlowEndpoint(decisionPending)),
                new(new FlowEndpoint(openReadOk, "False"), new FlowEndpoint(recordOpenReadFailure)),
                new(recordOpenReadFailure, emitFailed),
                new(new FlowEndpoint(decisionPending, "True"),  new FlowEndpoint(recordPending)),
                new(recordPending, emitPending),
                new(emitPending, exposeOutput),
                new(new FlowEndpoint(decisionPending, "False"), new FlowEndpoint(emitStarted)),
                new(emitStarted, fetchWindow),
                new(new FlowEndpoint(freshRun, "False"), new FlowEndpoint(alreadyAccepted)),
                new(new FlowEndpoint(alreadyAccepted, "True"),  new FlowEndpoint(readAcceptedDigest)),
                new(readAcceptedDigest, acceptedGate),
                // A resumed revision re-reads the window: its validation needs the event ids.
                new(new FlowEndpoint(alreadyAccepted, "False"), new FlowEndpoint(fetchWindow)),

                new(fetchWindow, windowReadOk),
                new(new FlowEndpoint(windowReadOk, "True"),  new FlowEndpoint(windowHasMaterial)),
                new(new FlowEndpoint(windowReadOk, "False"), new FlowEndpoint(emitFailed)),
                new(new FlowEndpoint(windowHasMaterial, "True"),  new FlowEndpoint(fetchPrevious)),
                new(new FlowEndpoint(windowHasMaterial, "False"), new FlowEndpoint(emitSkipped)),
                new(emitSkipped, exposeOutput),
                new(fetchPrevious, dispatchLifecycle),

                new(dispatchLifecycle, readLifecycleExit),
                new(readLifecycleExit, acceptedGate),
                new(new FlowEndpoint(acceptedGate, "True"),  new FlowEndpoint(newlyAccepted)),
                new(new FlowEndpoint(acceptedGate, "False"), new FlowEndpoint(emitFailed)),
                new(new FlowEndpoint(newlyAccepted, "True"),  new FlowEndpoint(emitBlockers)),
                new(new FlowEndpoint(newlyAccepted, "False"), new FlowEndpoint(exposeOutput)),
                new(emitBlockers, emitDigest),
                new(emitDigest, exposeOutput),
                new(emitFailed, exposeOutput),
            }
        };
    }
}
