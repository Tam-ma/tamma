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
        };
        computeReEntry.SetDisplayText("Compute Re-Entry Position");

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

        // An accepted digest for this window is re-read, not re-synthesised: no window read,
        // and no DIGEST or BLOCKER events a second time.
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

        // A failed read is not a quiet day: it ends failed, loudly.
        var windowReadOk = new FlowDecision(ctx =>
        {
            if (!windowReadFailed.Get(ctx)) return true;
            failureDetail.Set(ctx, $"The event window could not be read: {windowReadError.Get(ctx)}");
            outputStatus.Set(ctx, "failed");
            return false;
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
                DateTimeOffset.Parse(windowEnd.Get(ctx)!, CultureInfo.InvariantCulture), 0, false)),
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

                lifecycleAccepted.Set(ctx, accepted);
                exitOutcome.Set(ctx, exit.Outcome ?? "");
                exitDocId.Set(ctx, exit.DocumentId ?? "");
                outputStatus.Set(ctx, accepted ? "completed" : exit.Status);
                failureDetail.Set(ctx, CreationBindingHelper.BuildFailureDetail(exit));
                findingCount.Set(ctx, StandupBindingHelper.CountFindings(exit.DocumentJson));
                return exit.DocumentJson;
            })
        };
        readLifecycleExit.SetDisplayText("Read Lifecycle Exit");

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
                WithLabel(new SetOutput { Id = "OutputError", Name = "Output Error", OutputName = new("error"), OutputValue = new(ctx => (object)(outputStatus.Get(ctx) == "failed" || (outputStatus.Get(ctx) != "skipped" && !lifecycleAccepted.Get(ctx)) ? failureDetail.Get(ctx) ?? "" : "")) }, "Output Error"),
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
                readInputs, inputsValidGate, computeReEntry, readPositionStage, freshRun, alreadyAccepted,
                emitStarted, fetchWindow, windowReadOk, windowHasMaterial, emitSkipped, fetchPrevious,
                dispatchLifecycle, readLifecycleExit, acceptedGate, newlyAccepted,
                emitBlockers, emitDigest, emitFailed,
                exposeOutput,
            },
            Connections =
            {
                new(readInputs, inputsValidGate),
                new(new FlowEndpoint(inputsValidGate, "True"),  new FlowEndpoint(computeReEntry)),
                new(new FlowEndpoint(inputsValidGate, "False"), new FlowEndpoint(emitFailed)),
                new(computeReEntry, readPositionStage),
                new(readPositionStage, freshRun),

                new(new FlowEndpoint(freshRun, "True"),  new FlowEndpoint(emitStarted)),
                new(emitStarted, fetchWindow),
                new(new FlowEndpoint(freshRun, "False"), new FlowEndpoint(alreadyAccepted)),
                new(new FlowEndpoint(alreadyAccepted, "True"),  new FlowEndpoint(dispatchLifecycle)),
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
