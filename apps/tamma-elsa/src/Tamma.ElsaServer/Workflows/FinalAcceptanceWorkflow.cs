using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Documents;
using Tamma.Api.Services.Agents;
using Tamma.Core.Acceptance;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Final acceptance (definition <c>final-acceptance</c>): does the delivered change do what
/// the issue asked, criterion by criterion? Runs after the code review, before the PR is
/// un-drafted for the merge gate.
///
/// <code>
/// read accepted acceptance-criteria doc ─ none → record needs-human ("triage wrote no criteria")
///   → tester/verify-acceptance   (read-only review run: sees the diff; met | unmet | untested per criterion)
///   → product_owner/review-acceptance (llm-call: accept | gaps | unsure)
///   → guard (FinalAcceptance.Decide): accept only with 0 unmet and 0 untested
///   → record on the issue: comment + one tamma: label
///   → unsure with all criteria met → wait for the issue author's "/tamma accept" reply
/// </code>
///
/// <para>Inputs: <c>repository</c>, <c>issueNumber</c>, <c>branchName</c>, <c>baseBranch</c>,
/// <c>prNumber</c>, <c>prUrl</c>, <c>workItemJson</c>, <c>conventions</c>, <c>tenantId</c>,
/// <c>testResults</c>, <c>canRevise</c> (revision budget left), <c>round</c>, and optional
/// <c>diffNote</c> (replaces the diff in the verifier's prompt; used for a split parent) and
/// <c>previousGapsJson</c> (the last round's gaps: the same work still open is held for a person).</para>
///
/// <para>Outputs: <c>decision</c> (accept | gaps | needs_human | error), <c>detail</c>,
/// <c>gapsJson</c>, <c>criteria</c>, <c>met</c>, <c>unmet</c>, <c>untested</c>,
/// <c>recorded</c>. <c>error</c> means the verifier gave no usable result or the tracker
/// write failed; the caller fails loud.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity), typeof(WaitForDocumentInputActivity) })]
public class FinalAcceptanceWorkflow : WorkflowBase
{
    public const string DefinitionId = "final-acceptance";
    public const string Error = "error";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Final Acceptance";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Check the delivered change against the issue's acceptance criteria and record the result on the tracker";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        // The model that wrote the change: the verify run uses a different one (Desktop #503).
        var authorModel = builder.WithVariable<string>("AuthorModel", "").Persisted();
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var testResults = builder.WithVariable<string>("TestResults", "").Persisted();
        var canRevise = builder.WithVariable<bool>("CanRevise", false).Persisted();
        var reviewedSha = builder.WithVariable<string>("ReviewedSha", "").Persisted();
        var round = builder.WithVariable<int>("Round", 0).Persisted();
        var runKey = builder.WithVariable<string>("RunKey", "").Persisted();
        // Optional text that replaces the diff in the verifier's prompt (a split parent has no single diff).
        var diffNote = builder.WithVariable<string>("DiffNote", "").Persisted();
        // The person's answers to the clarifying questions (optional). With the issue body they
        // give the asked items (ASK-n) that are checked next to the criteria.
        var requestAnswers = builder.WithVariable<string>("RequestAnswers", "").Persisted();
        var countAsked = builder.WithVariable<int>("CountAsked", 0).Persisted();

        var criteriaFound = builder.WithVariable<bool>("CriteriaFound", false).Persisted();
        var criteriaDocJson = builder.WithVariable<string>("CriteriaDocJson", "{}").Persisted();
        var triageFound = builder.WithVariable<bool>("TriageFound", false).Persisted();
        var triageDocJson = builder.WithVariable<string>("TriageDocJson", "{}").Persisted();
        var findingsFound = builder.WithVariable<bool>("FindingsFound", false).Persisted();
        var findingsDocJson = builder.WithVariable<string>("FindingsDocJson", "{}").Persisted();
        var criteriaText = builder.WithVariable<string>("CriteriaText", "").Persisted();

