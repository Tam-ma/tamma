using System.Globalization;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities;
using Tamma.Activities.Documents;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Documents.Types;
using Tamma.ElsaServer.Workflows.Helpers;
using ExprContext = Elsa.Expressions.Models.ExpressionExecutionContext;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Story 39-6 — the generic document lifecycle sub-workflow
/// (<c>DefinitionId = "document-lifecycle"</c>). Runs
/// <c>PRODUCE → VALIDATE (bounded repair) → REVIEW → REVISE (bounded) → ACCEPT</c>
/// for ANY registered document type, driven purely by inputs: a producer dispatch
/// spec (<c>producerRole</c> + <c>producerAction</c> + <c>producerVariablesJson</c>),
/// a document type key, lineage anchors, and the resolved acceptance rules.
///
/// <para>All decision logic lives in the pure <see cref="DocumentLifecycleHelper"/>
/// (D1) — this graph only ROUTES. Every transition emits a <c>DOCUMENT.*</c> DCB
/// event. The ACCEPT stage builds an <see cref="AcceptanceRequest"/>, publishes it
/// through <see cref="PublishAcceptanceRequestActivity"/>, and suspends on 39-8's
/// <see cref="WaitForDocumentDecisionActivity"/> — it contains NO accept-decision
/// <c>llm-call</c> and NO branch that skips the decision (D5). The workflow exits as
/// <c>accepted</c>, <c>rejected</c>, or one of the four typed <c>escalated</c>
/// outcomes, each carrying full lineage (D7); parents switch on <c>status</c> first.</para>
///
/// <para><b>Story 39-10 (D6).</b> Resumable by construction: it SUSPENDS on the
/// canonical <see cref="WaitForDocumentDecisionActivity"/> bookmark AND re-enters from
/// the latest accepted state after a crash — declared <c>[ResumeBehavior(Both)]</c> and
/// enforced by <c>ResumableStandardStructuralTests</c>. Init consults
/// <see cref="ComputeReEntryPositionActivity"/> and routes idempotent guards:
/// <c>Complete</c> short-circuits to the accepted terminal (emitting
/// <c>DOCUMENT.REENTERED</c>, never a second <c>DOCUMENT.ACCEPTED</c>); <c>Review</c>
/// skips produce/validate; <c>Accept</c> re-suspends on the recovered session; <c>Produce</c>
/// runs fresh.</para>
/// </summary>
[ResumeBehavior(ResumeMode.Both, SuspendActivities = new[] { typeof(WaitForDocumentDecisionActivity) })]
public class DocumentLifecycleWorkflow : WorkflowBase
{
    /// <summary>The stable review-producer definition-id contract 39-7 adopts (D10).</summary>
    private const string DefaultReviewDefinitionId = "document-review";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Document Lifecycle";
        builder.DefinitionId = "document-lifecycle";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description =
            "Generic produce → validate (bounded repair) → review → revise (bounded) → accept " +
            "lifecycle for any registered document type";

        // ── Loop state (D1 — ONE variable) ─────────────────────────────
        var stateJson = builder.WithVariable<string>("LifecycleState", "").Persisted();

        // ── Plain producer-dispatch vars (default "" so the drift scanner
        //    materialises the three llm-call dispatches as DATA-DRIVEN, D3) ──
        var producerRole = builder.WithVariable<string>("ProducerRole", "").Persisted();
        var producerAction = builder.WithVariable<string>("ProducerAction", "").Persisted();
        var producerVariablesJson = builder.WithVariable<string>("ProducerVariablesJson", "{}").Persisted();
        var documentType = builder.WithVariable<string>("DocumentType", "").Persisted();
        var issueId = builder.WithVariable<string>("IssueId", "").Persisted();
        var correlationId = builder.WithVariable<string>("CorrelationId", "").Persisted();
        var reviewDefId = builder.WithVariable<string>("ReviewDefinitionId", DefaultReviewDefinitionId).Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        // Story 41-22 (review M6) — optional bound on the decision wait (0 = none, the default).
        var decisionExpiryMinutes = builder.WithVariable<int>("DecisionExpiryMinutes", 0).Persisted();
        // Whether the producer (produce, repair, revise) may use tools. Off unless the binding
        // passes producerEnableTools = true; even then llm-call runs tools only when the template
        // (or the tenant's override) allows them too. ProducerToolsOptInTests pins which bindings
        // opt in.
        var producerEnableTools = builder.WithVariable<bool>("ProducerEnableTools", false).Persisted();
        // Story 39-15 (D3) — optional cross-document validation context (default "" = skip).
        // When non-empty it is forwarded to the type's IDocumentType.ValidateWithContext at
        // VALIDATE, so a type (currently TestSpec) can check a binding that cannot be seen
        // payload-only (a test case referencing a task not in the consumed plan).
        var validationContextJson = builder.WithVariable<string>("ValidationContextJson", "").Persisted();

        // ── Denormalised scalars for emit tags / gate inputs ───────────
        var sessionId = builder.WithVariable<string>("SessionId", "").Persisted();
        var currentDocId = builder.WithVariable<string>("CurrentDocumentId", "").Persisted();
        var currentDocJson = builder.WithVariable<string>("CurrentDocumentJson", "").Persisted();
        var currentRound = builder.WithVariable<int>("CurrentRound", 0).Persisted();
        var rulesReference = builder.WithVariable<string>("RulesReference", "").Persisted();
        var acceptRequestedAtUtc = builder.WithVariable<string>("AcceptRequestedAtUtc", "").Persisted();
        var acceptanceRequestJson = builder.WithVariable<string>("AcceptanceRequestJson", "").Persisted();

        // ── Story 39-11 (D6 / AC7) persist↔emit linkage ────────────────
        // The pre-minted DOCUMENT.* transition event id, minted ONCE per
        // persisting transition into this durable workflow variable (Elsa
        // replays it across suspend/resume — never a bare Guid.NewGuid() at
        // two sites). It is threaded to BOTH the emit
        // (EmitDocumentEventActivity.EventId) and the adjacent persist
        // (PersistDocumentInstanceActivity.CorrelatingEventId) so the
        // domain_events row and the document_instances row share one id.
        var transitionEventId = builder.WithVariable<string>("TransitionEventId", "").Persisted();

        // ── Dispatch result containers ─────────────────────────────────
        var produceResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var repairResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var reviseResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var reviewResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        // The provider that wrote the draft under review (Desktop #503): set by each produce, repair
        // and revise call that returns a draft; "" for a draft loaded on re-entry (author unknown).
        var draftProvider = builder.WithVariable<string>("DraftProvider", "").Persisted();

        // ── Routing flags ──────────────────────────────────────────────
        var producedOk = builder.WithVariable<bool>("ProducedOk", false).Persisted();
        var lastDispatchOk = builder.WithVariable<bool>("LastDispatchOk", false).Persisted();
        var validationOk = builder.WithVariable<bool>("ValidationOk", false).Persisted();
        var ambiguityOver = builder.WithVariable<bool>("AmbiguityOver", false).Persisted();
        var reviewRoute = builder.WithVariable<string>("ReviewRoute", "").Persisted();
        var clampedRoute = builder.WithVariable<string>("ClampedRoute", "").Persisted();
        var escalateOutcome = builder.WithVariable<string>("EscalateOutcome", "").Persisted();
        var requestDelivered = builder.WithVariable<bool>("RequestDelivered", true).Persisted();
        var requestDeliveryError = builder.WithVariable<string>("RequestDeliveryError", "").Persisted();
        var requestDeliveryFailure = builder.WithVariable<string>("RequestDeliveryFailure", "").Persisted();
        // Set when the escalated document could not be saved (review of #758): the run still ends
        // with its status, outcome and draft in the outputs, and says the save failed.
        var waitingPersistFailed = builder.WithVariable<bool>("WaitingPersistFailed", false).Persisted();
        var escalatedPersistFailed = builder.WithVariable<bool>("EscalatedPersistFailed", false).Persisted();
        var escalatedPersistError = builder.WithVariable<string>("EscalatedPersistError", "").Persisted();
        var reviewDecisionWire = builder.WithVariable<string>("ReviewDecisionWire", "approve").Persisted();
        var reviewHasBlocking = builder.WithVariable<bool>("ReviewHasBlocking", false).Persisted();

        // ── Gate outputs ───────────────────────────────────────────────
        var decisionJson = builder.WithVariable<string>("DecisionJson", "").Persisted();
        var decisionChannel = builder.WithVariable<string>("DecisionChannel", "orchestrator").Persisted();
        // Story 39-13 (D6d) — the decider's notes/feedback, surfaced on the terminal as the
        // additive `decisionNotes` output so a lifecycle binding can mirror the legacy
        // Detail on DESIGN.PROPOSAL.APPROVED/REJECTED. Additive-only, like 39-12's documentJson.
        var decisionFeedback = builder.WithVariable<string>("DecisionFeedback", "").Persisted();

        // ── Story 39-13 (D5/D6c) — optional pre-ACCEPT delivery hook ────
        // When `deliveryWorkflowDefinitionId` is non-empty the lifecycle dispatches that
        // sub-workflow on each FRESH entry to ACCEPT (before publishing the acceptance
        // request), so a family binding (Design) can post the document to the issue BEFORE
        // the human decides while keeping the legacy GENERATED/DELIVERED emits on the durable
        // drain. A crash re-entry that resumes AT ACCEPT skips it (DeliveryReEntryGate) so
        // delivery — and its legacy emits — happen exactly once per delivered revision.
        var deliveryDefId = builder.WithVariable<string>("DeliveryWorkflowDefinitionId", "").Persisted();
        var deliveryRepository = builder.WithVariable<string>("DeliveryRepository", "").Persisted();
        // The repository the document is about, saved with it: who may read it follows from this name.
        var documentRepository = builder.WithVariable<string?>("DocumentRepository", null).Persisted();
        var deliveryIssueNumber = builder.WithVariable<int>("DeliveryIssueNumber", 0).Persisted();
        var deliveryResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // ── Story 39-10 re-entry (D6) ──────────────────────────────────
        var reEntryPositionJson = builder.WithVariable<string>("ReEntryPositionJson", "").Persisted();
        var reEntryDocJson = builder.WithVariable<string>("ReEntryDocumentJson", "").Persisted();
        var reEntryStage = builder.WithVariable<string>("ReEntryStage", "produce").Persisted();
        // Review of #754 round 3 — a failed store read ends the run "failed" with the cause.
        var reEntryReadFailed = builder.WithVariable<bool>("ReEntryReadFailed", false).Persisted();
        var reEntryReadError = builder.WithVariable<string>("ReEntryReadError", "").Persisted();
        var outError = builder.WithVariable<string>("OutError", "").Persisted();

