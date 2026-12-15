using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Runtime.Activities;
using System.Text.Json;
using Tamma.Activities.ADL;
using Tamma.Activities.Documents;
using Tamma.Activities.Incidents;
using Tamma.Core.Deploy;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Incidents;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 41-22 — runs an operational incident from diagnosis to a written postmortem. This is a
/// sequencer, not a document producer: it dispatches the three stage bindings in order and
/// waits for each (every accept gate suspends inside its own <c>document-lifecycle</c> child).
///
/// <list type="number">
///   <item><c>incident-diagnosis</c> → the root-cause <c>Diagnosis</c>.</item>
///   <item><c>incident-response-plan</c> → the response <c>Plan</c>, seeded with the diagnosis.</item>
///   <item>If the accepted plan has a step targeting <c>ops://deploy/rollback</c>: start
///     <c>emergency-rollback</c> (Story 41-31) and wait. That run always waits for a tenant owner
///     or admin. This workflow never calls the <c>(devops, rollback)</c> cell and never starts
///     <c>deployment-pipeline</c>. If the deploy history already holds a successful rollback for
///     this incident (a re-entered run), no second one is asked for.</item>
///   <item><c>incident-postmortem</c> → the blameless postmortem as prose, seeded with the
///     diagnosis, the plan and what happened to the rollback.</item>
/// </list>
///
/// <para>A stage that ends without an accepted document ends the run <c>failed</c> with a loud
/// <c>INCIDENT.RESPONSE.FAILED</c> (a faulted stage reads the same way: the run continues with
/// incidents and the stage's empty result is not an acceptance). Each document waits at most
/// <c>decisionExpiryMinutes</c> (default 24 hours) for a decision, then its stage fails with the
/// outcome <c>decision-expired</c>. A rollback that was rejected or failed does not stop the
/// postmortem; it is recorded in <c>rollbackDisposition</c> and in the postmortem's input, and the
/// run ends <c>resolved_without_recovery</c> instead of <c>resolved</c>.</para>
///
/// <para><b>One incident per run.</b> Without an explicit <c>incidentId</c> every run is a new
/// incident (its id carries the run id), so a second incident on the same repository, issue or
/// alert never reuses the first one's documents or rollback. Pass the <c>incidentId</c> output
/// back in to resume an incident.</para>
///
/// <para><b>One rollback per incident.</b> Before asking for a rollback the run looks for any
/// <c>DEPLOY.ROLLBACK.*</c> event of this incident (success, pending, refused, failed). If one
/// exists none is asked for and its state is recorded; if the history cannot be read the run ends
/// <c>failed</c> without asking.</para>
///
/// <para>Resumable by design: <c>[ResumeBehavior(LatestStateReEntry)]</c> with its own
/// <see cref="ComputeReEntryPositionActivity"/> keyed on the postmortem (the last document); a
/// re-entered run skips <c>INCIDENT.RESPONSE.STARTED</c> and each child re-enters at its own
/// position. No loops, no <see cref="Finish"/>; every exit is the one output region.</para>
///
/// <para>Inputs: <c>repository</c>, <c>issueNumber</c>, <c>issueId</c> or <c>incidentId</c>,
/// <c>alertId</c>, <c>workItemJson</c> (the incident), <c>telemetryContext</c>,
/// <c>recentChanges</c>, <c>conventions</c>, <c>findings</c>, <c>badRef</c> (the release to
/// roll back, if known), <c>tenantId</c>, <c>acceptanceRulesJson</c> (forwarded to every
/// stage).</para>
/// </summary>
[ResumeBehavior(ResumeMode.LatestStateReEntry)]
public class IncidentResponseWorkflow : WorkflowBase
{
    public const string DefinitionId = "incident-response";