        var verifyPlanJson = builder.WithVariable<string>("VerifyPlanJson", "").Persisted();
        var promptError = builder.WithVariable<string>("PromptError", "").Persisted();
        var runSuccess = builder.WithVariable<bool>("RunSuccess", false).Persisted();
        var runError = builder.WithVariable<string>("RunError", "").Persisted();
        var verifiedSha = builder.WithVariable<string>("VerifiedSha", "").Persisted();
        var runDecision = builder.WithVariable<string>("RunDecision", "").Persisted();
        var runCommentsJson = builder.WithVariable<string>("RunCommentsJson", "").Persisted();
        var exactCheckJson = builder.WithVariable<string>("ExactCheckJson", "").Persisted();
        var resultsJson = builder.WithVariable<string>("ResultsJson", "[]").Persisted();
        var llmResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        var decision = builder.WithVariable<string>("Decision", Error).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();
        var gapsJson = builder.WithVariable<string>("GapsJson", "[]").Persisted();
        // The gaps the last round was sent back to fix (port of Desktop #505).
        var previousGapsJson = builder.WithVariable<string>("PreviousGapsJson", "").Persisted();
        var unsure = builder.WithVariable<bool>("Unsure", false).Persisted();
        var commentBody = builder.WithVariable<string>("CommentBody", "").Persisted();
        var countCriteria = builder.WithVariable<int>("CountCriteria", 0).Persisted();
        var countMet = builder.WithVariable<int>("CountMet", 0).Persisted();
        var countUnmet = builder.WithVariable<int>("CountUnmet", 0).Persisted();
        var countUntested = builder.WithVariable<int>("CountUntested", 0).Persisted();
        var recordResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var recorded = builder.WithVariable<bool>("Recorded", false).Persisted();
        var reply = builder.WithVariable<string>("Reply", "").Persisted();
        var replyReceived = builder.WithVariable<bool>("ReplyReceived", false).Persisted();
        var replyTimedOut = builder.WithVariable<bool>("ReplyTimedOut", false).Persisted();

        IReadOnlyList<(string Id, string Text)> CheckList(Elsa.Expressions.Models.ExpressionExecutionContext ctx)
            => FinalAcceptance.CheckList(criteriaDocJson.Get(ctx), workItemJson.Get(ctx), requestAnswers.Get(ctx));

        // The strings to show exactly, read from the entries as the person wrote them.
        IReadOnlyList<ExactString> ExactList(Elsa.Expressions.Models.ExpressionExecutionContext ctx)
            => ExactStrings.FromCheckList(FinalAcceptance.CheckListAsWritten(criteriaDocJson.Get(ctx), workItemJson.Get(ctx), requestAnswers.Get(ctx)));

        // The verifier's results, with each entry whose exact string the runner did not show at
        // runtime made unmet (port of tamma-desktop #574, round 5).
        IReadOnlyList<CriterionResult> Verification(Elsa.Expressions.Models.ExpressionExecutionContext ctx)
            => ExactStrings.Apply(FinalAcceptance.ReadVerification(CheckList(ctx), runCommentsJson.Get(ctx)),
                ExactList(ctx), exactCheckJson.Get(ctx));

        string IssueId(Elsa.Expressions.Models.ExpressionExecutionContext ctx)
            => $"{repository.Get(ctx)}#{issueNumber.Get(ctx)}";