        // ── Terminal outputs ───────────────────────────────────────────
        var outStatus = builder.WithVariable<string>("OutStatus", "").Persisted();
        var outOutcome = builder.WithVariable<string>("OutOutcome", "").Persisted();
        var outDocId = builder.WithVariable<string>("OutDocId", "").Persisted();
        var outLifecycleResult = builder.WithVariable<string>("OutLifecycleResult", "{}").Persisted();
        // Story 39-12 (D4) — the accepted revision's PAYLOAD body (not the envelope, not the
        // lineage). A lifecycle binding (e.g. IssueDecompositionWorkflow) needs the typed body to
        // project its own domain output (subtask count, decomposition JSON); the lineage on
        // lifecycleResult only carries id+state. Empty when no draft was ever produced.
        var outDocJson = builder.WithVariable<string>("OutDocJson", "").Persisted();

        // ================================================================
        // ResolveTenantRules — a lifecycle started without rules uses the tenant's own rules
        // for its document type, whatever started it (an incident stage, chat, another
        // workflow). Given rules still win; see DocumentLifecycleHelper.ResolveRulesAsync.
        // ================================================================
        var resolvedRulesJson = builder.WithVariable<string>("ResolvedRulesJson", "").Persisted();
        var resolveTenantRules = new SetVariable
        {
            Id = "ResolveTenantRules", Name = "Resolve Tenant Rules",
            Variable = resolvedRulesJson,
            Value = new Input<object?>(async ctx =>
            {
                var typeKey = ctx.GetInput<string>("documentType") ?? "";
                // An unknown type is left to Init, which refuses it loudly.
                if (!DocumentTypeKeyExtensions.TryParse(typeKey, out _)) return "";
                var services = ctx.ServiceProvider;
                var logger = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                    .GetService<Microsoft.Extensions.Logging.ILogger<DocumentLifecycleWorkflow>>(services);
                var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(
                    ctx.GetInput<string>("acceptanceRulesJson"), typeKey, ctx.GetInput<string>("tenantId"),
                    Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<Tamma.Activities.LlmCall.TammaApiClient>(services),
                    DateTimeOffset.UtcNow, logger, ctx.CancellationToken,
                    RulesReadRetry.FromConfiguration(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                        .GetService<Microsoft.Extensions.Configuration.IConfiguration>(services)));
                return JsonSerializer.Serialize(resolved, DocumentJson.Options);
            }),
        };
        resolveTenantRules.SetDisplayText("Resolve Tenant Rules");

        // A lifecycle that runs without its tenant's rules is recorded, in its own step after the
        // rules are kept, so a crash inside ResolveTenantRules can't record it twice.
        static ResolvedAcceptanceRules? ReadResolved(string json)
            => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<ResolvedAcceptanceRules>(json, DocumentJson.Options);
        var rulesFellBack = new FlowDecision(ctx => ReadResolved(resolvedRulesJson.Get(ctx)) is { Source: AcceptanceRulesSource.Fallback })
        {
            Id = "RulesFellBack", Name = "Rules Fell Back?",
        };
        rulesFellBack.SetDisplayText("Rules Fell Back?");
        var emitRulesFallback = new EmitDocumentEventActivity
        {
            Id = "EmitRulesFallback", Name = "Emit Rules Fallback",
            EventType = new(DocumentEvents.RulesFallback),
            DocumentType = new(ctx => ReadResolved(resolvedRulesJson.Get(ctx))?.DocumentTypeKey ?? ""),
            IssueId = new(ctx => ctx.GetInput<string>("issueId") ?? ""),
            Repository = new(ctx => ReadRepository(ctx.GetInput<string>("documentRepository"), ctx.GetInput<string>("repository"))),
            CorrelationId = new(ctx => ctx.GetInput<string>("correlationId") ?? ""),
            TenantId = new(ctx => ctx.GetInput<string>("tenantId") ?? ""),
            Detail = new(ctx => ReadResolved(resolvedRulesJson.Get(ctx))?.FallbackReason ?? ""),
            DataJson = new(ctx => JsonSerializer.Serialize(new
            {
                tenantId = ctx.GetInput<string>("tenantId"),
                documentType = ReadResolved(resolvedRulesJson.Get(ctx))?.DocumentTypeKey,
                reason = ReadResolved(resolvedRulesJson.Get(ctx))?.FallbackReason,
            })),
        };
        emitRulesFallback.SetDisplayText("Emit Rules Fallback");

        // ================================================================
        // Init — read + validate inputs (D2/D4), mint session, seed state
        // ================================================================
        var init = new SetVariable
        {
            Id = "Init", Name = "Init",
            Variable = stateJson,
            Value = new(ctx =>
            {
                var role = FirstNonEmpty(ctx.GetInput<string>("producerRole"), ctx.GetInput<string>("agentRole"));
                var action = ctx.GetInput<string>("producerAction") ?? ctx.GetInput<string>("action") ?? "";
                var variablesJson = ctx.GetInput<string>("producerVariablesJson") ?? "{}";
                var typeKey = ctx.GetInput<string>("documentType") ?? "";
                var issue = ctx.GetInput<string>("issueId") ?? "";
                var corr = ctx.GetInput<string>("correlationId") ?? "";
                var feedbackVar = ctx.GetInput<string>("feedbackVariableName") ?? DocumentLifecycleHelper.DefaultFeedbackVariable;
                var rulesInput = ctx.GetInput<string>("acceptanceRulesJson") ?? "";
                var reviewDef = FirstNonEmpty(ctx.GetInput<string>("reviewWorkflowDefinitionId"), DefaultReviewDefinitionId);
                var tenant = ctx.GetInput<string>("tenantId") ?? "";
                double? ambiguityScore = TryGetDouble(ctx.GetInput<object>("ambiguityScore"));

                var sid = ctx.GetInput<Guid>("sessionId");
                if (sid == Guid.Empty) sid = UuidV7.NewGuid();

                // Story 41-2 AC3 — the OPTIONAL upstream lineage anchor. A binding that
                // knows which accepted document its produce descends from (41-2: the
                // accepted Clarification, else the Findings) hands the id here, and every
                // draft this lifecycle mints carries it into `document_instances`
                // .parent_document_id. Absent/blank/unparseable ⇒ null, which is what
                // every pre-41-2 producer supplies, so their persisted rows are unchanged.
                // Read as object + ToString so a caller may hand either a string id or a
                // Guid without a conversion throw at the dispatch boundary.
                var parentDocId = DocumentLifecycleHelper.ParseParentDocumentId(
                    ctx.GetInput<object>("parentDocumentId")?.ToString());

                var resolvedJson = resolvedRulesJson.Get(ctx);
                var rules = string.IsNullOrEmpty(resolvedJson)
                    ? DocumentLifecycleHelper.ResolveRules(rulesInput, typeKey, DateTimeOffset.UtcNow)
                    : JsonSerializer.Deserialize<ResolvedAcceptanceRules>(resolvedJson, DocumentJson.Options)!;

                // Fail-loud producer spec + type key validation (D2/AC1).
                var state = DocumentLifecycleHelper.Init(
                    role, action, variablesJson, typeKey, issue, corr, sid, feedbackVar, ambiguityScore, rules,
                    parentDocumentId: parentDocId);

                producerRole.Set(ctx, role);
                producerAction.Set(ctx, action);
                producerVariablesJson.Set(ctx, string.IsNullOrWhiteSpace(variablesJson) ? "{}" : variablesJson);
                documentType.Set(ctx, typeKey);
                issueId.Set(ctx, issue);
                correlationId.Set(ctx, corr);
                reviewDefId.Set(ctx, reviewDef);
                tenantId.Set(ctx, tenant);
                // One reader for every form a window arrives in (JsonElement number or string,
                // CLR number, text); 0 = no limit here. Bindings resolve 0 to their default.
                producerEnableTools.Set(ctx, ReadOptIn(ctx.GetInput<object>("producerEnableTools")));
                decisionExpiryMinutes.Set(ctx, LifecycleBindingHelper.ReadDecisionExpiryMinutes(
                    ctx.GetInput<object>("decisionExpiryMinutes")));
                validationContextJson.Set(ctx, ctx.GetInput<string>("validationContextJson") ?? "");
                // Story 39-13 (D5) — optional pre-ACCEPT delivery spec (default "" = skip).
                deliveryDefId.Set(ctx, ctx.GetInput<string>("deliveryWorkflowDefinitionId") ?? "");
                deliveryRepository.Set(ctx, ctx.GetInput<string>("repository") ?? "");
                documentRepository.Set(ctx, ReadRepository(ctx.GetInput<string>("documentRepository"), ctx.GetInput<string>("repository")));
                deliveryIssueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                sessionId.Set(ctx, sid.ToString());
                currentRound.Set(ctx, 0);
                rulesReference.Set(ctx, state.RulesReference);

                return DocumentLifecycleHelper.Serialize(state);
            })
        };
        init.SetDisplayText("Init");