    public const string StatusResolved = IncidentResponse.Status.Resolved;
    public const string StatusResolvedWithoutRecovery = IncidentResponse.Status.ResolvedWithoutRecovery;
    public const string StatusFailed = IncidentResponse.Status.Failed;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Incident Response";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Run an operational incident: diagnosis, response plan, an approved rollback when the plan asks for one, and a postmortem";
        // A faulted stage must not halt the run silently: its empty result routes to the loud
        // INCIDENT.RESPONSE.FAILED sink, and the status output defaults to failed.
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        // ── Inputs ──
        var incidentId    = builder.WithVariable<string>("IncidentId", "").Persisted();
        var repository    = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumber   = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var tenantId      = builder.WithVariable<string>("TenantId", "").Persisted();
        var badRef        = builder.WithVariable<string>("BadRef", "").Persisted();
        var decisionExpiry = builder.WithVariable<int>("DecisionExpiryMinutes", IncidentBindingHelper.DefaultDecisionExpiryMinutes).Persisted();
        var inputError    = builder.WithVariable<string>("InputError", "").Persisted();
        // What every stage gets: the same incident, its context and the caller's rules.
        // A plain loop, not a lambda: a lambda would capture `builder` into the closures below.
        var passThrough = new Dictionary<string, Variable<string>>();
        foreach (var key in PassThroughInputs)
            passThrough[key] = builder.WithVariable<string>(char.ToUpperInvariant(key[0]) + key[1..], "").Persisted();

        // ── Re-entry ──
        var reEntryPositionJson = builder.WithVariable<string>().Persisted();
        var reEntryDocJson      = builder.WithVariable<string>().Persisted();
        var positionStage       = builder.WithVariable<string>("PositionStage", "produce").Persisted();