        var init = new SetVariable
        {
            Id = "InitFinalAcceptance",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                branchName.Set(ctx, ctx.GetInput<string>("branchName") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                prNumber.Set(ctx, ctx.GetInput<int>("prNumber"));
                prUrl.Set(ctx, ctx.GetInput<string>("prUrl") ?? "");
                authorModel.Set(ctx, ctx.GetInput<string>("authorModel") ?? "");
                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                testResults.Set(ctx, ctx.GetInput<string>("testResults") ?? "");
                canRevise.Set(ctx, ReadBool(ctx.GetInput<object>("canRevise")));
                reviewedSha.Set(ctx, ctx.GetInput<string>("reviewedSha") ?? "");
                round.Set(ctx, ctx.GetInput<int>("round"));
                diffNote.Set(ctx, ctx.GetInput<string>("diffNote") ?? "");
                requestAnswers.Set(ctx, ctx.GetInput<string>("requestAnswers") ?? "");
                previousGapsJson.Set(ctx, ctx.GetInput<string>("previousGapsJson") ?? "");
                runKey.Set(ctx, Guid.NewGuid().ToString("N"));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        FetchLatestAcceptedDocumentActivity Fetch(string id, string name, string type,
            Elsa.Workflows.Memory.Variable<bool> found, Elsa.Workflows.Memory.Variable<string> json)
        {
            var fetch = new FetchLatestAcceptedDocumentActivity
            {
                Id = id,
                Name = name,
                IssueId = new Input<string?>(ctx => IssueId(ctx)),
                DocumentTypeKey = new Input<string?>(_ => type),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Found = new Output<bool>(found),
                DocumentJson = new Output<string>(json),
            };
            fetch.SetDisplayText(name);
            return fetch;
        }
        var readCriteria = Fetch("ReadAcceptanceCriteria", "Read Accepted Acceptance Criteria", "acceptance-criteria", criteriaFound, criteriaDocJson);
        var readTriage = Fetch("ReadTriageDecision", "Read Accepted Triage Decision", "triage-decision", triageFound, triageDocJson);
        var readFindings = Fetch("ReadTriageFindings", "Read Accepted Findings", "findings", findingsFound, findingsDocJson);

        var hasCriteria = new FlowDecision(ctx =>
        {
            var criteria = criteriaFound.Get(ctx)
                ? FinalAcceptance.CheckList(criteriaDocJson.Get(ctx), workItemJson.Get(ctx), requestAnswers.Get(ctx))
                : Array.Empty<(string, string)>();
            criteriaText.Set(ctx, FinalAcceptance.FormatCriteria(criteria));
            countCriteria.Set(ctx, criteria.Count);
            countAsked.Set(ctx, FinalAcceptance.CountAsked(criteria));
            return criteria.Count > 0;
        })
        { Id = "HasAcceptanceCriteria", Name = "Has Acceptance Criteria?" };
        hasCriteria.SetDisplayText("Has Acceptance Criteria?");

        var emitMissing = Emit("EmitCriteriaMissing", "Emit ACCEPTANCE.CRITERIA.MISSING",
            _ => AcceptanceEvents.CriteriaMissing, _ => FinalAcceptance.NeedsHuman,
            _ => "triage wrote no accepted acceptance criteria", null,
            issueNumber, prNumber, repository, tenantId);

        var setMissing = new SetVariable
        {
            Id = "SetCriteriaMissing",
            Name = "Set Needs Human (no criteria)",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                var outcome = new AcceptanceOutcome(FinalAcceptance.NeedsHuman, Array.Empty<AcceptanceGap>(),
                    "Triage wrote no acceptance criteria for this issue, so Tamma cannot check the change against what was asked. "
                    + "A person needs to add acceptance criteria or accept the change.");
                detail.Set(ctx, outcome.Detail);
                gapsJson.Set(ctx, "[]");
                unsure.Set(ctx, false);
                commentBody.Set(ctx, FinalAcceptance.BuildComment(outcome, Array.Empty<CriterionResult>(), unsure: false));
                return (object)outcome.Decision;
            }),
        };
        setMissing.SetDisplayText("Set Needs Human (no criteria)");