        // ================================================================
        // RE-ENTRY (39-10, D6) — reconstruct resume position + idempotent guards
        // ================================================================
        var computeReEntry = new ComputeReEntryPositionActivity
        {
            Id = "ComputeReEntryPosition", Name = "Compute Re-Entry Position",
            IssueId = new(ctx => issueId.Get(ctx)),
            DocumentType = new(ctx => documentType.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            CorrelationId = new(ctx => correlationId.Get(ctx)),
            PositionJson = new(reEntryPositionJson),
            ExistingDocumentJson = new(reEntryDocJson),
            // Review of #754 round 3: a store read that throws no longer faults the run (which left
            // the caller to guess "escalated" and lost the error). It ends "failed" with the cause.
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
            Variable = outStatus,
            Value = new(ctx =>
            {
                outOutcome.Set(ctx, "");
                outError.Set(ctx, "The document's earlier progress could not be read from the document store ("
                    + reEntryReadError.Get(ctx) + "). Nothing was produced.");
                return DocumentLifecycleResult.StatusFailed;
            })
        };
        recordReEntryReadFailure.SetDisplayText("Record Re-Entry Read Failure");

        var applyReEntry = new SetVariable
        {
            Id = "ApplyReEntry", Name = "Apply Re-Entry",
            Variable = reEntryStage,
            Value = new(ctx =>
            {
                var position = DocumentLifecycleHelper.DeserializeReEntryPosition(reEntryPositionJson.Get(ctx));
                if (position is null)
                    return "produce";

                var existingJson = reEntryDocJson.Get(ctx);
                DocumentEnvelope? existing = null;
                if (!string.IsNullOrWhiteSpace(existingJson))
                {
                    try { existing = DocumentJson.Deserialize(existingJson); }
                    catch (JsonException) { existing = null; }
                }

                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                state = DocumentLifecycleHelper.ApplyReEntry(state, position, existing);
                stateJson.Set(ctx, DocumentLifecycleHelper.Serialize(state));
                UpdateCurrent(ctx, state, currentDocId, currentDocJson, currentRound);

                // Accept re-entry re-suspends on the SAME recovered decision session (D6). The
                // acceptance request names that session too, so the request a decider answers is
                // the one the wait is on, and the window keeps counting from the original request
                // instead of restarting (Story 41-22, review F6).
                if (position.ResumeAt == LifecycleResumeStage.Accept &&
                    position.PendingDecisionSessionId is Guid recovered && recovered != Guid.Empty)
                {
                    sessionId.Set(ctx, recovered.ToString());
                    state = state with { SessionId = recovered };
                    stateJson.Set(ctx, DocumentLifecycleHelper.Serialize(state));
                    if (position.PendingDecisionRequestedAtUtc is DateTime askedAt)
                        acceptRequestedAtUtc.Set(ctx, new DateTimeOffset(DateTime.SpecifyKind(askedAt, DateTimeKind.Utc))
                            .ToString("O", CultureInfo.InvariantCulture));
                }

                return position.ResumeAt switch
                {
                    LifecycleResumeStage.Complete => "complete",
                    LifecycleResumeStage.Accept => "accept",
                    LifecycleResumeStage.Review => "review",
                    _ => "produce",
                };
            })
        };
        applyReEntry.SetDisplayText("Apply Re-Entry");

        var reEntryCompleteGate = new FlowDecision(ctx => reEntryStage.Get(ctx) == "complete")
        { Id = "ReEntryCompleteGate", Name = "Already Accepted?" };
        reEntryCompleteGate.SetDisplayText("Already Accepted?");
        var reEntryReviewGate = new FlowDecision(ctx => reEntryStage.Get(ctx) == "review")
        { Id = "ReEntryReviewGate", Name = "Re-enter At Review?" };
        reEntryReviewGate.SetDisplayText("Re-enter At Review?");
        var reEntryAcceptGate = new FlowDecision(ctx => reEntryStage.Get(ctx) == "accept")
        { Id = "ReEntryAcceptGate", Name = "Re-enter At Accept?" };
        reEntryAcceptGate.SetDisplayText("Re-enter At Accept?");
        // Loop head for the REVISE round. A revised draft must be re-validated, but the
        // revise path cannot loop straight back to ValidateDraft: the re-entry gates
        // above jump into REVIEW and ACCEPT, so ValidateDraft does not lie on every path
        // to the revise step, and Elsa rejects that back edge at run time ("Invalid
        // backward connection") — every revise round faulted. The revise path instead
        // sets the stage to "validate" and loops back to the head of this gate chain,
        // which does dominate it; this gate then routes straight to ValidateDraft.
        var reEntryValidateGate = new FlowDecision(ctx => reEntryStage.Get(ctx) == "validate")
        { Id = "ReEntryValidateGate", Name = "Re-validate A Revision?" };
        reEntryValidateGate.SetDisplayText("Re-validate A Revision?");
        var loopToValidate = new SetVariable
        {
            Id = "LoopToValidate", Name = "Loop To Validate",
            Variable = reEntryStage,
            Value = new(_ => (object)"validate"),
        };
        loopToValidate.SetDisplayText("Loop To Validate");

        // ================================================================
        // PRODUCE — dispatch llm-call (agentRole/action/variables + documentType/issueId)
        // ================================================================
        var dispatchProduce = LlmDispatch(
            "DispatchProduce", "Dispatch Produce",
            producerRole, producerAction, producerVariablesJson, documentType, issueId, tenantId, deliveryRepository, producerEnableTools, produceResult);

        var ingestProduce = new SetVariable
        {
            Id = "IngestProduce", Name = "Ingest Produce",
            Variable = stateJson,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                var (newState, ok, _) = IngestDraft(
                    produceResult.Get(ctx), state, DocumentLifecycleHelper.DraftOrigin.Produce);
                if (ok) draftProvider.Set(ctx, DocumentLifecycleHelper.ReadProviderUsed(produceResult.Get(ctx)));
                producedOk.Set(ctx, ok);
                lastDispatchOk.Set(ctx, ok);
                UpdateCurrent(ctx, newState, currentDocId, currentDocJson, currentRound);
                return DocumentLifecycleHelper.Serialize(newState);
            })
        };
        ingestProduce.SetDisplayText("Ingest Produce");

        var emitProduced = new EmitDocumentEventActivity
        {
            Id = "EmitProduced", Name = "Emit Produced",
            EventType = new(ctx => producedOk.Get(ctx) ? DocumentEvents.ProducedSuccess : DocumentEvents.ProducedFailed),
            DocumentId = new(ctx => currentDocId.Get(ctx)),
            DocumentType = new(ctx => documentType.Get(ctx)),
            Round = new(ctx => currentRound.Get(ctx)),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => documentRepository.Get(ctx)),
            CorrelationId = new(ctx => correlationId.Get(ctx)),
            SessionId = new(ctx => sessionId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => producedOk.Get(ctx) ? "Draft produced" : "Producer llm-call failed or unparseable"),
        };
        emitProduced.SetDisplayText("Emit Produced");

        // ================================================================
        // VALIDATE — the type's deterministic validator (shared loop target)
        // ================================================================
        var validateDraft = new SetVariable
        {
            Id = "ValidateDraft", Name = "Validate Draft",
            Variable = validationOk,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                bool ok;
                if (!lastDispatchOk.Get(ctx) || state.Current is null)
                {
                    state = DocumentLifecycleHelper.WithViolations(state, new[]
                    {
                        new DocumentViolation("PRODUCE_FAILED",
                            "The producer did not return a parseable document payload for this turn."),
                    });
                    ok = false;
                }
                else
                {
                    // Story 39-15 (D3) — forward the optional cross-document context to the
                    // type's ValidateWithContext (DIM default = context-free Validate).
                    var contextJson = validationContextJson.Get(ctx) ?? "";
                    var validator = DocumentTypeRegistry.Resolve(state.TypeKey);
                    var result = string.IsNullOrWhiteSpace(contextJson)
                        ? validator.Validate(state.Current.Payload)
                        : validator.ValidateWithContext(state.Current.Payload, contextJson);
                    state = DocumentLifecycleHelper.WithViolations(state, result.Violations);
                    ok = result.IsValid;
                    if (ok)
                        state = DocumentLifecycleHelper.TransitionCurrent(state, DocumentState.Validated, DateTimeOffset.UtcNow);
                }
                UpdateCurrent(ctx, state, currentDocId, currentDocJson, currentRound);
                stateJson.Set(ctx, DocumentLifecycleHelper.Serialize(state));
                return ok;
            })
        };
        validateDraft.SetDisplayText("Validate Draft");

        var emitValidated = new EmitDocumentEventActivity
        {
            Id = "EmitValidated", Name = "Emit Validated",
            EventType = new(ctx => validationOk.Get(ctx) ? DocumentEvents.ValidatedSuccess : DocumentEvents.ValidatedFailed),
            DocumentId = new(ctx => currentDocId.Get(ctx)),
            DocumentType = new(ctx => documentType.Get(ctx)),
            Round = new(ctx => currentRound.Get(ctx)),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => documentRepository.Get(ctx)),
            CorrelationId = new(ctx => correlationId.Get(ctx)),
            SessionId = new(ctx => sessionId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Detail = new(ctx => validationOk.Get(ctx) ? "Draft validated" : "Draft failed deterministic validation"),
        };
        emitValidated.SetDisplayText("Emit Validated");

        var validationGate = new FlowDecision(ctx => validationOk.Get(ctx))
        { Id = "ValidationGate", Name = "Valid?" };
        validationGate.SetDisplayText("Valid?");

        // ── Repair ring (OUTER) ────────────────────────────────────────
        var repairCheck = new FlowDecision(ctx =>
            DocumentLifecycleHelper.ShouldRepair(DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx))))
        { Id = "RepairCheck", Name = "Can Repair?" };
        repairCheck.SetDisplayText("Can Repair?");

        var prepareRepair = new SetVariable
        {
            Id = "PrepareRepair", Name = "Prepare Repair",
            Variable = producerVariablesJson,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                state = DocumentLifecycleHelper.IncrementRepairAttempts(state);
                var vars = DocumentLifecycleHelper.BuildRepairVariables(
                    state.ProducerVariablesJson, state.LastViolations, state.FeedbackVariableName);
                stateJson.Set(ctx, DocumentLifecycleHelper.Serialize(state));
                currentRound.Set(ctx, state.Round);
                return vars;
            })
        };
        prepareRepair.SetDisplayText("Prepare Repair");

        var dispatchRepair = LlmDispatch(
            "DispatchRepair", "Dispatch Repair",
            producerRole, producerAction, producerVariablesJson, documentType, issueId, tenantId, deliveryRepository, producerEnableTools, repairResult);

        var ingestRepair = new SetVariable
        {
            Id = "IngestRepair", Name = "Ingest Repair",
            Variable = stateJson,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                // A repair REPLACES the draft it repairs at the same chain position —
                // it inherits that draft's supersedes edge (null for a first draft),
                // never resets it (.dev/bugs/repair-after-revise-breaks-supersession-chain.md).
                var (newState, ok, _) = IngestDraft(
                    repairResult.Get(ctx), state, DocumentLifecycleHelper.DraftOrigin.Repair);
                if (ok) draftProvider.Set(ctx, DocumentLifecycleHelper.ReadProviderUsed(repairResult.Get(ctx)));
                lastDispatchOk.Set(ctx, ok);
                UpdateCurrent(ctx, newState, currentDocId, currentDocJson, currentRound);
                return DocumentLifecycleHelper.Serialize(newState);
            })
        };
        ingestRepair.SetDisplayText("Ingest Repair");

        // ================================================================
        // AMBIGUITY (D8) — post-validate escalation short-circuit
        // ================================================================
        var ambiguityCheck = new SetVariable
        {
            Id = "AmbiguityCheck", Name = "Ambiguity Check",
            Variable = ambiguityOver,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                var payloadJson = state.Current?.Payload.GetRawText();
                return DocumentLifecycleHelper.IsAmbiguityAboveThreshold(
                    state.TypeKey, payloadJson, state.Rules.Rules, state.AmbiguityScore);
            })
        };
        ambiguityCheck.SetDisplayText("Ambiguity Check");

        var ambiguityGate = new FlowDecision(ctx => ambiguityOver.Get(ctx))
        { Id = "AmbiguityGate", Name = "Ambiguity Over Threshold?" };
        ambiguityGate.SetDisplayText("Ambiguity Over Threshold?");

        // ================================================================
        // REVIEW — dispatch the 39-7 producer (variable-backed definition id, D10)
        // ================================================================
        var emitReviewRequested = DocEvent(
            "EmitReviewRequested", "Emit Review Requested", DocumentEvents.ReviewRequested,
            currentDocId, documentType, currentRound, issueId, documentRepository, correlationId, sessionId, tenantId,
            "Review requested");

        var dispatchReview = new DispatchWorkflow
        {
            Id = "DispatchReview", Name = "Dispatch Review",
            WorkflowDefinitionId = new(ctx => reviewDefId.Get(ctx)),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["documentJson"] = currentDocJson.Get(ctx) ?? "",
                // The work item the document answers, so the reviewers judge the document
                // against it (prompt audit 2026-12). Read from the producer's variables.
                ["workItemJson"] = DocumentLifecycleHelper.ReadWorkItem(producerVariablesJson.Get(ctx)),
                ["documentType"] = documentType.Get(ctx) ?? "",
                ["issueId"] = issueId.Get(ctx) ?? "",
                ["correlationId"] = correlationId.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                // The reviewer avoids the provider that wrote this draft (Desktop #503).
                ["avoidProvider"] = draftProvider.Get(ctx) ?? "",
                ["acceptanceRulesJson"] = AcceptanceRulesJson.Serialize(
                    DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx)).Rules.Rules),
            }),
            WaitForCompletion = new(true),
            Result = new(reviewResult),
        };
        dispatchReview.SetDisplayText("Dispatch Review");

        var ingestReview = new SetVariable
        {
            Id = "IngestReview", Name = "Ingest Review",
            Variable = reviewRoute,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                var reviewJson = ReadReviewJson(reviewResult.Get(ctx));

                var facts = DocumentLifecycleHelper.ExtractReviewFacts(reviewJson);
                reviewDecisionWire.Set(ctx, facts.Decision.ToWire());
                reviewHasBlocking.Set(ctx, facts.HasBlockingIssues);

                // Build + append the review envelope, transition current → Reviewed.
                if (facts.Usable && !string.IsNullOrWhiteSpace(reviewJson) && state.Current is not null)
                {
                    var reviewEnvelope = BuildReviewEnvelope(state, reviewJson!, reviewDefId.Get(ctx));
                    state = DocumentLifecycleHelper.AppendReview(state, reviewEnvelope);
                    state = DocumentLifecycleHelper.TransitionCurrent(state, DocumentState.Reviewed, DateTimeOffset.UtcNow);
                }

                var route = DocumentLifecycleHelper.ComputeReviewRoute(state, reviewJson);
                UpdateCurrent(ctx, state, currentDocId, currentDocJson, currentRound);
                stateJson.Set(ctx, DocumentLifecycleHelper.Serialize(state));
                return route switch
                {
                    DocumentLifecycleHelper.ReviewRoute.Accept => "accept",
                    DocumentLifecycleHelper.ReviewRoute.Revise => "revise",
                    DocumentLifecycleHelper.ReviewRoute.RoundsExhausted => "rounds-exhausted",
                    _ => "undecidable",
                };
            })
        };
        ingestReview.SetDisplayText("Ingest Review");

        var emitReviewed = DocEvent(
            "EmitReviewed", "Emit Reviewed", DocumentEvents.Reviewed,
            currentDocId, documentType, currentRound, issueId, documentRepository, correlationId, sessionId, tenantId,
            "Review landed");

        var routeAccept = new FlowDecision(ctx => reviewRoute.Get(ctx) == "accept")
        { Id = "RouteAccept", Name = "Approved?" };
        routeAccept.SetDisplayText("Approved?");
        var routeRevise = new FlowDecision(ctx => reviewRoute.Get(ctx) == "revise")
        { Id = "RouteRevise", Name = "Revise?" };
        routeRevise.SetDisplayText("Revise?");
        var routeRounds = new FlowDecision(ctx => reviewRoute.Get(ctx) == "rounds-exhausted")
        { Id = "RouteRounds", Name = "Rounds Exhausted?" };
        routeRounds.SetDisplayText("Rounds Exhausted?");

        // ================================================================
        // REVISE — mint a new superseding draft (D9), bounded
        // ================================================================
        var emitRevisionStarted = DocEvent(
            "EmitRevisionStarted", "Emit Revision Started", DocumentEvents.RevisionStarted,
            currentDocId, documentType, currentRound, issueId, documentRepository, correlationId, sessionId, tenantId,
            "Revision started");
        // AC7 — thread the pre-minted transition id so the emitted event and the
        // adjacent PersistRevised row (the about-to-be-superseded draft) share it.
        emitRevisionStarted.EventId = new(ctx => transitionEventId.Get(ctx));

        var prepareRevision = new SetVariable
        {
            Id = "PrepareRevision", Name = "Prepare Revision",
            Variable = producerVariablesJson,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                state = DocumentLifecycleHelper.IncrementRound(state);
                var reviewJson = state.Reviews.Count == 0 ? null : state.Reviews[^1].Payload.GetRawText();
                var vars = DocumentLifecycleHelper.BuildRevisionVariables(
                    state.ProducerVariablesJson, reviewJson, state.FeedbackVariableName,
                    // Set only when a decision, not the review, asked for this revision; used once.
                    decisionJson.Get(ctx) is { Length: > 0 } decided ? (ParseDecision(decided) as AcceptanceDecision.RequestRevision)?.Notes : null);
                decisionJson.Set(ctx, "");
                // On a repair-then-revise the producer var base is the original spec.
                stateJson.Set(ctx, DocumentLifecycleHelper.Serialize(state));
                currentRound.Set(ctx, state.Round);
                return vars;
            })
        };
        prepareRevision.SetDisplayText("Prepare Revision");

        var dispatchRevise = LlmDispatch(
            "DispatchRevise", "Dispatch Revise",
            producerRole, producerAction, producerVariablesJson, documentType, issueId, tenantId, deliveryRepository, producerEnableTools, reviseResult);

        var ingestRevise = new SetVariable
        {
            Id = "IngestRevise", Name = "Ingest Revise",
            Variable = stateJson,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                var (newState, ok, _) = IngestDraft(
                    reviseResult.Get(ctx), state, DocumentLifecycleHelper.DraftOrigin.Revise);
                if (ok) draftProvider.Set(ctx, DocumentLifecycleHelper.ReadProviderUsed(reviseResult.Get(ctx)));
                lastDispatchOk.Set(ctx, ok);
                UpdateCurrent(ctx, newState, currentDocId, currentDocJson, currentRound);
                return DocumentLifecycleHelper.Serialize(newState);
            })
        };
        ingestRevise.SetDisplayText("Ingest Revise");

        // ================================================================
        // ACCEPT — publish + ONE gate (D5). No FlowDecision between them.
        // ================================================================
        var buildAcceptanceRequest = new SetVariable
        {
            Id = "BuildAcceptanceRequest", Name = "Build Acceptance Request",
            Variable = acceptanceRequestJson,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                // D4/39-8 — stamp the request time (durationMs basis; fail-loud if missing). A
                // re-entry at Accept keeps the recovered original time, so neither the duration
                // nor the decision window restarts (Story 41-22, review F6). Any later round (a
                // revision) is a new request and gets a new time.
                if (reEntryStage.Get(ctx) != "accept" || string.IsNullOrWhiteSpace(acceptRequestedAtUtc.Get(ctx)))
                    acceptRequestedAtUtc.Set(ctx, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

                var request = new AcceptanceRequest
                {
                    DecisionSessionId = state.SessionId,
                    Document = state.Current!,
                    Review = state.Reviews[^1],
                    Lineage = state.Drafts,
                    RoundsUsed = state.Round,
                    Rules = state.Rules,
                    IssueId = state.IssueId,
                    Repository = documentRepository.Get(ctx) is { Length: > 0 } repository ? repository : null,
                };
                return JsonSerializer.Serialize(request, DocumentJson.Options);
            })
        };
        buildAcceptanceRequest.SetDisplayText("Build Acceptance Request");

        var publishRequest = new PublishAcceptanceRequestActivity
        {
            Id = "PublishAcceptanceRequest", Name = "Publish Acceptance Request",
            RequestJson = new(ctx => acceptanceRequestJson.Get(ctx)),
            // The request record carries no tenant; the channel write is scoped to the run's.
            TenantId = new(ctx => tenantId.Get(ctx)),
            Delivered = new(requestDelivered),
            DeliveryError = new(requestDeliveryError),
            DeliveryFailure = new(requestDeliveryFailure),
        };
        publishRequest.SetDisplayText("Publish Acceptance Request");

        var waitForDecision = new WaitForDocumentDecisionActivity
        {
            Id = "WaitForDocumentDecision", Name = "Wait For Document Decision",
            SessionId = new(ctx => Guid.TryParse(sessionId.Get(ctx), out var g) ? g : Guid.Empty),
            TenantId = new(ctx => tenantId.Get(ctx)),
            RequestedAtUtc = new(ctx => acceptRequestedAtUtc.Get(ctx)),
            RulesReference = new(ctx => rulesReference.Get(ctx)),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => documentRepository.Get(ctx)),
            DocumentId = new(ctx => currentDocId.Get(ctx)),
            DocumentType = new(ctx => documentType.Get(ctx)),
            CorrelationId = new(ctx => correlationId.Get(ctx)),
            Round = new(ctx => (int?)DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx)).Round),
            ExpireAfterMinutes = new(ctx => decisionExpiryMinutes.Get(ctx) > 0 ? decisionExpiryMinutes.Get(ctx) : (int?)null),
            // An undelivered request escalates at once (request-undelivered) instead of waiting.
            RequestDelivered = new(ctx => requestDelivered.Get(ctx)),
            DeliveryError = new(ctx => requestDeliveryError.Get(ctx)),
            DeliveryFailure = new(ctx => requestDeliveryFailure.Get(ctx)),
            DecisionJson = new(decisionJson),
            Feedback = new(decisionFeedback),
            Channel = new(decisionChannel),
        };
        waitForDecision.SetDisplayText("Wait For Document Decision");

        // Story 39-13 (D5) — pre-ACCEPT delivery: dispatch the delivery sub-workflow (if any)
        // BEFORE publishing the acceptance request. Variable-backed definition id (default ""),
        // so a no-delivery lifecycle skips it entirely via HasDeliveryGate.
        // The document is saved before anyone is asked about it: a person decides only on a stored
        // document, because who may read it is checked on what is stored. When it can't be saved, nobody
        // is asked and the run escalates, as for a document that could not be delivered.
        // A run with no tenant can never save: it goes on to the publish step, which says why nobody was asked.
        var persistWaiting = PersistDoc("PersistWaiting", "Persist Waiting",
            currentDocJson, null, tenantId, documentRepository);
        persistWaiting.CaptureFailure = new(true);
        persistWaiting.PersistFailed = new(waitingPersistFailed);
        var savedGate = new FlowDecision(ctx =>
            !waitingPersistFailed.Get(ctx) || string.IsNullOrWhiteSpace(tenantId.Get(ctx))) { Id = "SavedGate", Name = "Saved?" };
        savedGate.SetDisplayText("Saved?");

        var hasDeliveryGate = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(deliveryDefId.Get(ctx)))
        { Id = "HasDeliveryGate", Name = "Deliver Before Accept?" };
        hasDeliveryGate.SetDisplayText("Deliver Before Accept?");

        // Delivery must happen EXACTLY ONCE per document (filed back from
        // `.dev/findings/assessment-family-policy-gaps.md` #3). The ACCEPT region has TWO
        // inbound edges: the review-approved edge (RouteAccept) and the 39-10 crash re-entry
        // edge (ReEntryAcceptGate). On the re-entry edge the document was already delivered
        // before the gate suspended, so re-dispatching would re-emit the delivery child's
        // legacy events (DESIGN.PROPOSAL.GENERATED / DELIVERED). Gate the dispatch on the
        // re-entry position exactly as the family bindings gate their own pre-lifecycle emits
        // (39-10 pattern): only a run that did NOT resume at ACCEPT delivers. A revise round
        // that loops back through REVIEW into ACCEPT DOES re-deliver — that is a NEW revision
        // the decider has not seen, not a duplicate of an already-delivered one.
        var deliveryReEntryGate = new FlowDecision(ctx => reEntryStage.Get(ctx) != "accept")
        { Id = "DeliveryReEntryGate", Name = "First Entry To Accept?" };
        deliveryReEntryGate.SetDisplayText("First Entry To Accept?");

        var dispatchDelivery = new DispatchWorkflow
        {
            Id = "DispatchDelivery", Name = "Dispatch Delivery",
            WorkflowDefinitionId = new(ctx => deliveryDefId.Get(ctx)),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["documentJson"] = currentDocJson.Get(ctx) ?? "",
                ["documentType"] = documentType.Get(ctx) ?? "",
                ["issueId"] = issueId.Get(ctx) ?? "",
                ["repository"] = deliveryRepository.Get(ctx) ?? "",
                ["issueNumber"] = deliveryIssueNumber.Get(ctx),
                ["sessionId"] = sessionId.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["correlationId"] = correlationId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(deliveryResult),
        };
        dispatchDelivery.SetDisplayText("Dispatch Delivery");

        // The delivery child must confirm the document reached the decider. A failed or
        // missing delivery escalates (delivery-failed) instead of publishing an acceptance
        // request nobody was shown.
        var deliveryOkGate = new FlowDecision(ctx => IsDeliveryConfirmed(deliveryResult.Get(ctx)))
        { Id = "DeliveryOkGate", Name = "Delivered?" };
        deliveryOkGate.SetDisplayText("Delivered?");

        var applyGuardrails = new SetVariable
        {
            Id = "ApplyGuardrails", Name = "Apply Guardrails",
            Variable = clampedRoute,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                var proposed = ParseDecision(decisionJson.Get(ctx));
                var channel = ParseChannel(decisionChannel.Get(ctx));
                var facts = new ReviewFacts(ParseReviewDecision(reviewDecisionWire.Get(ctx)), reviewHasBlocking.Get(ctx));

                var typeKey = DocumentTypeKeyExtensions.Parse(state.TypeKey);
                var gateCtx = new AcceptanceGateContext(
                    DocumentType: typeKey,
                    AgentActionWire: producerAction.Get(ctx),
                    Review: facts,
                    RoundsUsed: state.Round,
                    Rules: state.Rules.Rules,
                    DeciderChannel: channel)
                {
                    // The type's person-required rule over the document being decided: only a
                    // person may accept when it holds, whatever the autonomy dial says.
                    HumanRequirement = HumanAcceptance.EvaluateEnvelopeJson(typeKey, currentDocJson.Get(ctx)),
                };

                var clamped = AcceptanceGuardrails.Clamp(proposed, gateCtx);
                switch (clamped)
                {
                    case AcceptanceDecision.Accept:
                        return "accept";
                    case AcceptanceDecision.RequestRevision:
                        return "revise";
                    case AcceptanceDecision.Reject:
                        return "reject";
                    case AcceptanceDecision.Escalate esc:
                        escalateOutcome.Set(ctx, DocumentLifecycleHelper.OutcomeForEscalationReason(esc.Reason).ToWire());
                        return "escalate";
                    default:
                        escalateOutcome.Set(ctx, DocumentLifecycleOutcome.ReviewUndecidable.ToWire());
                        return "escalate";
                }
            })
        };
        applyGuardrails.SetDisplayText("Apply Guardrails");

        var acceptGate = new FlowDecision(ctx => clampedRoute.Get(ctx) == "accept")
        { Id = "AcceptGate", Name = "Accept?" };
        acceptGate.SetDisplayText("Accept?");
        var rejectGate = new FlowDecision(ctx => clampedRoute.Get(ctx) == "reject")
        { Id = "RejectGate", Name = "Reject?" };
        rejectGate.SetDisplayText("Reject?");
        var reviseGate = new FlowDecision(ctx => clampedRoute.Get(ctx) == "revise")
        { Id = "ReviseGate", Name = "Request Revision?" };
        reviseGate.SetDisplayText("Request Revision?");

        // ================================================================
        // Terminal builders
        // ================================================================
        // Escalate-outcome seeds (each sets the wire outcome then → EmitEscalated).
        var seedValidationExhausted = SeedEscalate("SeedValidationExhausted", "Seed Validation Exhausted",
            escalateOutcome, DocumentLifecycleOutcome.ValidationExhausted);
        var seedAmbiguity = SeedEscalate("SeedAmbiguity", "Seed Ambiguity",
            escalateOutcome, DocumentLifecycleOutcome.AmbiguityAboveThreshold);
        var seedRounds = SeedEscalate("SeedRoundsExhausted", "Seed Rounds Exhausted",
            escalateOutcome, DocumentLifecycleOutcome.RoundsExhausted);
        var seedUndecidable = SeedEscalate("SeedReviewUndecidable", "Seed Review Undecidable",
            escalateOutcome, DocumentLifecycleOutcome.ReviewUndecidable);
        var seedDeliveryFailed = SeedEscalate("SeedDeliveryFailed", "Seed Delivery Failed",
            escalateOutcome, DocumentLifecycleOutcome.DeliveryFailed);

        var emitAccepted = TerminalEmit("EmitAccepted", "Emit Accepted", DocumentEvents.Accepted,
            currentDocId, documentType, currentRound, issueId, documentRepository, correlationId, sessionId, tenantId, escalateOutcome, "Document accepted");
        var emitRejected = TerminalEmit("EmitRejected", "Emit Rejected", DocumentEvents.Rejected,
            currentDocId, documentType, currentRound, issueId, documentRepository, correlationId, sessionId, tenantId, escalateOutcome, "Document rejected (human decision)");
        var emitEscalated = TerminalEmit("EmitEscalated", "Emit Escalated", DocumentEvents.Escalated,
            currentDocId, documentType, currentRound, issueId, documentRepository, correlationId, sessionId, tenantId, escalateOutcome, "Document escalated");
        // AC7 — each terminal emit shares its pre-minted id with the adjacent
        // Persist{Accepted|Rejected|Escalated} row (persisted AFTER the finalize
        // that stamps the terminal DocumentState onto the envelope).
        emitAccepted.EventId = new(ctx => transitionEventId.Get(ctx));
        emitRejected.EventId = new(ctx => transitionEventId.Get(ctx));
        emitEscalated.EventId = new(ctx => transitionEventId.Get(ctx));

        var finalizeAccepted = Finalize("FinalizeAccepted", "Finalize Accepted",
            stateJson, DocumentState.Accepted, outStatus, outOutcome, outDocId, outLifecycleResult, outDocJson,
            currentDocId, currentDocJson, currentRound, TerminalKind.Accepted, escalateOutcome);
        var finalizeRejected = Finalize("FinalizeRejected", "Finalize Rejected",
            stateJson, DocumentState.Rejected, outStatus, outOutcome, outDocId, outLifecycleResult, outDocJson,
            currentDocId, currentDocJson, currentRound, TerminalKind.Rejected, escalateOutcome);
        var finalizeEscalated = Finalize("FinalizeEscalated", "Finalize Escalated",
            stateJson, DocumentState.Escalated, outStatus, outOutcome, outDocId, outLifecycleResult, outDocJson,
            currentDocId, currentDocJson, currentRound, TerminalKind.Escalated, escalateOutcome);

        // ================================================================
        // Story 39-11 (D6) — document_instances persist wiring
        // ================================================================
        // The store keeps one row per envelope id; a superseding revise inserts a new
        // row AND flips its predecessor to 'superseded' (DocumentInstanceRepository, D4).
        // PersistWaiting may have written the row already, as in review: a later write of
        // the same id then only moves its status and event. The write points are:
        //   • PersistWaiting — persists the CURRENT draft before a decision is asked for.
        //   • PersistRevised — persists the CURRENT draft at REVISION_STARTED, just
        //     BEFORE it is superseded, so the supersession chain has its ancestor.
        //   • Persist{Accepted|Rejected|Escalated} — persists the FINAL draft AFTER
        //     its terminal Finalize stamps Accepted/Rejected/Escalated, so
        //     GetLatestAcceptedAsync returns the accepted body and the terminal
        //     row's supersedes-lookup resolves the ancestor written above.
        // A draft is superseded XOR terminal, never both.
        // Each persist is fail-loud: a store failure FAULTS the run (the document is
        // the product, not telemetry).
        var mintRevisionEventId = MintEventId("MintRevisionEventId", "Mint Revision Event Id", transitionEventId);
        var mintAcceptedEventId = MintEventId("MintAcceptedEventId", "Mint Accepted Event Id", transitionEventId);
        var mintRejectedEventId = MintEventId("MintRejectedEventId", "Mint Rejected Event Id", transitionEventId);
        var mintEscalatedEventId = MintEventId("MintEscalatedEventId", "Mint Escalated Event Id", transitionEventId);

        var persistRevised = PersistDoc("PersistRevised", "Persist Revised",
            currentDocJson, transitionEventId, tenantId, documentRepository);
        var persistAccepted = PersistDoc("PersistAccepted", "Persist Accepted",
            currentDocJson, transitionEventId, tenantId, documentRepository);
        var persistRejected = PersistDoc("PersistRejected", "Persist Rejected",
            currentDocJson, transitionEventId, tenantId, documentRepository);
        var persistEscalated = PersistDoc("PersistEscalated", "Persist Escalated",
            currentDocJson, transitionEventId, tenantId, documentRepository);
        // Review of #758 — an escalation is how the run hands a problem to a person, so it must end
        // even when the document store cannot be reached (a tenantless run gets 403; the API may be
        // down). The escalate persist records its failure instead of faulting; the outputs keep the
        // escalated draft and lifecycle result for a later save, and persistError says it failed.
        // The other persists stay fail-loud.
        persistEscalated.CaptureFailure = new(true);
        persistEscalated.PersistFailed = new(escalatedPersistFailed);
        persistEscalated.PersistError = new(escalatedPersistError);

        // An escalation can be reached with NO draft ever produced (a producer that
        // never returned a parseable payload → validation exhausted). Nothing to
        // persist there; gate the escalate persist on a present envelope so the
        // fail-loud "non-empty EnvelopeJson" guard is not tripped on empty state.
        // A draft that never passed validation is not persisted either: the store validates
        // every write and refuses it, which would fault the workflow instead of escalating
        // (review of #677 — an oversized plan the repair loop could not shrink).
        var escalateHasDocumentGate = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(currentDocJson.Get(ctx))
            && escalateOutcome.Get(ctx) != DocumentLifecycleOutcome.ValidationExhausted.ToWire())
        { Id = "EscalateHasDocumentGate", Name = "Escalated Document To Persist?" };
        escalateHasDocumentGate.SetDisplayText("Escalated Document To Persist?");

        // 39-10 (D6) — Complete short-circuit terminal: the document of this type is ALREADY
        // accepted. Emits NO second DOCUMENT.ACCEPTED (DOCUMENT.REENTERED was emitted by
        // ComputeReEntryPosition) and does NOT re-transition the already-accepted envelope.
        var finalizeReenteredComplete = new SetVariable
        {
            Id = "FinalizeReenteredComplete", Name = "Finalize Reentered Complete",
            Variable = outStatus,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                var docId = state.Current?.Id ?? Guid.Empty;
                var result = DocumentLifecycleHelper.BuildAccepted(state, docId);
                outOutcome.Set(ctx, result.Outcome?.ToWire() ?? "");
                outDocId.Set(ctx, result.DocumentId?.ToString() ?? "");
                outLifecycleResult.Set(ctx, JsonSerializer.Serialize(result, DocumentJson.Options));
                // D4 — surface the already-accepted revision's payload on the short-circuit path too.
                outDocJson.Set(ctx, state.Current is null ? "" : state.Current.Payload.GetRawText());
                return result.Status;
            })
        };
        finalizeReenteredComplete.SetDisplayText("Finalize Reentered Complete");

        var setOutputs = new Sequence
        {
            Id = "SetOutputs", Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutputStatus", OutputName = new("status"), OutputValue = new(ctx => (object)outStatus.Get(ctx)) }, "Output status"),
                WithLabel(new SetOutput { Id = "OutputOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(outOutcome.Get(ctx) ?? "")) }, "Output outcome"),
                WithLabel(new SetOutput { Id = "OutputDocumentId", OutputName = new("documentId"), OutputValue = new(ctx => (object)(outDocId.Get(ctx) ?? "")) }, "Output documentId"),
                WithLabel(new SetOutput { Id = "OutputLifecycleResult", OutputName = new("lifecycleResult"), OutputValue = new(ctx => (object)(outLifecycleResult.Get(ctx) ?? "{}")) }, "Output lifecycleResult"),
                // Story 39-12 (D4) — the accepted revision's payload body, for lifecycle bindings.
                WithLabel(new SetOutput { Id = "OutputDocumentJson", OutputName = new("documentJson"), OutputValue = new(ctx => (object)(outDocJson.Get(ctx) ?? "")) }, "Output documentJson"),
                // Review of #758 — non-empty when the escalated document could not be saved.
                WithLabel(new SetOutput { Id = "OutputPersistError", OutputName = new("persistError"), OutputValue = new(ctx => (object)(escalatedPersistError.Get(ctx) ?? "")) }, "Output persistError"),
                // Story 39-13 (D6d) — the decider's notes, for a binding's legacy Detail mirror.
                WithLabel(new SetOutput { Id = "OutputDecisionNotes", OutputName = new("decisionNotes"), OutputValue = new(ctx => (object)(decisionFeedback.Get(ctx) ?? "")) }, "Output decisionNotes"),
                WithLabel(new SetOutput { Id = "OutputSessionId", OutputName = new("sessionId"), OutputValue = new(ctx => (object)(sessionId.Get(ctx) ?? "")) }, "Output sessionId"),
                // Review of #754 round 3 — why a "failed" run failed; empty otherwise.
                WithLabel(new SetOutput { Id = "OutputError", OutputName = new("error"), OutputValue = new(ctx => (object)(outError.Get(ctx) ?? "")) }, "Output error"),
                // Review of #754 round 3 — where this run re-entered (produce/validate/review/accept/complete),
                // so a caller can tell "accepted in this run" from "already accepted" by the child's own read.
                // Review of #754 round 4 — the parent the terminal document carries, so a caller reports
                // the lineage of the document it got back, not the one it asked for.
                WithLabel(new SetOutput { Id = "OutputParentDocumentId", OutputName = new("parentDocumentId"), OutputValue = new(ctx => (object)DocumentLifecycleHelper.CurrentParentId(stateJson.Get(ctx))) }, "Output parentDocumentId"),
                WithLabel(new SetOutput { Id = "OutputReEntryStage", OutputName = new("reEntryStage"), OutputValue = new(ctx => (object)(reEntryStage.Get(ctx) ?? "")) }, "Output reEntryStage"),
            }
        };
        setOutputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "Finish", Name = "Finish" };
        finish.SetDisplayText("Finish");

        // ================================================================
        // Flowchart wiring
        // ================================================================
        var flowchart = new Flowchart
        {
            Id = "DocumentLifecycleFlowchart",
            Start = resolveTenantRules,
            Activities =
            {
                resolveTenantRules, rulesFellBack, emitRulesFallback, init,
                computeReEntry, reEntryReadOk, recordReEntryReadFailure, applyReEntry,
                reEntryCompleteGate, reEntryReviewGate, reEntryAcceptGate, reEntryValidateGate, finalizeReenteredComplete,
                loopToValidate,
                dispatchProduce, ingestProduce, emitProduced,
                validateDraft, emitValidated, validationGate,
                repairCheck, prepareRepair, dispatchRepair, ingestRepair,
                ambiguityCheck, ambiguityGate,
                emitReviewRequested, dispatchReview, ingestReview, emitReviewed,
                routeAccept, routeRevise, routeRounds,
                emitRevisionStarted, prepareRevision, dispatchRevise, ingestRevise,
                buildAcceptanceRequest, persistWaiting, savedGate, hasDeliveryGate, deliveryReEntryGate, dispatchDelivery, deliveryOkGate, seedDeliveryFailed,
                publishRequest, waitForDecision, applyGuardrails,
                acceptGate, rejectGate, reviseGate,
                seedValidationExhausted, seedAmbiguity, seedRounds, seedUndecidable,
                mintRevisionEventId, mintAcceptedEventId, mintRejectedEventId, mintEscalatedEventId,
                emitAccepted, emitRejected, emitEscalated,
                finalizeAccepted, finalizeRejected, finalizeEscalated,
                persistRevised, persistAccepted, persistRejected, persistEscalated,
                escalateHasDocumentGate,
                setOutputs, finish,
            },
            Connections =
            {
                // 39-10 re-entry gate chain (D6): Init → compute → apply → guards.
                Connect(resolveTenantRules, rulesFellBack),
                ConnectOutcome(rulesFellBack, "True", emitRulesFallback),
                ConnectOutcome(rulesFellBack, "False", init),
                Connect(emitRulesFallback, init),
                Connect(init, computeReEntry),
                Connect(computeReEntry, reEntryReadOk),
                ConnectOutcome(reEntryReadOk, "True", applyReEntry),
                ConnectOutcome(reEntryReadOk, "False", recordReEntryReadFailure),
                Connect(recordReEntryReadFailure, setOutputs),
                Connect(applyReEntry, reEntryCompleteGate),
                ConnectOutcome(reEntryCompleteGate, "True", finalizeReenteredComplete),
                ConnectOutcome(reEntryCompleteGate, "False", reEntryReviewGate),
                ConnectOutcome(reEntryReviewGate, "True", emitReviewRequested),
                ConnectOutcome(reEntryReviewGate, "False", reEntryAcceptGate),
                ConnectOutcome(reEntryAcceptGate, "True", buildAcceptanceRequest),
                ConnectOutcome(reEntryAcceptGate, "False", reEntryValidateGate),
                ConnectOutcome(reEntryValidateGate, "True", validateDraft),
                ConnectOutcome(reEntryValidateGate, "False", dispatchProduce),
                Connect(finalizeReenteredComplete, setOutputs),

                Connect(dispatchProduce, ingestProduce),
                Connect(ingestProduce, emitProduced),
                Connect(emitProduced, validateDraft),
                Connect(validateDraft, emitValidated),
                Connect(emitValidated, validationGate),

                ConnectOutcome(validationGate, "True", ambiguityCheck),
                ConnectOutcome(validationGate, "False", repairCheck),

                ConnectOutcome(repairCheck, "True", prepareRepair),
                Connect(prepareRepair, dispatchRepair),
                Connect(dispatchRepair, ingestRepair),
                Connect(ingestRepair, validateDraft),
                ConnectOutcome(repairCheck, "False", seedValidationExhausted),

                Connect(ambiguityCheck, ambiguityGate),
                ConnectOutcome(ambiguityGate, "True", seedAmbiguity),
                ConnectOutcome(ambiguityGate, "False", emitReviewRequested),

                Connect(emitReviewRequested, dispatchReview),
                Connect(dispatchReview, ingestReview),
                Connect(ingestReview, emitReviewed),
                Connect(emitReviewed, routeAccept),

                ConnectOutcome(routeAccept, "True", buildAcceptanceRequest),
                ConnectOutcome(routeAccept, "False", routeRevise),
                ConnectOutcome(routeRevise, "True", mintRevisionEventId),
                ConnectOutcome(routeRevise, "False", routeRounds),
                ConnectOutcome(routeRounds, "True", seedRounds),
                ConnectOutcome(routeRounds, "False", seedUndecidable),

                // REVISE — mint the transition id, emit REVISION_STARTED, then
                // persist the current (about-to-be-superseded) draft BEFORE the new
                // revision is minted, so the supersession chain has its ancestor.
                Connect(mintRevisionEventId, emitRevisionStarted),
                Connect(emitRevisionStarted, persistRevised),
                Connect(persistRevised, prepareRevision),
                Connect(prepareRevision, dispatchRevise),
                Connect(dispatchRevise, ingestRevise),
                Connect(ingestRevise, loopToValidate),
                Connect(loopToValidate, reEntryCompleteGate),

                // ACCEPT — save → (optional delivery) → publish → gate (NO decision between them) → guardrails → route.
                // Delivery is behind TWO gates: "is a delivery workflow configured?" and
                // "is this the first entry into ACCEPT?" (the exactly-once re-entry pin).
                Connect(buildAcceptanceRequest, persistWaiting),
                Connect(persistWaiting, savedGate),
                ConnectOutcome(savedGate, "True", hasDeliveryGate),
                ConnectOutcome(savedGate, "False", seedDeliveryFailed),
                ConnectOutcome(hasDeliveryGate, "True", deliveryReEntryGate),
                ConnectOutcome(hasDeliveryGate, "False", publishRequest),
                ConnectOutcome(deliveryReEntryGate, "True", dispatchDelivery),
                ConnectOutcome(deliveryReEntryGate, "False", publishRequest),
                Connect(dispatchDelivery, deliveryOkGate),
                ConnectOutcome(deliveryOkGate, "True", publishRequest),
                ConnectOutcome(deliveryOkGate, "False", seedDeliveryFailed),
                Connect(publishRequest, waitForDecision),
                ConnectOutcome(waitForDecision, "Accept", applyGuardrails),
                ConnectOutcome(waitForDecision, "RequestRevision", applyGuardrails),
                ConnectOutcome(waitForDecision, "Reject", applyGuardrails),
                ConnectOutcome(waitForDecision, "Escalate", applyGuardrails),
                Connect(applyGuardrails, acceptGate),
                ConnectOutcome(acceptGate, "True", mintAcceptedEventId),
                ConnectOutcome(acceptGate, "False", rejectGate),
                ConnectOutcome(rejectGate, "True", mintRejectedEventId),
                ConnectOutcome(rejectGate, "False", reviseGate),
                ConnectOutcome(reviseGate, "True", mintRevisionEventId),
                ConnectOutcome(reviseGate, "False", mintEscalatedEventId),

                // Escalate seeds → mint the escalate transition id → shared escalated terminal
                Connect(seedValidationExhausted, mintEscalatedEventId),
                Connect(seedAmbiguity, mintEscalatedEventId),
                Connect(seedRounds, mintEscalatedEventId),
                Connect(seedUndecidable, mintEscalatedEventId),
                Connect(seedDeliveryFailed, mintEscalatedEventId),

                // Terminals — mint id → emit → finalize (stamps the terminal
                // DocumentState) → persist the final envelope → outputs. The persist
                // sits AFTER finalize so the store row carries the accepted / rejected
                // / escalated status (not the pre-terminal reviewed state).
                Connect(mintAcceptedEventId, emitAccepted),
                Connect(emitAccepted, finalizeAccepted),
                Connect(finalizeAccepted, persistAccepted),
                Connect(persistAccepted, setOutputs),

                Connect(mintRejectedEventId, emitRejected),
                Connect(emitRejected, finalizeRejected),
                Connect(finalizeRejected, persistRejected),
                Connect(persistRejected, setOutputs),

                Connect(mintEscalatedEventId, emitEscalated),
                Connect(emitEscalated, finalizeEscalated),
                Connect(finalizeEscalated, escalateHasDocumentGate),
                ConnectOutcome(escalateHasDocumentGate, "True", persistEscalated),
                ConnectOutcome(escalateHasDocumentGate, "False", setOutputs),
                Connect(persistEscalated, setOutputs),

                Connect(setOutputs, finish),
            }
        };

        // Every convergence point above merges mutually exclusive branches. Without an
        // explicit WaitAny join, Elsa treats each as an implicit WaitAllActive join that
        // never fires when a branch behind a loop is never visited — the run then
        // completes silently with empty outputs (see FlowJoins).
        FlowJoins.WaitAny(flowchart,
            validateDraft, emitReviewRequested, buildAcceptanceRequest, publishRequest, applyGuardrails,
            mintRevisionEventId, mintEscalatedEventId, seedDeliveryFailed, setOutputs);
        builder.Root = flowchart;
    }

    // ====================================================================
    // Node factories
    // ====================================================================

    private static DispatchWorkflow LlmDispatch(
        string id, string name,
        Variable<string> role, Variable<string> action, Variable<string> variablesJson,
        Variable<string> documentType, Variable<string> issueId, Variable<string> tenantId,
        Variable<string> deliveryRepository,
        Variable<bool> producerEnableTools, Variable<IDictionary<string, object>?> result)
    {
        var dispatch = new DispatchWorkflow
        {
            Id = id, Name = name,
            WorkflowDefinitionId = new("llm-call"),
            Input = new(ctx => new Dictionary<string, object>
            {
                // agentRole is the REAL llm-call input key (LlmCallWorkflow), NOT role.
                ["agentRole"] = role.Get(ctx) ?? "",
                ["action"] = action.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                // Thread documentType + issueId onto the wire request so 39-9's inner
                // repair ring (which selects the validator from documentType) is reachable.
                ["documentType"] = documentType.Get(ctx) ?? "",
                ["issueId"] = issueId.Get(ctx) ?? "",
                // The run's repository: the API pins the producer's read-only repository tool
                // to it, and offers none without it.
                ["repository"] = deliveryRepository.Get(ctx) ?? "",
                ["variables"] = ParseVarsDict(variablesJson.Get(ctx)),
                // The caller's word on tools: false (the default) means no tools whatever the
                // template says; true lets the template decide (llm-call ANDs the two).
                ["enableTools"] = producerEnableTools.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(result),
        };
        dispatch.SetDisplayText(name);
        return dispatch;
    }

    private static EmitDocumentEventActivity DocEvent(
        string id, string name, string eventType,
        Variable<string> docId, Variable<string> docType, Variable<int> round,
        Variable<string> issueId, Variable<string?> documentRepository, Variable<string> corr, Variable<string> session, Variable<string> tenant,
        string detail)
    {
        var e = new EmitDocumentEventActivity
        {
            Id = id, Name = name,
            EventType = new(eventType),
            DocumentId = new(ctx => docId.Get(ctx)),
            DocumentType = new(ctx => docType.Get(ctx)),
            Round = new(ctx => round.Get(ctx)),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => documentRepository.Get(ctx)),
            CorrelationId = new(ctx => corr.Get(ctx)),
            SessionId = new(ctx => session.Get(ctx)),
            TenantId = new(ctx => tenant.Get(ctx)),
            Detail = new(detail),
        };
        e.SetDisplayText(name);
        return e;
    }

    private static EmitDocumentEventActivity TerminalEmit(
        string id, string name, string eventType,
        Variable<string> docId, Variable<string> docType, Variable<int> round,
        Variable<string> issueId, Variable<string?> documentRepository, Variable<string> corr, Variable<string> session, Variable<string> tenant,
        Variable<string> outcome, string detail)
    {
        var e = new EmitDocumentEventActivity
        {
            Id = id, Name = name,
            EventType = new(eventType),
            DocumentId = new(ctx => docId.Get(ctx)),
            DocumentType = new(ctx => docType.Get(ctx)),
            Round = new(ctx => round.Get(ctx)),
            IssueId = new(ctx => issueId.Get(ctx)),
            Repository = new(ctx => documentRepository.Get(ctx)),
            CorrelationId = new(ctx => corr.Get(ctx)),
            SessionId = new(ctx => session.Get(ctx)),
            TenantId = new(ctx => tenant.Get(ctx)),
            Detail = new(detail),
            DataJson = new(ctx => { var o = outcome.Get(ctx); return string.IsNullOrWhiteSpace(o) ? null : $"{{\"outcome\":\"{o}\"}}"; }),
        };
        e.SetDisplayText(name);
        return e;
    }

    /// <summary>
    /// True only when the delivery child explicitly reported <c>success=true</c>. A missing
    /// result or a missing flag is not a delivery.
    /// </summary>
    internal static bool IsDeliveryConfirmed(IDictionary<string, object>? result)
    {
        if (result == null || !result.TryGetValue("success", out var s)) return false;
        return s switch
        {
            bool b => b,
            System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True } => true,
            _ => string.Equals(s?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
        };
    }

    private static SetVariable SeedEscalate(string id, string name, Variable<string> outcome, DocumentLifecycleOutcome value)
    {
        var sv = new SetVariable
        {
            Id = id, Name = name,
            Variable = outcome,
            Value = new(_ => (object)value.ToWire()),
        };
        sv.SetDisplayText(name);
        return sv;
    }

    /// <summary>
    /// Story 39-11 (AC7) — mint a fresh transition event id into a durable workflow
    /// variable, ONCE per persisting transition. A UUID v7 (time-sortable, the house
    /// mint used at Init for the session id) written to a persisted variable so Elsa
    /// replays the same value across suspend/resume — the emit and its adjacent
    /// persist read it from the variable, never a second <c>Guid.NewGuid()</c>.
    /// </summary>
    private static SetVariable MintEventId(string id, string name, Variable<string> target)
    {
        var sv = new SetVariable
        {
            Id = id, Name = name,
            Variable = target,
            Value = new(_ => (object)UuidV7.NewGuid().ToString()),
        };
        sv.SetDisplayText(name);
        return sv;
    }

    /// <summary>
    /// Story 39-11 (D6) — a document_instances persist node. Serializes the current
    /// envelope (<paramref name="envelopeJson"/> is the <c>DocumentJson.Serialize</c>
    /// output already held in the lifecycle's <c>CurrentDocumentJson</c> variable) and
    /// correlates the store row to the pre-minted transition event id (AC7). Fail-loud
    /// by construction — a persist failure FAULTS the run.
    /// </summary>
    private static PersistDocumentInstanceActivity PersistDoc(
        string id, string name,
        Variable<string> envelopeJson, Variable<string>? eventId, Variable<string> tenantId, Variable<string?> documentRepository)
    {
        var p = new PersistDocumentInstanceActivity
        {
            Id = id, Name = name,
            EnvelopeJson = new(ctx => envelopeJson.Get(ctx)),
            CorrelatingEventId = new(ctx => eventId == null ? null : eventId.Get(ctx)),
            TenantId = new(ctx => tenantId.Get(ctx)),
            Repository = new(ctx => documentRepository.Get(ctx)),
        };
        p.SetDisplayText(name);
        return p;
    }

    private enum TerminalKind { Accepted, Rejected, Escalated }

    private static SetVariable Finalize(
        string id, string name,
        Variable<string> stateJson, DocumentState finalState,
        Variable<string> outStatus, Variable<string> outOutcome, Variable<string> outDocId, Variable<string> outResult,
        Variable<string> outDocJson,
        Variable<string> currentDocId, Variable<string> currentDocJson, Variable<int> currentRound,
        TerminalKind kind, Variable<string> escalateOutcome)
    {
        var sv = new SetVariable
        {
            Id = id, Name = name,
            Variable = outStatus,
            Value = new(ctx =>
            {
                var state = DocumentLifecycleHelper.Deserialize(stateJson.Get(ctx));
                if (state.Current is not null)
                    state = DocumentLifecycleHelper.TransitionCurrent(state, finalState, DateTimeOffset.UtcNow);

                var docId = state.Current?.Id;
                DocumentLifecycleResult result = kind switch
                {
                    TerminalKind.Accepted => DocumentLifecycleHelper.BuildAccepted(state, docId ?? Guid.Empty),
                    TerminalKind.Rejected => DocumentLifecycleHelper.BuildRejected(state, docId ?? Guid.Empty),
                    _ => DocumentLifecycleHelper.BuildOutcome(state,
                        DocumentLifecycleOutcomeExtensions.Parse(
                            string.IsNullOrWhiteSpace(escalateOutcome.Get(ctx))
                                ? DocumentLifecycleOutcome.ReviewUndecidable.ToWire()
                                : escalateOutcome.Get(ctx))),
                };

                outOutcome.Set(ctx, result.Outcome?.ToWire() ?? "");
                outDocId.Set(ctx, result.DocumentId?.ToString() ?? "");
                outResult.Set(ctx, JsonSerializer.Serialize(result, DocumentJson.Options));
                // D4 — the terminal revision's payload body (empty when nothing was produced).
                outDocJson.Set(ctx, state.Current is null ? "" : state.Current.Payload.GetRawText());
                UpdateCurrent(ctx, state, currentDocId, currentDocJson, currentRound);
                stateJson.Set(ctx, DocumentLifecycleHelper.Serialize(state));
                return result.Status;
            })
        };
        sv.SetDisplayText(name);
        return sv;
    }

    // ====================================================================
    // Pure helpers (exposed static, no Elsa context)
    // ====================================================================

    private static void UpdateCurrent(
        ExprContext ctx, DocumentLifecycleHelper.LifecycleState state,
        Variable<string> currentDocId, Variable<string> currentDocJson, Variable<int> currentRound)
    {
        var current = state.Current;
        currentDocId.Set(ctx, current?.Id.ToString() ?? "");
        currentDocJson.Set(ctx, current is null ? "" : DocumentJson.Serialize(current));
        currentRound.Set(ctx, state.Round);
    }

    /// <summary>
    /// Ingest a produce/repair/revise result into a fresh draft envelope. The
    /// supersession edge is derived from the producer turn through the pure
    /// <see cref="DocumentLifecycleHelper.ResolveSupersedes"/> (D1) — a repair
    /// INHERITS the current chain position rather than resetting it, so a repair
    /// inside a revise round does not orphan that round's chain.
    /// </summary>
    private static (DocumentLifecycleHelper.LifecycleState State, bool Ok, string PayloadJson) IngestDraft(
        IDictionary<string, object>? result, DocumentLifecycleHelper.LifecycleState state,
        DocumentLifecycleHelper.DraftOrigin origin)
    {
        if (!ReadSuccessFlag(result))
            return (state, false, "{}");

        var text = result!.TryGetValue("llmResponse", out var r) ? r?.ToString() ?? "" : "";
        var payloadJson = ExtractJsonObject(text);
        if (payloadJson is null)
            return (state, false, "{}");

        JsonElement payload;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            payload = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return (state, false, "{}");
        }

        var producer = DocumentProducer.Create(
            state.ProducerRole, state.ProducerAction, DocumentLifecycleHelper.ProducerWorkflowDefinitionId);
        var supersedes = DocumentLifecycleHelper.ResolveSupersedes(state, origin);
        var envelope = DocumentLifecycleHelper.MintDraft(state, payload, producer, supersedes, DateTimeOffset.UtcNow);
        return (DocumentLifecycleHelper.AppendDraft(state, envelope), true, payloadJson);
    }

    // Internal (InternalsVisibleTo Tamma.Activities.Tests) so the ParentDocumentId
    // linkage is asserted by an EXECUTING unit test — the full-runtime execution
    // fixture does not currently run anywhere (see ProseLifecycleExecutionTests).
    internal static DocumentEnvelope BuildReviewEnvelope(
        DocumentLifecycleHelper.LifecycleState state, string reviewJson, string reviewDefId)
    {
        JsonElement payload;
        using (var doc = JsonDocument.Parse(reviewJson))
            payload = doc.RootElement.Clone();

        var reviewerRoleWire = FirstNonEmpty(
            state.Rules.Rules.ReviewerSelection.ReviewerRole,
            state.Rules.Rules.ReviewerSelection.PanelRoles is { Count: > 0 } panel ? panel[0] : null,
            AgentRole.Architect.ToWire());
        var reviewerRole = AgentRoleExtensions.Parse(reviewerRoleWire);
        // MUST match how the reviewer was actually SELECTED. ReviewerSelectionHelper
        // .ResolveDocumentAction picks the lens with the doc-type-AWARE
        // GetPanelActionForRole (39-15), so recording the envelope with the
        // doc-type-agnostic GetReviewActionForRole made the two disagree for
        // `triage-decision`: the reviewer critiqued through the TRIAGE lens while the
        // produced Review claimed the plan/task review lens. The provenance on the
        // Review document was simply wrong. Same call, same arguments, one source.
        var reviewAction = RolePhaseMap.GetPanelActionForRole(reviewerRole, state.TypeKey).ToWire();
        var producer = DocumentProducer.Create(reviewerRoleWire, reviewAction, reviewDefId);

        // Story 41-1c AC5 (type-AGNOSTIC, no prose branch): the Review's
        // ParentDocumentId is the reviewed draft — the 39-11 D8 parent-first
        // linkage, so the lineage never has to fall back to the body probe for
        // lifecycle-minted reviews.
        return DocumentEnvelope.CreateDraft(
            DocumentTypeKey.Review, 1, state.IssueId, state.CorrelationId, producer, payload,
            parentDocumentId: state.Current?.Id,
            now: DateTimeOffset.UtcNow);
    }

    private static string? ReadReviewJson(IDictionary<string, object>? result)
    {
        if (!ReadSuccessFlag(result)) return null;
        if (result!.TryGetValue("reviewJson", out var rj) && rj is not null)
        {
            var s = rj.ToString();
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        // Fallback: the review producer may surface the review as llmResponse text.
        if (result.TryGetValue("llmResponse", out var lr) && lr is not null)
            return ExtractJsonObject(lr.ToString() ?? "");
        return null;
    }

    private static Dictionary<string, object> ParseVarsDict(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object>>(json) ?? new Dictionary<string, object>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object>();
        }
    }

    private static readonly JsonSerializerOptions s_decisionOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static AcceptanceDecision ParseDecision(string? decisionJson)
    {
        if (!string.IsNullOrWhiteSpace(decisionJson))
        {
            try
            {
                var d = JsonSerializer.Deserialize<AcceptanceDecision>(decisionJson, s_decisionOptions);
                if (d is not null) return d;
            }
            catch (JsonException) { /* fall through */ }
        }
        return new AcceptanceDecision.Escalate(AcceptanceEscalationReason.AcceptorJudgment, "unreadable decision payload");
    }

    private static ApprovalChannel ParseChannel(string? channel)
        => EnumWire<ApprovalChannel>.TryParse(channel ?? "", out var c) ? c : ApprovalChannel.Orchestrator;

    private static Tamma.Core.Documents.Types.ReviewDecision ParseReviewDecision(string? wire)
        => EnumWire<Tamma.Core.Documents.Types.ReviewDecision>.TryParse(wire ?? "", out var d)
            ? d
            : Tamma.Core.Documents.Types.ReviewDecision.NeedsDiscussion;

    /// <summary>Fail-closed <c>success</c> flag read from a dispatched workflow result.</summary>
    internal static bool ReadSuccessFlag(IDictionary<string, object>? result)
    {
        if (result == null) return false;
        if (!result.TryGetValue("success", out var s)) return false;
        return ResumeInput.AsBool(s);
    }

    /// <summary>Carve the first <c>{</c> … last <c>}</c> JSON object out of a response.</summary>
    internal static string? ExtractJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        var candidate = text[start..(end + 1)];
        try
        {
            using var _ = JsonDocument.Parse(candidate);
            return candidate;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The repository the document is about: empty when the caller says it has none, null when the caller
    /// passed neither input. Then nobody can tell, and only admins and owners read the document.
    /// </summary>
    internal static string? ReadRepository(string? documentRepository, string? repository) =>
        FirstNonEmpty(documentRepository, repository) is { Length: > 0 } name ? name
            : documentRepository is null && repository is null ? null : "";

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    /// <summary>A binding's opt-in to producer tools: only an explicit true (a bool, a JSON true,
    /// or the text "true") turns it on; anything else, missing included, is off.</summary>
    private static bool ReadOptIn(object? value) => value switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.String } js => string.Equals(js.GetString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase),
        string text => string.Equals(text.Trim(), "true", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static double? TryGetDouble(object? value)
    {
        switch (value)
        {
            case null: return null;
            case double d: return d;
            case float f: return f;
            case int i: return i;
            case long l: return l;
            case decimal m: return (double)m;
            case string s when double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed): return parsed;
            // The HTTP API, chat and a serialized dispatch hand numbers over as JsonElement
            // (Story 41-22, review F1): a window dropped here would leave the wait unbounded.
            case JsonElement { ValueKind: JsonValueKind.Number } n when n.TryGetDouble(out var number): return number;
            case JsonElement { ValueKind: JsonValueKind.String } js
                when double.TryParse(js.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var fromText): return fromText;
            default: return null;
        }
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