        // ── Stage results ──
        var diagnosisResult  = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var planResult       = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var rollbackResult   = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var postmortemResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var diagnosisDocId   = builder.WithVariable<string>("DiagnosisDocId", "").Persisted();
        var planDocId        = builder.WithVariable<string>("PlanDocId", "").Persisted();
        var postmortemDocId  = builder.WithVariable<string>("PostmortemDocId", "").Persisted();
        var planJson         = builder.WithVariable<string>("PlanJson", "").Persisted();
        var diagnosisOk      = builder.WithVariable<bool>().Persisted();
        var planOk           = builder.WithVariable<bool>().Persisted();
        var postmortemOk     = builder.WithVariable<bool>().Persisted();
        var rollbackStep     = builder.WithVariable<string>("RollbackStep", "").Persisted();
        var rollbackStepId   = builder.WithVariable<string>("RollbackStepId", "").Persisted();
        var rollbackState    = builder.WithVariable<string>("RollbackState", "").Persisted();
        var failedOutcome    = builder.WithVariable<string>("FailedOutcome", "").Persisted();
        var rollbackFound    = builder.WithVariable<bool>().Persisted();
        var rollbackLookup   = builder.WithVariable<string>("RollbackLookup", "").Persisted();
        var disposition      = builder.WithVariable<string>("RollbackDisposition", IncidentResponse.Disposition.None).Persisted();
        var failedStage      = builder.WithVariable<string>("FailedStage", "").Persisted();
        var error            = builder.WithVariable<string>("Error", "").Persisted();

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = incidentId,
            Value = new(ctx =>
            {
                var repo = ctx.GetInput<string>("repository") ?? "";
                var number = ctx.GetInput<int>("issueNumber");
                repository.Set(ctx, repo);
                issueNumber.Set(ctx, number);
                // A run with no verified tenant stops here, loudly, before any stage.
                try
                {
                    tenantId.Set(ctx, Tamma.Activities.Core.TenantRunScope.Require(ctx.GetInput<string>("tenantId")).ToString("D"));
                }
                catch (InvalidOperationException ex)
                {
                    tenantId.Set(ctx, "");
                    inputError.Set(ctx, ex.Message);
                    failedStage.Set(ctx, "inputs");
                    error.Set(ctx, ex.Message);
                }
                badRef.Set(ctx, ctx.GetInput<string>("badRef") ?? "");
                decisionExpiry.Set(ctx, IncidentBindingHelper.ResolveDecisionExpiryMinutes(ctx.GetInput<object>("decisionExpiryMinutes")));
                var id = IncidentBindingHelper.ResolveIncidentId(
                    ctx.GetInput<string>("incidentId"), ctx.GetInput<string>("issueId"),
                    repo, number, ctx.GetInput<string>("alertId"), ctx.GetWorkflowExecutionContext().Id);
                foreach (var (key, variable) in passThrough)
                    variable.Set(ctx, ctx.GetInput<string>(key) ?? "");
                return id;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        var defaultOutcome = new SetOutput { Id = "DefaultOutcome", OutputName = new("status"), OutputValue = new(_ => (object)StatusFailed) };
        defaultOutcome.SetDisplayText("Default Status = failed");
        var inputsValid = new FlowDecision(ctx => string.IsNullOrEmpty(inputError.Get(ctx))) { Id = "InputsValid", Name = "Inputs Valid?" };
        inputsValid.SetDisplayText("Inputs Valid?");

        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => IncidentBindingHelper.StageIssueId(incidentId.Get(ctx) ?? "", IncidentBindingHelper.PostmortemScope)),
            DocumentType = new("prose"),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => incidentId.Get(ctx)),
            PositionJson = new(reEntryPositionJson),
            ExistingDocumentJson = new(reEntryDocJson),
        };
        computeReEntry.SetDisplayText("Compute Re-Entry Position");

        var readPositionStage = new SetVariable
        {
            Id = "ReadPositionStage", Name = "Read Position Stage",
            Variable = positionStage,
            Value = new(ctx => DocumentLifecycleHelper.DeserializeReEntryPosition(reEntryPositionJson.Get(ctx))?.ResumeAt switch
            {
                LifecycleResumeStage.Complete => "complete",
                LifecycleResumeStage.Accept => "accept",
                LifecycleResumeStage.Review => "review",
                _ => "produce",
            })
        };
        readPositionStage.SetDisplayText("Read Position Stage");

        var freshRun = new FlowDecision(ctx => positionStage.Get(ctx) == "produce") { Id = "FreshRun", Name = "Fresh Run?" };
        freshRun.SetDisplayText("Fresh Run?");

        EmitDomainLifecycleEventActivity Emit(string id, string type, Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?> detail)
        {
            var e = new EmitDomainLifecycleEventActivity
            {
                Id = id, Name = "Emit " + type,
                EventType = new(type),
                IssueId = new(ctx => incidentId.Get(ctx)),
                Repository = new(ctx => repository.Get(ctx)),
                CorrelationId = new(ctx => incidentId.Get(ctx)),
                TenantId = new(ctx => tenantId.Get(ctx)),
                Detail = new(ctx => detail(ctx)),
                DataJson = new(ctx => JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["incidentId"] = incidentId.Get(ctx),
                    ["rollbackDisposition"] = disposition.Get(ctx),
                    ["rollbackStep"] = rollbackStep.Get(ctx),
                    ["diagnosisDocumentId"] = diagnosisDocId.Get(ctx),
                    ["planDocumentId"] = planDocId.Get(ctx),
                    ["postmortemDocumentId"] = postmortemDocId.Get(ctx),
                    ["failedStage"] = failedStage.Get(ctx),
                })),
            };
            e.SetDisplayText("Emit " + type);
            return e;
        }

        DispatchWorkflow Stage(string id, string name, string definitionId, Variable<IDictionary<string, object>?> result,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, Dictionary<string, object>>? extra = null)
        {
            var d = new DispatchWorkflow
            {
                Id = id, Name = name,
                WorkflowDefinitionId = new(definitionId),
                Input = new(ctx =>
                {
                    var input = new Dictionary<string, object>
                    {
                        ["repository"] = repository.Get(ctx) ?? "",
                        ["issueNumber"] = issueNumber.Get(ctx),
                        ["incidentId"] = incidentId.Get(ctx) ?? "",
                        ["tenantId"] = tenantId.Get(ctx) ?? "",
                        ["decisionExpiryMinutes"] = decisionExpiry.Get(ctx),
                    };
                    foreach (var (key, variable) in passThrough)
                        input[key] = variable.Get(ctx) ?? "";
                    if (extra is not null)
                        foreach (var (k, v) in extra(ctx)) input[k] = v;
                    return input;
                }),
                WaitForCompletion = new(true),
                Result = new(result),
            };
            d.SetDisplayText(name);
            return d;
        }

        SetVariable ReadStage(string id, string name, Variable<IDictionary<string, object>?> result,
            Variable<bool> ok, Variable<string> docId, string stage)
        {
            var s = new SetVariable
            {
                Id = id, Name = name, Variable = docId,
                Value = new(ctx =>
                {
                    var r = result.Get(ctx);
                    var accepted = Read(r, "status") == "completed";
                    ok.Set(ctx, accepted);
                    if (!accepted)
                    {
                        failedStage.Set(ctx, stage);
                        var detail = Read(r, "error");
                        error.Set(ctx, detail.Length > 0 ? detail : $"the {stage} was not accepted ({Read(r, "status")})");
                        failedOutcome.Set(ctx, Read(r, "outcome"));
                    }
                    if (stage == "plan") planJson.Set(ctx, Read(r, "documentJson"));
                    return Read(r, "documentId");
                }),
            };
            s.SetDisplayText(name);
            return s;
        }

        // ── 1. Diagnosis ──
        var emitStarted = Emit("EmitResponseStarted", IncidentEvents.ResponseStarted, _ => "incident response started");
        var dispatchDiagnosis = Stage("DispatchDiagnosis", "Diagnose (incident-diagnosis)", IncidentDiagnosisWorkflow.DefinitionId, diagnosisResult);
        var readDiagnosis = ReadStage("ReadDiagnosis", "Read Diagnosis", diagnosisResult, diagnosisOk, diagnosisDocId, "diagnosis");
        var diagnosisAccepted = new FlowDecision(ctx => diagnosisOk.Get(ctx)) { Id = "DiagnosisAccepted", Name = "Diagnosis Accepted?" };
        diagnosisAccepted.SetDisplayText("Diagnosis Accepted?");

        // ── 2. Response plan ──
        var dispatchPlan = Stage("DispatchResponsePlan", "Plan The Response (incident-response-plan)", IncidentResponsePlanWorkflow.DefinitionId, planResult);
        var readPlan = ReadStage("ReadResponsePlan", "Read Response Plan", planResult, planOk, planDocId, "plan");
        var planAccepted = new FlowDecision(ctx => planOk.Get(ctx)) { Id = "PlanAccepted", Name = "Plan Accepted?" };
        planAccepted.SetDisplayText("Plan Accepted?");

        // ── 3. Rollback, only when the accepted plan asks for one ──
        var readRollbackStep = new SetVariable
        {
            Id = "ReadRollbackStep", Name = "Read Rollback Step", Variable = rollbackStep,
            Value = new(ctx =>
            {
                rollbackStepId.Set(ctx, IncidentResponse.RollbackStepId(planJson.Get(ctx)));
                return IncidentResponse.RollbackStep(planJson.Get(ctx));
            }),
        };
        readRollbackStep.SetDisplayText("Read Rollback Step");
        var planAsksRollback = new FlowDecision(ctx => (rollbackStep.Get(ctx) ?? "").Length > 0)
        { Id = "PlanAsksRollback", Name = "Plan Asks For A Rollback?" };
        planAsksRollback.SetDisplayText("Plan Asks For A Rollback?");

        var setNoRollback = new SetVariable
        {
            Id = "SetNoRollback", Name = "No Rollback", Variable = disposition,
            Value = new(_ => IncidentResponse.Disposition.None),
        };
        setNoRollback.SetDisplayText("No Rollback");

        var findRollback = new FindIncidentRollbackActivity
        {
            Id = "FindEarlierRollback", Name = "Find An Earlier Rollback",
            Repository = new(ctx => repository.Get(ctx) ?? ""),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => IncidentResponse.RollbackCorrelationId(incidentId.Get(ctx) ?? "")),
            Found = new(rollbackFound),
            Outcome = new(rollbackLookup),
            State = new(rollbackState),
        };
        findRollback.SetDisplayText("Find An Earlier Rollback");

        // A history that cannot be read: never ask (it could be a second rollback); end failed.
        var lookupFailed = new FlowDecision(ctx => rollbackLookup.Get(ctx) == FindIncidentRollbackActivity.OutcomeQueryFailed)
        { Id = "RollbackLookupFailed", Name = "Lookup Failed?" };
        lookupFailed.SetDisplayText("Lookup Failed?");
        var setLookupFailed = new SetVariable
        {
            Id = "SetLookupFailed", Name = "Rollback Lookup Failed", Variable = disposition,
            Value = new(ctx =>
            {
                failedStage.Set(ctx, "rollback");
                error.Set(ctx, "the deploy history could not be read to check for an earlier rollback of this incident; no rollback was asked for");
                return IncidentResponse.Disposition.LookupFailed;
            }),
        };
        setLookupFailed.SetDisplayText("Rollback Lookup Failed");

        var earlierRollback = new FlowDecision(ctx => rollbackFound.Get(ctx)) { Id = "EarlierRollbackFound", Name = "Rollback Already Asked For?" };
        earlierRollback.SetDisplayText("Rollback Already Asked For?");

        var setEarlierRollback = new SetVariable
        {
            Id = "SetEarlierRollback", Name = "Earlier Rollback", Variable = disposition,
            Value = new(ctx => IncidentResponse.DispositionForEarlier(rollbackState.Get(ctx) ?? "")),
        };
        setEarlierRollback.SetDisplayText("Earlier Rollback");
        var emitRollbackSkipped = Emit("EmitRollbackSkipped", IncidentEvents.RollbackSkipped,
            ctx => $"a rollback for this incident was already asked for ({rollbackState.Get(ctx)})");

        var emitRollbackRequested = Emit("EmitRollbackRequested", IncidentEvents.RollbackRequested,
            ctx => $"plan step {rollbackStep.Get(ctx)}; lookup={rollbackLookup.Get(ctx)}");

        // The rollback itself is emergency-rollback's: it resolves the target, checks the gate and
        // always waits for a tenant owner or admin. Only the facts are passed; no approval switch.
        var dispatchRollback = new DispatchWorkflow
        {
            Id = "DispatchEmergencyRollback", Name = "Roll Back (emergency-rollback)",
            WorkflowDefinitionId = new(EmergencyRollback.DefinitionId),
            Input = new(ctx =>
            {
                var input = new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx) ?? "",
                    ["tenantId"] = tenantId.Get(ctx) ?? "",
                    // Only the step id: the step's description is model-written text, and the
                    // incident is named by the correlation id (review M7).
                    ["reason"] = $"Incident response plan step {rollbackStepId.Get(ctx)}",
                    ["correlationId"] = IncidentResponse.RollbackCorrelationId(incidentId.Get(ctx) ?? ""),
                };
                if (!string.IsNullOrWhiteSpace(badRef.Get(ctx))) input["badRef"] = badRef.Get(ctx)!;
                return input;
            }),
            WaitForCompletion = new(true),
            Result = new(rollbackResult),
        };
        dispatchRollback.SetDisplayText("Roll Back (emergency-rollback)");

        var readRollback = new SetVariable
        {
            Id = "ReadRollback", Name = "Read Rollback Result", Variable = disposition,
            Value = new(ctx => IncidentResponse.DispositionFor(Read(rollbackResult.Get(ctx), "status"))),
        };
        readRollback.SetDisplayText("Read Rollback Result");

        // ── 4. Postmortem ──
        var dispatchPostmortem = Stage("DispatchPostmortem", "Write The Postmortem (incident-postmortem)", IncidentPostmortemWorkflow.DefinitionId, postmortemResult,
            ctx => new Dictionary<string, object>
            {
                ["rollbackSummary"] = IncidentBindingHelper.DescribeRollback(disposition.Get(ctx), rollbackStep.Get(ctx)),
            });
        var readPostmortem = ReadStage("ReadPostmortem", "Read Postmortem", postmortemResult, postmortemOk, postmortemDocId, "postmortem");
        var postmortemAccepted = new FlowDecision(ctx => postmortemOk.Get(ctx)) { Id = "PostmortemAccepted", Name = "Postmortem Accepted?" };
        postmortemAccepted.SetDisplayText("Postmortem Accepted?");

        var recovered = new FlowDecision(ctx => IncidentResponse.IsRecovered(disposition.Get(ctx))) { Id = "Recovered", Name = "Production Recovered?" };
        recovered.SetDisplayText("Production Recovered?");
        var emitResolved = Emit("EmitResponseResolved", IncidentEvents.ResponseResolved, ctx => $"rollback={disposition.Get(ctx)}");
        var emitResolvedWithoutRecovery = Emit("EmitResponseResolvedWithoutRecovery", IncidentEvents.ResponseResolvedWithoutRecovery,
            ctx => $"the rollback the plan asked for did not happen: {disposition.Get(ctx)}");
        var emitFailed = Emit("EmitResponseFailed", IncidentEvents.ResponseFailed, ctx => error.Get(ctx));

        var output = new Sequence
        {
            Id = "ExposeOutput", Name = "Expose Output",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutputStatus", OutputName = new("status"), OutputValue = new(ctx => (object)IncidentResponse.FinalStatus(postmortemOk.Get(ctx), disposition.Get(ctx))) }, "Output status"),
                WithLabel(new SetOutput { Id = "OutputIncidentId", OutputName = new("incidentId"), OutputValue = new(ctx => (object)(incidentId.Get(ctx) ?? "")) }, "Output incidentId"),
                WithLabel(new SetOutput { Id = "OutputFailedStage", OutputName = new("failedStage"), OutputValue = new(ctx => (object)(failedStage.Get(ctx) ?? "")) }, "Output failedStage"),
                WithLabel(new SetOutput { Id = "OutputDiagnosisId", OutputName = new("diagnosisDocumentId"), OutputValue = new(ctx => (object)(diagnosisDocId.Get(ctx) ?? "")) }, "Output diagnosisDocumentId"),
                WithLabel(new SetOutput { Id = "OutputPlanId", OutputName = new("planDocumentId"), OutputValue = new(ctx => (object)(planDocId.Get(ctx) ?? "")) }, "Output planDocumentId"),
                WithLabel(new SetOutput { Id = "OutputPostmortemId", OutputName = new("postmortemDocumentId"), OutputValue = new(ctx => (object)(postmortemDocId.Get(ctx) ?? "")) }, "Output postmortemDocumentId"),
                WithLabel(new SetOutput { Id = "OutputRollbackDisposition", OutputName = new("rollbackDisposition"), OutputValue = new(ctx => (object)(disposition.Get(ctx) ?? IncidentResponse.Disposition.None)) }, "Output rollbackDisposition"),
                WithLabel(new SetOutput { Id = "OutputFailedOutcome", OutputName = new("failedOutcome"), OutputValue = new(ctx => (object)(failedOutcome.Get(ctx) ?? "")) }, "Output failedOutcome"),
                WithLabel(new SetOutput { Id = "OutputError", OutputName = new("error"), OutputValue = new(ctx => (object)(error.Get(ctx) ?? "")) }, "Output error"),
            },
        };
        output.SetDisplayText("Expose Output");

        var flowchart = new Flowchart
        {
            Id = "IncidentResponseFlowchart", Name = "Incident Response Flowchart",
            Start = defaultOutcome,
            Activities =
            {
                defaultOutcome, readInputs, inputsValid, computeReEntry, readPositionStage, freshRun, emitStarted,
                dispatchDiagnosis, readDiagnosis, diagnosisAccepted,
                dispatchPlan, readPlan, planAccepted,
                readRollbackStep, planAsksRollback, setNoRollback, findRollback, lookupFailed, setLookupFailed,
                earlierRollback, setEarlierRollback, emitRollbackSkipped,
                emitRollbackRequested, dispatchRollback, readRollback,
                dispatchPostmortem, readPostmortem, postmortemAccepted,
                recovered, emitResolved, emitResolvedWithoutRecovery, emitFailed, output,
            },
            Connections =
            {
                Connect(defaultOutcome, readInputs),
                Connect(readInputs, inputsValid),
                ConnectOutcome(inputsValid, "True", computeReEntry),
                ConnectOutcome(inputsValid, "False", emitFailed),
                Connect(computeReEntry, readPositionStage),
                Connect(readPositionStage, freshRun),
                ConnectOutcome(freshRun, "True", emitStarted),
                Connect(emitStarted, dispatchDiagnosis),
                ConnectOutcome(freshRun, "False", dispatchDiagnosis),

                Connect(dispatchDiagnosis, readDiagnosis),
                Connect(readDiagnosis, diagnosisAccepted),
                ConnectOutcome(diagnosisAccepted, "True", dispatchPlan),
                ConnectOutcome(diagnosisAccepted, "False", emitFailed),

                Connect(dispatchPlan, readPlan),
                Connect(readPlan, planAccepted),
                ConnectOutcome(planAccepted, "True", readRollbackStep),
                Connect(readRollbackStep, planAsksRollback),
                ConnectOutcome(planAccepted, "False", emitFailed),

                ConnectOutcome(planAsksRollback, "False", setNoRollback),
                Connect(setNoRollback, dispatchPostmortem),
                ConnectOutcome(planAsksRollback, "True", findRollback),
                ConnectOutcome(findRollback, FindIncidentRollbackActivity.OutcomeDone, lookupFailed),
                ConnectOutcome(lookupFailed, "True", setLookupFailed),
                Connect(setLookupFailed, emitFailed),
                ConnectOutcome(lookupFailed, "False", earlierRollback),
                ConnectOutcome(earlierRollback, "True", setEarlierRollback),
                Connect(setEarlierRollback, emitRollbackSkipped),
                Connect(emitRollbackSkipped, dispatchPostmortem),
                ConnectOutcome(earlierRollback, "False", emitRollbackRequested),
                Connect(emitRollbackRequested, dispatchRollback),
                Connect(dispatchRollback, readRollback),
                Connect(readRollback, dispatchPostmortem),

                Connect(dispatchPostmortem, readPostmortem),
                Connect(readPostmortem, postmortemAccepted),
                ConnectOutcome(postmortemAccepted, "True", recovered),
                ConnectOutcome(recovered, "True", emitResolved),
                ConnectOutcome(recovered, "False", emitResolvedWithoutRecovery),
                Connect(emitResolvedWithoutRecovery, output),
                ConnectOutcome(postmortemAccepted, "False", emitFailed),
                Connect(emitResolved, output),
                Connect(emitFailed, output),
            },
        };

        // Mutually exclusive branches meet here, some behind a suspended child: explicit joins
        // (Elsa 3.5's implicit join would wait for branches that never run — see FlowJoins).
        FlowJoins.WaitAny(flowchart, dispatchDiagnosis, dispatchPostmortem, emitFailed, output);
        builder.Root = flowchart;
    }

    /// <summary>Inputs passed to every stage as given.</summary>
    private static readonly string[] PassThroughInputs =
        ["workItemJson", "telemetryContext", "recentChanges", "conventions", "findings", "acceptanceRulesJson"];

    private static string Read(IDictionary<string, object>? result, string key)
        => result is null ? "" : LifecycleBindingHelper.ReadString(result, key) ?? "";

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