        // The verifier is a read-only review run. A platform without one cannot check: a person does.
        var checkSupported = new CheckReadOnlyRunSupportedActivity
        {
            Id = "CheckVerifyRunSupported",
            Name = "Read-Only Run Supported?",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        checkSupported.SetDisplayText("Read-Only Run Supported?");

        var setUnsupported = new SetVariable
        {
            Id = "SetVerifyUnsupported",
            Name = "Set Needs Human (cannot verify here)",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                var outcome = new AcceptanceOutcome(FinalAcceptance.NeedsHuman, Array.Empty<AcceptanceGap>(),
                    "This platform's runner has no read-only mode, so Tamma could not check the change against the acceptance criteria. "
                    + "A person needs to check them.");
                detail.Set(ctx, outcome.Detail);
                gapsJson.Set(ctx, "[]");
                unsure.Set(ctx, false);
                commentBody.Set(ctx, FinalAcceptance.BuildComment(outcome, Array.Empty<CriterionResult>(), unsure: false));
                return (object)outcome.Decision;
            }),
        };
        setUnsupported.SetDisplayText("Set Needs Human (cannot verify here)");

        var resolveVerifyPrompt = new ResolveReviewPromptActivity
        {
            Id = "ResolveVerifyPrompt",
            Name = "Resolve Verify-Acceptance Prompt",
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            WorkItemJson = new Input<string?>(ctx => workItemJson.Get(ctx)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            PrUrl = new Input<string?>(ctx => prUrl.Get(ctx)),
            Conventions = new Input<string?>(ctx => conventions.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Role = new Input<string?>(_ => AgentRole.Tester.ToWire()),
            Action = new Input<string?>(_ => AgentAction.VerifyAcceptance.ToWire()),
            ExtraVariablesJson = new Input<string?>(ctx => JsonSerializer.Serialize(VerifyVariables(
                RequestText(workItemJson.Get(ctx), requestAnswers.Get(ctx)), criteriaText.Get(ctx), testResults.Get(ctx), diffNote.Get(ctx)))),
            ChooseReviewerModel = new Input<bool>(true),
            AuthorModel = new Input<string?>(ctx => string.IsNullOrWhiteSpace(authorModel.Get(ctx)) ? null : authorModel.Get(ctx)),
            ReviewPlanJson = new Output<string?>(verifyPlanJson),
            Error = new Output<string?>(promptError),
        };
        resolveVerifyPrompt.SetDisplayText("Resolve Verify-Acceptance Prompt");

        // A read-only review run: the runner checks out the branch and puts the diff in the prompt.
        var verifyRun = new WaitForAgentRunActivity
        {
            Id = "VerifyAcceptanceRun",
            Name = "Verify Acceptance (read-only run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            WorkflowRef = new Input<string?>(ctx => baseBranch.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => workItemJson.Get(ctx) ?? ""),
            Task = new Input<string>("review"),
            // The quoted strings the request asks the program to show: the runner proves each at runtime.
            PlanJson = new Input<string>(ctx => ExactStrings.PlanWith(verifyPlanJson.Get(ctx), ExactList(ctx))),
            SessionId = new Input<string>(ctx => SessionIdFor(issueNumber.Get(ctx), round.Get(ctx)) + "-" + runKey.Get(ctx)),
            AgentProvider = new Input<string>("claude-code"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(runSuccess),
            ErrorMessage = new Output<string?>(runError),
            CommitSha = new Output<string>(verifiedSha),
            ReviewDecision = new Output<string?>(runDecision),
            ReviewCommentsJson = new Output<string?>(runCommentsJson),
            ExactCheckJson = new Output<string?>(exactCheckJson),
        };
        verifyRun.SetDisplayText("Verify Acceptance (read-only run)");

        var verifyReadable = new FlowDecision(ctx => runSuccess.Get(ctx)
            && (runDecision.Get(ctx) is "approve" or "request_changes")
            && (runDecision.Get(ctx) == "approve" || !FinalAcceptance.AllMet(FinalAcceptance.ReadVerification(
                CheckList(ctx), runCommentsJson.Get(ctx))))
            && VerifiesReviewedHead(verifiedSha.Get(ctx), reviewedSha.Get(ctx)))
        { Id = "VerifyReadable", Name = "Verifier Gave A Result?" };
        verifyReadable.SetDisplayText("Verifier Gave A Result?");

        var setVerifyFailed = new SetVariable
        {
            Id = "SetVerifyFailed",
            Name = "Set Error (no verification)",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                var why = !string.IsNullOrWhiteSpace(promptError.Get(ctx)) ? promptError.Get(ctx)
                    : !string.IsNullOrWhiteSpace(runError.Get(ctx)) ? runError.Get(ctx)
                    : "the run did not verify the reviewed commit, timed out, could not be dispatched or gave no verdict";
                detail.Set(ctx, $"The acceptance verifier gave no usable result: {why}");
                return (object)Error;
            }),
        };
        setVerifyFailed.SetDisplayText("Set Error (no verification)");

        var emitVerifyFailed = Emit("EmitVerifyFailed", "Emit ACCEPTANCE.VERIFIED.FAILED",
            _ => AcceptanceEvents.VerifiedFailed, _ => Error, ctx => detail.Get(ctx), null,
            issueNumber, prNumber, repository, tenantId);

        var readVerification = new SetVariable
        {
            Id = "ReadVerification",
            Name = "Read Verification",
            Variable = resultsJson,
            Value = new Input<object?>(ctx =>
            {
                var results = Verification(ctx);
                countMet.Set(ctx, FinalAcceptance.Count(results, FinalAcceptance.Met));
                countUnmet.Set(ctx, FinalAcceptance.Count(results, FinalAcceptance.Unmet));
                countUntested.Set(ctx, FinalAcceptance.Count(results, FinalAcceptance.Untested));
                return (object)FinalAcceptance.SerializeResults(results);
            }),
        };
        readVerification.SetDisplayText("Read Verification");

        var emitVerified = Emit("EmitVerified", "Emit ACCEPTANCE.VERIFIED.SUCCESS",
            _ => AcceptanceEvents.VerifiedSuccess, ctx => countUnmet.Get(ctx) + countUntested.Get(ctx) == 0 ? "all_met" : "not_all_met",
            _ => null, ctx => CountsJson(countCriteria.Get(ctx), countAsked.Get(ctx), countMet.Get(ctx), countUnmet.Get(ctx), countUntested.Get(ctx)),
            issueNumber, prNumber, repository, tenantId);

        var poDecide = new DispatchWorkflow
        {
            Id = "ReviewAcceptance",
            Name = "Product Owner Decides",
            WorkflowDefinitionId = new("llm-call"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["role"] = AgentRole.ProductOwner.ToWire(),
                ["action"] = AgentAction.ReviewAcceptance.ToWire(),
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["variables"] = new Dictionary<string, object>
                {
                    ["request"] = RequestText(workItemJson.Get(ctx), requestAnswers.Get(ctx)),
                    ["triageContext"] = TriageContext(
                        triageFound.Get(ctx) ? triageDocJson.Get(ctx) : null,
                        findingsFound.Get(ctx) ? findingsDocJson.Get(ctx) : null),
                    ["acceptanceCriteria"] = criteriaText.Get(ctx) ?? "",
                    ["verification"] = resultsJson.Get(ctx) ?? "[]",
                },
            }),
            WaitForCompletion = new(true),
            Result = new(llmResult),
        };
        poDecide.SetDisplayText("Product Owner Decides");

        var decide = new SetVariable
        {
            Id = "DecideAcceptance",
            Name = "Decide (guard)",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                var criteria = CheckList(ctx);
                var results = Verification(ctx);
                var po = FinalAcceptance.ReadDecision(ReadLlmResponse(llmResult.Get(ctx)));
                var outcome = FinalAcceptance.Decide(results, po, canRevise.Get(ctx), criteria,
                    FinalAcceptance.ReadGapIds(previousGapsJson.Get(ctx)));
                var isUnsure = po?.Decision == FinalAcceptance.Unsure && FinalAcceptance.AllMet(results);
                unsure.Set(ctx, isUnsure);
                detail.Set(ctx, outcome.Detail);
                gapsJson.Set(ctx, FinalAcceptance.SerializeGaps(outcome.Gaps));
                commentBody.Set(ctx, FinalAcceptance.BuildComment(outcome, results, isUnsure));
                return (object)outcome.Decision;
            }),
        };
        decide.SetDisplayText("Decide (guard)");

        var emitDecided = Emit("EmitDecided", "Emit ACCEPTANCE.DECIDED.*",
            ctx => AcceptanceEvents.ForDecision(decision.Get(ctx)), ctx => decision.Get(ctx),
            ctx => detail.Get(ctx), ctx => CountsJson(countCriteria.Get(ctx), countAsked.Get(ctx), countMet.Get(ctx), countUnmet.Get(ctx), countUntested.Get(ctx)),
            issueNumber, prNumber, repository, tenantId);

        DispatchWorkflow Record(string id, string name)
        {
            var record = new DispatchWorkflow
            {
                Id = id,
                Name = name,
                WorkflowDefinitionId = new("update-issue-status"),
                Input = new(ctx => new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["issueNumber"] = issueNumber.Get(ctx),
                    ["message"] = commentBody.Get(ctx) ?? "",
                    ["addLabels"] = new[] { FinalAcceptance.LabelFor(decision.Get(ctx)) },
                    ["removeLabels"] = FinalAcceptance.LabelsToRemove(decision.Get(ctx)),
                    ["tenantId"] = tenantId.Get(ctx) ?? "",
                    ["prNumber"] = prNumber.Get(ctx),
                    ["prUrl"] = prUrl.Get(ctx) ?? "",
                }),
                WaitForCompletion = new(true),
                Result = new(recordResult),
            };
            record.SetDisplayText(name);
            return record;
        }
        var record = Record("RecordAcceptance", "Record On The Issue");

        FlowDecision RecordedOk(string id)
        {
            var ok = new FlowDecision(ctx =>
            {
                var good = ReadBool(recordResult.Get(ctx) is { } r && r.TryGetValue("success", out var s) ? s : null);
                recorded.Set(ctx, good);
                return good;
            })
            { Id = id, Name = "Recorded?" };
            ok.SetDisplayText("Recorded?");
            return ok;
        }
        var recordedOk = RecordedOk("RecordedOk");

        var emitRecorded = Emit("EmitRecorded", "Emit ACCEPTANCE.RECORDED.SUCCESS",
            _ => AcceptanceEvents.RecordedSuccess, ctx => decision.Get(ctx), _ => null, null,
            issueNumber, prNumber, repository, tenantId);

        var setRecordFailed = new SetVariable
        {
            Id = "SetRecordFailed",
            Name = "Set Error (not recorded)",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                var r = recordResult.Get(ctx);
                var why = r != null && r.TryGetValue("exitReason", out var x) ? x?.ToString() : null;
                detail.Set(ctx, $"The acceptance result could not be written on the issue{(string.IsNullOrWhiteSpace(why) ? "" : $": {why}")}. Nothing was delivered.");
                return (object)Error;
            }),
        };
        setRecordFailed.SetDisplayText("Set Error (not recorded)");

        var emitRecordFailed = Emit("EmitRecordFailed", "Emit ACCEPTANCE.RECORDED.FAILED",
            _ => AcceptanceEvents.RecordedFailed, _ => Error, ctx => detail.Get(ctx), null,
            issueNumber, prNumber, repository, tenantId);

        var isUnsure = new FlowDecision(ctx => unsure.Get(ctx))
        { Id = "IsUnsure", Name = "Unsure?" };
        isUnsure.SetDisplayText("Unsure?");

        var waitReply = new WaitForDocumentInputActivity
        {
            Id = "WaitForAuthorReply",
            Name = "Wait For The Issue Author's Reply",
            RequireAuthorAcceptance = new(true),
            TenantId = new(ctx => tenantId.Get(ctx)),
            TimeoutConfigKey = new("FinalAcceptance:ReplyTimeoutMinutes"),
            ReplyRepository = new(ctx => repository.Get(ctx)),
            ReplyIssueNumber = new(ctx => issueNumber.Get(ctx)),
            InputJson = new(reply),
            Received = new(replyReceived),
            TimedOut = new(replyTimedOut),
        };
        waitReply.SetDisplayText("Wait For The Issue Author's Reply");

        var replyAccepts = new FlowDecision(ctx => replyReceived.Get(ctx) && FinalAcceptance.IsAuthorAccept(reply.Get(ctx)))
        { Id = "ReplyAccepts", Name = "Reply Accepts?" };
        replyAccepts.SetDisplayText("Reply Accepts?");

        var setAuthorAccepted = new SetVariable
        {
            Id = "SetAuthorAccepted",
            Name = "Set Accepted (by the issue author)",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                detail.Set(ctx, "Accepted on the issue by its author after the product owner was unsure.");
                commentBody.Set(ctx, "## Tamma final acceptance: accepted\n\nAccepted by reply on this issue. Tamma takes the change on to delivery.\n");
                unsure.Set(ctx, false);
                return (object)FinalAcceptance.Accept;
            }),
        };
        setAuthorAccepted.SetDisplayText("Set Accepted (by the issue author)");

        var emitAuthorAccepted = Emit("EmitAuthorAccepted", "Emit ACCEPTANCE.DECIDED.ACCEPTED (by reply)",
            _ => AcceptanceEvents.DecidedAccepted, _ => FinalAcceptance.Accept, ctx => detail.Get(ctx), null,
            issueNumber, prNumber, repository, tenantId);

        var recordAuthor = Record("RecordAuthorAccepted", "Record Acceptance By Reply");
        var recordedAuthorOk = RecordedOk("RecordedAuthorOk");

        Sequence Outputs(string id, string name) => new()
        {
            Id = id,
            Name = name,
            Activities =
            {
                WithLabel(new SetOutput { Id = id + "Decision", OutputName = new("decision"), OutputValue = new(ctx => (object)decision.Get(ctx)) }, "Set Decision"),
                WithLabel(new SetOutput { Id = id + "Detail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
                WithLabel(new SetOutput { Id = id + "Gaps", OutputName = new("gapsJson"), OutputValue = new(ctx => (object)(gapsJson.Get(ctx) ?? "[]")) }, "Set Gaps"),
                WithLabel(new SetOutput { Id = id + "Criteria", OutputName = new("criteria"), OutputValue = new(ctx => (object)countCriteria.Get(ctx)) }, "Set Criteria Count"),
                WithLabel(new SetOutput { Id = id + "Met", OutputName = new("met"), OutputValue = new(ctx => (object)countMet.Get(ctx)) }, "Set Met"),
                WithLabel(new SetOutput { Id = id + "Unmet", OutputName = new("unmet"), OutputValue = new(ctx => (object)countUnmet.Get(ctx)) }, "Set Unmet"),
                WithLabel(new SetOutput { Id = id + "Untested", OutputName = new("untested"), OutputValue = new(ctx => (object)countUntested.Get(ctx)) }, "Set Untested"),
                WithLabel(new SetOutput { Id = id + "HeadSha", OutputName = new("headSha"), OutputValue = new(ctx => (object)(verifiedSha.Get(ctx) ?? "")) }, "Set Verified Commit"),
                WithLabel(new SetOutput { Id = id + "Recorded", OutputName = new("recorded"), OutputValue = new(ctx => (object)recorded.Get(ctx)) }, "Set Recorded"),
            },
        };
        var outputs = Outputs("FinalAcceptanceOutputs", "Set Outputs");

        var finish = new Finish { Id = "FinishFinalAcceptance", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "FinalAcceptanceFlowchart",
            Start = init,
            Activities =
            {
                init, readCriteria, readTriage, readFindings, hasCriteria, emitMissing, setMissing,
                checkSupported, setUnsupported,
                resolveVerifyPrompt, verifyRun, verifyReadable, setVerifyFailed, emitVerifyFailed,
                readVerification, emitVerified, poDecide, decide, emitDecided,
                record, recordedOk, emitRecorded, setRecordFailed, emitRecordFailed,
                isUnsure, waitReply, replyAccepts, setAuthorAccepted, emitAuthorAccepted,
                recordAuthor, recordedAuthorOk, outputs, finish,
            },
            Connections =
            {
                Connect(init, readCriteria),
                Connect(readCriteria, readTriage),
                Connect(readTriage, readFindings),
                Connect(readFindings, hasCriteria),

                // Never invent criteria: none → a person adds them.
                ConnectOutcome(hasCriteria, "False", emitMissing),
                Connect(emitMissing, setMissing),
                Connect(setMissing, record),

                ConnectOutcome(hasCriteria, "True", checkSupported),
                ConnectOutcome(checkSupported, "Supported", resolveVerifyPrompt),
                ConnectOutcome(checkSupported, "Unsupported", setUnsupported),
                Connect(setUnsupported, record),
                ConnectOutcome(resolveVerifyPrompt, "Resolved", verifyRun),
                ConnectOutcome(resolveVerifyPrompt, "Failed", setVerifyFailed),
                ConnectOutcome(verifyRun, "Received", verifyReadable),
                ConnectOutcome(verifyRun, "Timeout", setVerifyFailed),
                ConnectOutcome(verifyRun, "Failed", setVerifyFailed),
                ConnectOutcome(verifyReadable, "False", setVerifyFailed),
                Connect(setVerifyFailed, emitVerifyFailed),
                Connect(emitVerifyFailed, outputs),

                ConnectOutcome(verifyReadable, "True", readVerification),
                Connect(readVerification, emitVerified),
                Connect(emitVerified, poDecide),
                Connect(poDecide, decide),
                Connect(decide, emitDecided),
                Connect(emitDecided, record),

                // Fail closed: a result that is not on the tracker is not delivered.
                Connect(record, recordedOk),
                ConnectOutcome(recordedOk, "False", setRecordFailed),
                Connect(setRecordFailed, emitRecordFailed),
                Connect(emitRecordFailed, outputs),
                ConnectOutcome(recordedOk, "True", emitRecorded),
                Connect(emitRecorded, isUnsure),
                ConnectOutcome(isUnsure, "False", outputs),

                // Unsure: the issue author may accept by replying on the issue.
                ConnectOutcome(isUnsure, "True", waitReply),
                ConnectOutcome(waitReply, "Timeout", outputs),
                ConnectOutcome(waitReply, "Received", replyAccepts),
                ConnectOutcome(replyAccepts, "False", outputs),
                ConnectOutcome(replyAccepts, "True", setAuthorAccepted),
                Connect(setAuthorAccepted, emitAuthorAccepted),
                Connect(emitAuthorAccepted, recordAuthor),
                Connect(recordAuthor, recordedAuthorOk),
                ConnectOutcome(recordedAuthorOk, "True", outputs),
                ConnectOutcome(recordedAuthorOk, "False", setRecordFailed),

                Connect(outputs, finish),
            },
        };
        // Mutually exclusive branches meet here (FlowJoins).
        FlowJoins.WaitAny(flowchart, record, setVerifyFailed, setRecordFailed, outputs);
        builder.Root = flowchart;
    }

    /// <summary>
    /// The verifier prompt's extra variables. A non-empty <paramref name="diffNote"/> replaces
    /// the diff placeholder (used for a split parent, whose children are already merged). Pure.
    /// </summary>
    public static Dictionary<string, string> VerifyVariables(string? request, string? criteria, string? testResults, string? diffNote)
    {
        var variables = new Dictionary<string, string>
        {
            ["request"] = request ?? "",
            ["acceptanceCriteria"] = criteria ?? "",
            ["testResults"] = string.IsNullOrWhiteSpace(testResults) ? "No test results were reported." : testResults,
        };
        if (!string.IsNullOrWhiteSpace(diffNote)) variables["diff"] = diffNote;
        return variables;
    }

    /// <summary>The verifier run's session id: one per issue and acceptance round.</summary>
    internal static bool VerifiesReviewedHead(string? verified, string? reviewed)
        => !string.IsNullOrWhiteSpace(verified)
           && (string.IsNullOrWhiteSpace(reviewed) || Tamma.Core.CodeReview.JudgedHead.Same(verified, reviewed));

    public static string SessionIdFor(int issueNumber, int round)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"adl-{issueNumber}-acceptance-{round}");

    /// <summary>Triage context for the product owner: the triage decision and findings, as stored. Pure.</summary>
    public static string TriageContext(string? triageDecisionJson, string? findingsJson)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(triageDecisionJson) && triageDecisionJson != "{}")
            parts.Add("Triage decision:\n" + Cap(triageDecisionJson, 8_000));
        if (!string.IsNullOrWhiteSpace(findingsJson) && findingsJson != "{}")
            parts.Add("Findings:\n" + Cap(findingsJson, 8_000));
        return parts.Count == 0 ? "No triage context was recorded." : string.Join("\n\n", parts);
    }

    /// <summary>The llm-call child's response text, or null when it did not succeed. Pure.</summary>
    public static string? ReadLlmResponse(IDictionary<string, object>? result)
    {
        if (result is null) return null;
        if (!(result.TryGetValue("success", out var s) && ReadBool(s))) return null;
        return result.TryGetValue("llmResponse", out var r) && r is not null
            ? r is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() : r.ToString()
            : null;
    }

    public static bool ReadBool(object? value) => value switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.String } e => bool.TryParse(e.GetString(), out var p) && p,
        string str => bool.TryParse(str, out var p) && p,
        _ => false,
    };

    /// <summary>Counts only: the person's words stay out of the event payload.</summary>
    private static string CountsJson(int criteria, int asked, int met, int unmet, int untested)
        => $"{{\"criteria\":{criteria},\"asked\":{asked},\"met\":{met},\"unmet\":{unmet},\"untested\":{untested}}}";

    /// <summary>
    /// What the verifier and the product owner read as the request: the work item as filed,
    /// then the person's answers to the clarifying questions, when there are any. Pure.
    /// </summary>
    public static string RequestText(string? workItemJson, string? answers)
        => string.IsNullOrWhiteSpace(answers)
            ? workItemJson ?? ""
            : $"{workItemJson}\n\nThe person's answers to Tamma's clarifying questions:\n\n{answers.Trim()}";

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max] + "\n[truncated]";

    private static EmitReviewGateEventActivity Emit(
        string id, string name,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> type,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?> outcome,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?> detail,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?>? dataJson,
        Elsa.Workflows.Memory.Variable<int> issueNumber, Elsa.Workflows.Memory.Variable<int> prNumber,
        Elsa.Workflows.Memory.Variable<string> repository, Elsa.Workflows.Memory.Variable<string> tenantId)
    {
        var emit = new EmitReviewGateEventActivity
        {
            Id = id,
            Name = name,
            EventType = new Input<string>(ctx => type(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Input<string?>(ctx => outcome(ctx)),
            Detail = new Input<string?>(ctx => detail(ctx)),
            DataJson = new Input<string?>(ctx => dataJson?.Invoke(ctx)),
        };
        emit.SetDisplayText(name);
        return emit;
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
