using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using System.Text.Json;
using Tamma.Activities.Mentorship;
using Tamma.Api.Services.Agents;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Main Mentorship Workflow (Story 7-1A) — Code-First Flowchart
///
/// This is the top-level ELSA workflow that orchestrates the entire mentorship
/// session lifecycle across all 28 MentorshipState values. It uses a Flowchart
/// root activity with outcome-based routing between FlowNode activities.
///
/// Key paths:
///   Happy path:   INIT -> VALIDATE -> ASSESS -> PLAN -> IMPLEMENT -> MONITOR ->
///                 QUALITY -> REVIEW -> MERGE -> REPORT -> PROFILE -> COMPLETED
///   Bug fast path: INIT -> VALIDATE -> [BugIssue] -> Debugging sub-workflow -> QUALITY
///   Assessment loop: ASSESS -> CLARIFY -> ASSESS (max 3)
///   Planning loop:   PLAN -> REVIEW -> ADJUST -> PLAN (max 2)
///   Blocker escalation: DIAGNOSE -> HINT -> GUIDANCE -> ASSISTANCE -> ESCALATE
///   Quality retry: QUALITY -> AUTO_FIX -> QUALITY (max 3)
///   Review iteration: REVIEW -> GUIDE -> RE_REQUEST -> REVIEW (max 5)
///
/// Sub-workflow invocations (DispatchWorkflow):
///   - LlmCallWorkflow (7-1B)
///   - ContextGatheringWorkflow (7-1F)
///   - TestingWorkflow (7-1C)
///   - CodeReviewWorkflow (7-1D)
///   - AssessmentWorkflow (7-1E)
///   - BlockerDiagnosisWorkflow (7-1G)
///   - TddWorkflow (7-1H)
///   - DebuggingWorkflow (7-1I)
/// </summary>
public class MentorshipWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Main Mentorship Workflow";
        builder.DefinitionId = "mentorship";
        builder.Description = "Orchestrates the complete mentorship session lifecycle with 28 states, " +
                              "outcome-based routing, guard conditions, and sub-workflow invocations.";
        builder.Version = WorkflowVersions.ComputedVersion;

        // =====================================================================
        // Workflow Variables
        // =====================================================================
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var sessionId = builder.WithVariable<Guid>("SessionId", default(Guid)).Persisted();
        var storyId = builder.WithVariable<string>("StoryId", "").Persisted();
        var juniorId = builder.WithVariable<string>("JuniorId", "").Persisted();
        // Where the story is implemented: its repository, and the feature/<story> branch every
        // mentorship step already reads.
        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var storyTaskJson = builder.WithVariable<string>("StoryTaskJson", "").Persisted();
        var skillLevel = builder.WithVariable<int>("SkillLevel", 3).Persisted();
        var assessmentAttempt = builder.WithVariable<int>("AssessmentAttempt", 0).Persisted();
        var planIteration = builder.WithVariable<int>("PlanIteration", 0).Persisted();
        var qualityRetryCount = builder.WithVariable<int>("QualityRetryCount", 0).Persisted();
        var reviewIteration = builder.WithVariable<int>("ReviewIteration", 0).Persisted();
        var blockerEscalationLevel = builder.WithVariable<int>("BlockerEscalationLevel", 0).Persisted();
        var maxBasicRetries = builder.WithVariable<int>("MaxBasicRetries", 2).Persisted();
        var maxDebugRetries = builder.WithVariable<int>("MaxDebugRetries", 3).Persisted();

        // DispatchWorkflow result capture for AssessmentWorkflow
        var assessmentDispatchResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // Child results the routing nodes decide from (no random routing).
        var planResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var tddResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var testingResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var codeReviewResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var mergeSha = builder.WithVariable<string>("MergeSha", "").Persisted();
        // Blocker help given so far. Never reset, so the hint → guidance → assistance →
        // senior ladder always ends.
        var blockerInterventions = builder.WithVariable<int>("BlockerInterventions", 0).Persisted();

        // =====================================================================
        // 1. INITIALIZATION ACTIVITIES
        // =====================================================================

        // Read configurable retry limits from workflow inputs
        var initRetryLimits = new SetVariable
        {
            Id = "InitRetryLimits",
            Name = "Init Retry Limits",
            Variable = maxBasicRetries,
            Value = new Input<object?>(ctx =>
            {
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                // The session identity every node reads (it was never bound before, so no
                // node could run with a real session).
                var sid = ctx.GetInput<object>("sessionId")?.ToString();
                sessionId.Set(ctx, Guid.TryParse(sid, out var parsedSession) ? parsedSession : Guid.Empty);
                storyId.Set(ctx, ctx.GetInput<string>("storyId") ?? "");
                juniorId.Set(ctx, ctx.GetInput<string>("juniorId") ?? "");
                var inputBase = ctx.GetInput<string>("baseBranch");
                if (!string.IsNullOrWhiteSpace(inputBase)) baseBranch.Set(ctx, inputBase);
                var inputBasic = ctx.GetInput<int?>("maxBasicRetries");
                if (inputBasic.HasValue) maxBasicRetries.Set(ctx, inputBasic.Value);
                var inputDebug = ctx.GetInput<int?>("maxDebugRetries");
                if (inputDebug.HasValue) maxDebugRetries.Set(ctx, inputDebug.Value);
                return (object)maxBasicRetries.Get(ctx);
            })
        };
        initRetryLimits.SetDisplayText("Init Retry Limits");

        var initStoryProcessing = new InitStoryProcessingActivity
        {
            Id = "InitStoryProcessing",
            Name = "Initialize Story Processing",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
            JuniorId = new(ctx => juniorId.Get(ctx) ?? ""),
        };
        initStoryProcessing.SetDisplayText("Initialize Story Processing");

        var validateStory = new ValidateStoryActivity
        {
            Id = "ValidateStory",
            Name = "Validate Story",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
            Repository = new Output<string>(repository),
            TaskJson = new Output<string>(storyTaskJson),
        };
        validateStory.SetDisplayText("Validate Story");

        // =====================================================================
        // 2. ASSESSMENT ACTIVITIES
        // =====================================================================

        var assessJunior = new AssessJuniorFlowActivity
        {
            Id = "AssessJuniorCapability",
            Name = "Assess Junior Capability",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
            JuniorId = new(ctx => juniorId.Get(ctx) ?? ""),
            AssessmentResult = new(ctx => assessmentDispatchResult.Get(ctx)),
        };
        assessJunior.SetDisplayText("Assess Junior Capability");

        var clarifyRequirements = new ClarifyRequirementsActivity
        {
            Id = "ClarifyRequirements",
            Name = "Clarify Requirements",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        clarifyRequirements.SetDisplayText("Clarify Requirements");

        var reExplainStory = new ReExplainStoryActivity
        {
            Id = "ReExplainStory",
            Name = "Re-Explain Story",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        reExplainStory.SetDisplayText("Re-Explain Story");

        // =====================================================================
        // 3. PLANNING ACTIVITIES
        // =====================================================================

        var planDecomposition = new PlanDecompositionActivity
        {
            Id = "PlanDecomposition",
            Name = "Plan Decomposition",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
        };
        planDecomposition.SetDisplayText("Plan Decomposition");

        var reviewPlan = new ReviewPlanActivity
        {
            Id = "ReviewPlan",
            Name = "Review Plan",
            SessionId = new(ctx => sessionId.Get(ctx)),
            Iteration = new(ctx => planIteration.Get(ctx)),
            PlanStatus = new(ctx => MentorshipRouting.ReadStatus(planResult.Get(ctx))),
        };
        reviewPlan.SetDisplayText("Review Plan");

        var adjustPlan = new AdjustPlanActivity
        {
            Id = "AdjustPlan",
            Name = "Adjust Plan",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        adjustPlan.SetDisplayText("Adjust Plan");

        // =====================================================================
        // 4. IMPLEMENTATION ACTIVITIES
        // =====================================================================

        var startImplementation = new StartImplementationActivity
        {
            Id = "StartImplementation",
            Name = "Start Implementation",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
        };
        startImplementation.SetDisplayText("Start Implementation");

        var monitorProgress = new MonitorProgressFlowActivity
        {
            Id = "MonitorProgress",
            Name = "Monitor Progress",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
            JuniorId = new(ctx => juniorId.Get(ctx) ?? ""),
            TddResult = new(ctx => tddResult.Get(ctx)),
        };
        monitorProgress.SetDisplayText("Monitor Progress");
        // =====================================================================
        // 5. BLOCKER ACTIVITIES
        // =====================================================================

        var diagnoseBlocker = new DiagnoseBlockerFlowActivity
        {
            Id = "DiagnoseBlocker",
            Name = "Diagnose Blocker",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
            JuniorId = new(ctx => juniorId.Get(ctx) ?? ""),
            PriorInterventions = new(ctx => blockerInterventions.Get(ctx)),
            Interventions = new(blockerInterventions),
        };
        diagnoseBlocker.SetDisplayText("Diagnose Blocker");

        var provideHint = new ProvideHintFlowActivity
        {
            Id = "ProvideHint",
            Name = "Provide Hint (Socratic)",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        provideHint.SetDisplayText("Provide Hint (Socratic)");

        var provideGuidance = new ProvideGuidanceFlowActivity
        {
            Id = "ProvideGuidance",
            Name = "Provide Direct Guidance",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        provideGuidance.SetDisplayText("Provide Direct Guidance");

        var provideAssistance = new ProvideAssistanceFlowActivity
        {
            Id = "ProvideAssistance",
            Name = "Provide Code Assistance",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        provideAssistance.SetDisplayText("Provide Code Assistance");

        var escalateToSenior = new EscalateToSeniorActivity
        {
            Id = "EscalateToSenior",
            Name = "Escalate to Senior Developer",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        escalateToSenior.SetDisplayText("Escalate to Senior Developer");

        // =====================================================================
        // 6. QUALITY ACTIVITIES
        // =====================================================================

        var qualityGateCheck = new QualityGateFlowActivity
        {
            Id = "QualityGateCheck",
            Name = "Quality Gate Check",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
            TestingResult = new(ctx => testingResult.Get(ctx)),
        };
        qualityGateCheck.SetDisplayText("Quality Gate Check");

        var autoFixIssues = new AutoFixIssuesActivity
        {
            Id = "AutoFixIssues",
            Name = "Auto-Fix Quality Issues",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        autoFixIssues.SetDisplayText("Auto-Fix Quality Issues");

        var manualFixRequired = new ManualFixRequiredActivity
        {
            Id = "ManualFixRequired",
            Name = "Manual Fix Required",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        manualFixRequired.SetDisplayText("Manual Fix Required");

        // =====================================================================
        // 7. REVIEW ACTIVITIES
        // =====================================================================

        var prepareCodeReview = new PrepareCodeReviewFlowActivity
        {
            Id = "PrepareCodeReview",
            Name = "Prepare Code Review",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        prepareCodeReview.SetDisplayText("Prepare Code Review");

        var monitorReview = new MonitorReviewFlowActivity
        {
            Id = "MonitorReview",
            Name = "Monitor Review Status",
            SessionId = new(ctx => sessionId.Get(ctx)),
            ReviewResult = new(ctx => codeReviewResult.Get(ctx)),
            MergeSha = new(mergeSha),
        };
        monitorReview.SetDisplayText("Monitor Review Status");

        var guideFixes = new GuideFixesFlowActivity
        {
            Id = "GuideFixes",
            Name = "Guide Review Fixes",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        guideFixes.SetDisplayText("Guide Review Fixes");

        var reRequestReview = new ReRequestReviewActivity
        {
            Id = "ReRequestReview",
            Name = "Re-Request Review",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        reRequestReview.SetDisplayText("Re-Request Review");

        // =====================================================================
        // 8. COMPLETION ACTIVITIES
        // =====================================================================

        var mergeAndComplete = new MergeAndCompleteFlowActivity
        {
            Id = "MergeAndComplete",
            Name = "Merge and Complete",
            SessionId = new(ctx => sessionId.Get(ctx)),
            MergeSha = new(ctx => mergeSha.Get(ctx)),
        };
        mergeAndComplete.SetDisplayText("Merge and Complete");

        var generateReport = new GenerateReportFlowActivity
        {
            Id = "GenerateReport",
            Name = "Generate Session Report",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        generateReport.SetDisplayText("Generate Session Report");

        var updateSkillProfile = new UpdateSkillProfileFlowActivity
        {
            Id = "UpdateSkillProfile",
            Name = "Update Skill Profile",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        updateSkillProfile.SetDisplayText("Update Skill Profile");

        var completed = new CompletedActivity
        {
            Id = "Completed",
            Name = "Session Completed",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        completed.SetDisplayText("Session Completed");

        // =====================================================================
        // 9. EXCEPTION STATE ACTIVITIES
        // =====================================================================

        var paused = new PauseSessionActivity
        {
            Id = "Paused",
            Name = "Session Paused",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        paused.SetDisplayText("Session Paused");

        var cancelled = new CancelSessionActivity
        {
            Id = "Cancelled",
            Name = "Session Cancelled",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        cancelled.SetDisplayText("Session Cancelled");

        var failed = new FailSessionActivity
        {
            Id = "Failed",
            Name = "Session Failed",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        failed.SetDisplayText("Session Failed");

        var timeout = new TimeoutSessionActivity
        {
            Id = "Timeout",
            Name = "Session Timed Out",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        timeout.SetDisplayText("Session Timed Out");

        // Session checks after long-running children: a session cancelled through the API
        // (or timed out) while the child ran stops here instead of carrying on.
        var checkAfterTdd = new CheckMentorshipSessionActivity
        {
            Id = "CheckSessionAfterTdd",
            Name = "Session Still Active? (after TDD)",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        checkAfterTdd.SetDisplayText("Session Still Active? (after TDD)");

        var checkAfterReview = new CheckMentorshipSessionActivity
        {
            Id = "CheckSessionAfterReview",
            Name = "Session Still Active? (after review)",
            SessionId = new(ctx => sessionId.Get(ctx)),
        };
        checkAfterReview.SetDisplayText("Session Still Active? (after review)");

        // =====================================================================
        // 10. SUB-WORKFLOW INVOCATIONS (DispatchWorkflow)
        // =====================================================================

        // Plan generation through the document lifecycle: the plan is produced, reviewed
        // by the panel, and then decided by the acceptance request (the orchestrator, or
        // the person it assigns). The mentorship flow never approves a plan itself; it
        // routes on that answer (ReviewPlan reads the lifecycle `status`).
        var llmCallWorkflow = new DispatchWorkflow
        {
            Id = "DispatchPlanGeneration",
            Name = "Generate Plan For Decision",
            WorkflowDefinitionId = new("plan-generation"),
            Input = new(context => new Dictionary<string, object>
            {
                ["issueId"] = $"mentorship:{storyId.Get(context)}",
                ["documentRepository"] = StoryRepository(repository.Get(context)),
                ["workItemJson"] = storyId.Get(context) ?? "",
                ["revisionNumber"] = planIteration.Get(context),
                ["tenantId"] = tenantId.Get(context),
            }),
            WaitForCompletion = new(true),
            Result = new(planResult),
        };
        llmCallWorkflow.SetDisplayText("Generate Plan For Decision");

        // 7-1F: Context Gathering Workflow — used during init
        var contextGatheringWorkflow = new DispatchWorkflow
        {
            Id = "DispatchContextGathering",
            Name = "Dispatch Context Gathering (7-1F)",
            WorkflowDefinitionId = new("context-gathering"),
            Input = new(context => new Dictionary<string, object>
            {
                ["SessionId"] = sessionId.Get(context),
                ["StoryId"] = storyId.Get(context) ?? "",
                ["Purpose"] = "Assessment",
                ["MaxContextSize"] = 50000,
                ["tenantId"] = tenantId.Get(context),
            }),
            WaitForCompletion = new(true)
        };
        contextGatheringWorkflow.SetDisplayText("Dispatch Context Gathering (7-1F)");

        // 7-1C: Testing Workflow — used during quality gate
        var testingWorkflow = new DispatchWorkflow
        {
            Id = "DispatchTesting",
            Name = "Dispatch Testing (7-1C)",
            WorkflowDefinitionId = new("testing-pipeline"),
            Input = new(context => new Dictionary<string, object>
            {
                ["SessionId"] = sessionId.Get(context),
                ["Repository"] = StoryRepository(repository.Get(context)),
                ["Branch"] = StoryBranch(storyId.Get(context)),
                ["tenantId"] = tenantId.Get(context) ?? "",
                ["SkillLevel"] = skillLevel.Get(context)
            }),
            WaitForCompletion = new(true),
            Result = new(testingResult),
        };
        testingWorkflow.SetDisplayText("Dispatch Testing (7-1C)");

        // The bug fast path tests and gates on its own. Sharing DispatchTesting gave the
        // quality / blocker loop a second entry, which Elsa rejects at run time ("Invalid
        // backward connection") the first time the loop is taken.
        var testingAfterDebug = new DispatchWorkflow
        {
            Id = "DispatchTestingAfterDebug",
            Name = "Test The Bug Fix",
            WorkflowDefinitionId = new("testing-pipeline"),
            Input = new(context => new Dictionary<string, object>
            {
                ["SessionId"] = sessionId.Get(context),
                ["SkillLevel"] = skillLevel.Get(context)
            }),
            WaitForCompletion = new(true),
            Result = new(testingResult),
        };
        testingAfterDebug.SetDisplayText("Test The Bug Fix");

        var qualityAfterDebug = new QualityGateFlowActivity
        {
            Id = "QualityGateAfterDebug",
            Name = "Quality Gate (bug fix)",
            SessionId = new(ctx => sessionId.Get(ctx)),
            StoryId = new(ctx => storyId.Get(ctx) ?? ""),
            TestingResult = new(ctx => testingResult.Get(ctx)),
        };
        qualityAfterDebug.SetDisplayText("Quality Gate (bug fix)");

        // 7-1D: Code Review Workflow — used during review phase
        var codeReviewWorkflow = new DispatchWorkflow
        {
            Id = "DispatchCodeReview",
            Name = "Dispatch Code Review (7-1D)",
            WorkflowDefinitionId = new("code-review"),
            Input = new(context => new Dictionary<string, object>
            {
                ["SessionId"] = sessionId.Get(context).ToString(),
                ["StoryId"] = storyId.Get(context) ?? "",
                ["JuniorId"] = juniorId.Get(context) ?? "",
                ["RepositoryUrl"] = StoryRepository(repository.Get(context)),
                ["BranchName"] = StoryBranch(storyId.Get(context)),
                ["BaseBranch"] = baseBranch.Get(context) ?? "main",
                ["SkillLevel"] = skillLevel.Get(context),
                ["tenantId"] = tenantId.Get(context),
            }),
            WaitForCompletion = new(true),
            Result = new(codeReviewResult),
        };
        codeReviewWorkflow.SetDisplayText("Dispatch Code Review (7-1D)");

        // 7-1E: Assessment Workflow — used during assessment phase
        var assessmentWorkflow = new DispatchWorkflow
        {
            Id = "DispatchAssessment",
            Name = "Dispatch Assessment (7-1E)",
            WorkflowDefinitionId = new("assessment"),
            Input = new(context => new Dictionary<string, object>
            {
                ["sessionId"] = sessionId.Get(context),
                ["storyId"] = storyId.Get(context) ?? "",
                ["juniorId"] = juniorId.Get(context) ?? "",
                ["skillLevel"] = skillLevel.Get(context)
            }),
            WaitForCompletion = new(true),
            Result = new(assessmentDispatchResult)
        };
        assessmentWorkflow.SetDisplayText("Dispatch Assessment (7-1E)");

        // Extract skill level from AssessmentWorkflow output after it completes.
        // The AssessmentWorkflow outputs "assessmentResult" (JSON) containing Confidence (0.0-1.0).
        // Map confidence to skill level 1-5:
        //   >= 0.8 -> 5 (Expert)
        //   >= 0.6 -> 4 (Proficient)
        //   >= 0.4 -> 3 (Intermediate)
        //   >= 0.2 -> 2 (Beginner)
        //   <  0.2 -> 1 (Novice)
        var extractSkillLevel = new SetVariable<int>(
            skillLevel,
            context =>
            {
                var result = assessmentDispatchResult.Get(context);
                if (result == null)
                    return skillLevel.Get(context); // keep current value

                if (result.TryGetValue("assessmentResult", out var assessmentJson) &&
                    assessmentJson is string json && !string.IsNullOrEmpty(json))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("Confidence", out var confProp) ||
                            doc.RootElement.TryGetProperty("confidence", out confProp))
                        {
                            var confidence = confProp.GetDecimal();
                            if (confidence >= 0.8m) return 5;
                            if (confidence >= 0.6m) return 4;
                            if (confidence >= 0.4m) return 3;
                            if (confidence >= 0.2m) return 2;
                            return 1;
                        }
                    }
                    catch
                    {
                        // JSON parse failure - keep current skill level
                    }
                }

                return skillLevel.Get(context);
            })
        {
            Id = "ExtractSkillLevel",
            Name = "Extract Skill Level from Assessment"
        };
        extractSkillLevel.SetDisplayText("Extract Skill Level from Assessment");

        // Story 12-5c: Adjust skill level based on assessment retry outcomes.
        // extractSkillLevel handles the initial confidence-to-skill mapping from
        // the Assessment sub-workflow. The nodes below handle subsequent retry
        // iterations where assessJunior emits Correct/Partial/Incorrect outcomes:
        //   Correct   -> increment skillLevel (capped at 5)
        //   Partial   -> no change
        //   Incorrect -> decrement skillLevel (floored at 1)
        var adjustSkillOnCorrect = new SetVariable<int>(
            skillLevel,
            context => Math.Min(5, skillLevel.Get(context) + 1))
        {
            Id = "AdjustSkillOnCorrect",
            Name = "Skill +1 (Correct)"
        };
        adjustSkillOnCorrect.SetDisplayText("Skill +1 (Correct)");

        var adjustSkillOnPartial = new SetVariable<int>(
            skillLevel,
            context => skillLevel.Get(context)) // no change
        {
            Id = "AdjustSkillOnPartial",
            Name = "Skill Unchanged (Partial)"
        };
        adjustSkillOnPartial.SetDisplayText("Skill Unchanged (Partial)");

        var adjustSkillOnIncorrect = new SetVariable<int>(
            skillLevel,
            context => Math.Max(1, skillLevel.Get(context) - 1))
        {
            Id = "AdjustSkillOnIncorrect",
            Name = "Skill -1 (Incorrect)"
        };
        adjustSkillOnIncorrect.SetDisplayText("Skill -1 (Incorrect)");

        // 7-1G: Blocker Diagnosis Workflow — used during blocker diagnosis
        var blockerDiagnosisWorkflow = new DispatchWorkflow
        {
            Id = "DispatchBlockerDiagnosis",
            Name = "Dispatch Blocker Diagnosis (7-1G)",
            WorkflowDefinitionId = new("blocker-diagnosis"),
            Input = new(context => new Dictionary<string, object>
            {
                ["sessionId"] = sessionId.Get(context),
                ["storyId"] = storyId.Get(context) ?? "",
                ["juniorId"] = juniorId.Get(context) ?? "",
                ["skillLevel"] = skillLevel.Get(context),
                ["repository"] = StoryRepository(repository.Get(context)),
                ["branchName"] = StoryBranch(storyId.Get(context)),
                ["tenantId"] = tenantId.Get(context) ?? "",
            }),
            WaitForCompletion = new(true)
        };
        blockerDiagnosisWorkflow.SetDisplayText("Dispatch Blocker Diagnosis (7-1G)");

        // The agent run commits to the story's branch, so it must exist; an existing one is reused.
        // When it cannot be made, the TDD cycle reports that it cannot read the branch.
        Tamma.Activities.ADL.CreateBranchActivity EnsureBranch(string id)
        {
            var node = new Tamma.Activities.ADL.CreateBranchActivity
            {
                Id = id,
                Name = "Make Sure The Story Branch Exists",
                Repository = new(ctx => StoryRepository(repository.Get(ctx))),
                IssueNumber = new(0),
                IssueTitle = new(""),
                ExactName = new(ctx => (string?)StoryBranch(storyId.Get(ctx))),
                BaseBranch = new(ctx => baseBranch.Get(ctx) ?? "main"),
                ConflictStrategy = new("reuse"),
                TenantId = new(ctx => tenantId.Get(ctx)),
            };
            node.SetDisplayText("Make Sure The Story Branch Exists");
            return node;
        }
        var ensureStoryBranch = EnsureBranch("EnsureStoryBranch");
        // The bug path does not pass the implementation step, so it makes sure of the branch itself.
        var ensureBugBranch = EnsureBranch("EnsureBugBranch");

        // 7-1H: TDD Workflow — used during implementation (invoked from START_IMPLEMENTATION)
        var tddWorkflow = new DispatchWorkflow
        {
            Id = "DispatchTdd",
            Name = "Dispatch TDD (7-1H)",
            WorkflowDefinitionId = new("tdd-cycle"),
            Input = new(context => new Dictionary<string, object>
            {
                ["sessionId"] = sessionId.Get(context),
                ["storyId"] = storyId.Get(context) ?? "",
                ["taskDescription"] = storyTaskJson.Get(context) ?? "",
                ["repositoryUrl"] = StoryRepository(repository.Get(context)),
                ["branchName"] = StoryBranch(storyId.Get(context)),
                ["tenantId"] = tenantId.Get(context) ?? "",
                ["skillLevel"] = skillLevel.Get(context)
            }),
            WaitForCompletion = new(true),
            Result = new(tddResult),
        };
        tddWorkflow.SetDisplayText("Dispatch TDD (7-1H)");

        // 7-1I: Debugging Workflow — used for bug fast path
        var debuggingWorkflow = new DispatchWorkflow
        {
            Id = "DispatchDebugging",
            Name = "Dispatch Debugging (7-1I)",
            WorkflowDefinitionId = new("debugging"),
            Input = new(context => new Dictionary<string, object>
            {
                ["sessionId"] = sessionId.Get(context),
                ["storyId"] = storyId.Get(context) ?? "",
                ["debugContextMode"] = "BugInvestigation",
                ["issueDescription"] = storyTaskJson.Get(context) ?? "",
                ["repositoryUrl"] = StoryRepository(repository.Get(context)),
                ["branchName"] = StoryBranch(storyId.Get(context)),
                ["tenantId"] = tenantId.Get(context) ?? "",
                ["skillLevel"] = skillLevel.Get(context)
            }),
            WaitForCompletion = new(true)
        };
        debuggingWorkflow.SetDisplayText("Dispatch Debugging (7-1I)");

        // =====================================================================
        // 11. GUARD CONDITION ACTIVITIES (FlowDecision)
        // =====================================================================

        // Guard: Max assessment retries not exceeded (default 3, configurable)
        var guardAssessmentRetries = new FlowDecision(
            context => assessmentAttempt.Get(context) < maxDebugRetries.Get(context))
        {
            Id = "GuardAssessmentRetries",
            Name = "Assessment Retries < Max?"
        };
        guardAssessmentRetries.SetDisplayText("Assessment Retries < Max?");

        // Guard: Max plan iterations not exceeded (default 2, configurable)
        var guardPlanIterations = new FlowDecision(
            context => planIteration.Get(context) < maxBasicRetries.Get(context))
        {
            Id = "GuardPlanIterations",
            Name = "Plan Iterations < Max?"
        };
        guardPlanIterations.SetDisplayText("Plan Iterations < Max?");

        // Guard: Max quality retries not exceeded (default 3, configurable)
        var guardQualityRetries = new FlowDecision(
            context => qualityRetryCount.Get(context) < maxDebugRetries.Get(context))
        {
            Id = "GuardQualityRetries",
            Name = "Quality Retries < Max?"
        };
        guardQualityRetries.SetDisplayText("Quality Retries < Max?");

        // Guard: Max review iterations not exceeded (max 5)
        var guardReviewIterations = new FlowDecision(
            context => reviewIteration.Get(context) < 5)
        {
            Id = "GuardReviewIterations",
            Name = "Review Iterations < 5?"
        };
        guardReviewIterations.SetDisplayText("Review Iterations < 5?");

        // Guard: Blocker escalation level check
        var guardBlockerEscalation = new FlowDecision(
            context => blockerEscalationLevel.Get(context) < 4)
        {
            Id = "GuardBlockerEscalation",
            Name = "Blocker Escalation < 4?"
        };
        guardBlockerEscalation.SetDisplayText("Blocker Escalation < 4?");

        // =====================================================================
        // 12. COUNTER INCREMENT ACTIVITIES (SetVariable<int>)
        // =====================================================================

        var incrementAssessmentAttempt = new SetVariable<int>(
            assessmentAttempt,
            context => assessmentAttempt.Get(context) + 1)
        {
            Id = "IncrAssessmentAttempt",
            Name = "Increment Assessment Attempt"
        };
        incrementAssessmentAttempt.SetDisplayText("Increment Assessment Attempt");

        var incrementPlanIteration = new SetVariable<int>(
            planIteration,
            context => planIteration.Get(context) + 1)
        {
            Id = "IncrPlanIteration",
            Name = "Increment Plan Iteration"
        };
        incrementPlanIteration.SetDisplayText("Increment Plan Iteration");

        var incrementQualityRetry = new SetVariable<int>(
            qualityRetryCount,
            context => qualityRetryCount.Get(context) + 1)
        {
            Id = "IncrQualityRetry",
            Name = "Increment Quality Retry"
        };
        incrementQualityRetry.SetDisplayText("Increment Quality Retry");

        var incrementReviewIteration = new SetVariable<int>(
            reviewIteration,
            context => reviewIteration.Get(context) + 1)
        {
            Id = "IncrReviewIteration",
            Name = "Increment Review Iteration"
        };
        incrementReviewIteration.SetDisplayText("Increment Review Iteration");

        var incrementBlockerLevel = new SetVariable<int>(
            blockerEscalationLevel,
            context => blockerEscalationLevel.Get(context) + 1)
        {
            Id = "IncrBlockerLevel",
            Name = "Increment Blocker Level"
        };
        incrementBlockerLevel.SetDisplayText("Increment Blocker Level");

        var resetQualityRetry = new SetVariable<int>(
            qualityRetryCount, 0)
        {
            Id = "ResetQualityRetry",
            Name = "Reset Quality Retry Counter"
        };
        resetQualityRetry.SetDisplayText("Reset Quality Retry Counter");

        var resetReviewIteration = new SetVariable<int>(
            reviewIteration, 0)
        {
            Id = "ResetReviewIteration",
            Name = "Reset Review Iteration Counter"
        };
        resetReviewIteration.SetDisplayText("Reset Review Iteration Counter");

        var resetBlockerLevel = new SetVariable<int>(
            blockerEscalationLevel, 0)
        {
            Id = "ResetBlockerLevel",
            Name = "Reset Blocker Level"
        };
        resetBlockerLevel.SetDisplayText("Reset Blocker Level");

        // Second reset for guidance Done path
        var resetBlockerLevelForGuidance = new SetVariable<int>(
            blockerEscalationLevel, 0)
        {
            Id = "ResetBlockerLevelGuidance",
            Name = "Reset Blocker Level (Guidance)"
        };
        resetBlockerLevelForGuidance.SetDisplayText("Reset Blocker Level (Guidance)");

        // =====================================================================
        // FLOWCHART DEFINITION
        // =====================================================================

        var flowchart = new Flowchart
        {
            Id = "MentorshipFlowchart",
            Name = "Mentorship Flowchart",

            // Start activity is the first in the flow
            Start = initRetryLimits,

            // ================================================================
            // ALL ACTIVITIES (28 state activities + guards + sub-workflows +
            // counter increments)
            // ================================================================
            Activities =
            {
                // Retry limit init
                initRetryLimits,

                // Initialization (2)
                initStoryProcessing,
                validateStory,

                // Assessment (3)
                assessJunior,
                clarifyRequirements,
                reExplainStory,

                // Planning (3)
                planDecomposition,
                reviewPlan,
                adjustPlan,

                // Implementation (3)
                startImplementation,
                monitorProgress,

                // Blocker (4)
                diagnoseBlocker,
                provideHint,
                provideGuidance,
                provideAssistance,
                escalateToSenior,

                // Quality (3)
                qualityGateCheck,
                autoFixIssues,
                manualFixRequired,

                // Review (4)
                prepareCodeReview,
                monitorReview,
                guideFixes,
                reRequestReview,

                // Completion (4)
                mergeAndComplete,
                generateReport,
                updateSkillProfile,
                completed,

                // Exception States (4)
                paused,
                cancelled,
                failed,
                timeout,

                // Sub-Workflow Dispatches (8) + skill level extraction + adaptation
                llmCallWorkflow,
                contextGatheringWorkflow,
                testingWorkflow,
                testingAfterDebug,
                qualityAfterDebug,
                codeReviewWorkflow,
                assessmentWorkflow,
                extractSkillLevel,
                adjustSkillOnCorrect,
                adjustSkillOnPartial,
                adjustSkillOnIncorrect,
                blockerDiagnosisWorkflow,
                ensureStoryBranch,
                ensureBugBranch,
                tddWorkflow,
                debuggingWorkflow,

                // Guard Conditions (5)
                guardAssessmentRetries,
                guardPlanIterations,
                guardQualityRetries,
                guardReviewIterations,
                guardBlockerEscalation,

                // Counter Increments (5) + Resets (3)
                incrementAssessmentAttempt,
                incrementPlanIteration,
                incrementQualityRetry,
                incrementReviewIteration,
                incrementBlockerLevel,
                resetQualityRetry,
                resetReviewIteration,
                resetBlockerLevel,
                resetBlockerLevelForGuidance,
                // Session checks (cancel / timeout reachability)
                checkAfterTdd,
                checkAfterReview,
            },

            // ================================================================
            // ALL CONNECTIONS (60+ outcome-based transitions)
            // ================================================================
            Connections =
            {
                // =============================================================
                // RETRY LIMIT INIT -> INITIALIZATION PATH
                // =============================================================
                new(new FlowEndpoint(initRetryLimits),
                    new FlowEndpoint(initStoryProcessing)),

                // =============================================================
                // INITIALIZATION PATH
                // INIT -> ContextGathering -> VALIDATE
                // =============================================================

                // 1. INIT_STORY_PROCESSING -> Context Gathering sub-workflow
                new(new FlowEndpoint(initStoryProcessing, "Done"),
                    new FlowEndpoint(contextGatheringWorkflow)),

                // 2. INIT_STORY_PROCESSING Error -> FAILED
                new(new FlowEndpoint(initStoryProcessing, "Error"),
                    new FlowEndpoint(failed)),

                // 3. Context Gathering -> VALIDATE_STORY
                new(contextGatheringWorkflow, validateStory),

                // =============================================================
                // VALIDATION PATH
                // VALIDATE -> [Valid] -> Assessment sub-workflow -> ASSESS
                // VALIDATE -> [BugIssue] -> Debugging sub-workflow -> QUALITY
                // VALIDATE -> [Invalid] -> FAILED
                // =============================================================

                // 4. VALIDATE Valid -> Assessment sub-workflow -> Extract Skill Level -> ASSESS
                // (Previously routed directly to assessJunior, skipping assessment and
                //  leaving skillLevel at the hardcoded default of 3.)
                new(new FlowEndpoint(validateStory, "Valid"),
                    new FlowEndpoint(assessmentWorkflow)),

                // 5. Assessment sub-workflow -> Extract Skill Level -> ASSESS
                new(assessmentWorkflow, extractSkillLevel),
                new(extractSkillLevel, assessJunior),

                // 6. VALIDATE -> Debugging sub-workflow (Bug fast path)
                new(new FlowEndpoint(validateStory, "BugIssue"),
                    new FlowEndpoint(ensureBugBranch)),
                new(new FlowEndpoint(ensureBugBranch, "Created"), new FlowEndpoint(debuggingWorkflow)),
                new(new FlowEndpoint(ensureBugBranch, "Error"), new FlowEndpoint(debuggingWorkflow)),

                // 7. Debugging sub-workflow -> QUALITY_GATE_CHECK (bug fast path exit)
                new(debuggingWorkflow, testingAfterDebug),
                new(testingAfterDebug, qualityAfterDebug),
                new(new FlowEndpoint(qualityAfterDebug, "Passed"), new FlowEndpoint(resetReviewIteration)),
                new(new FlowEndpoint(qualityAfterDebug, "Failed"), new FlowEndpoint(escalateToSenior)),
                new(new FlowEndpoint(qualityAfterDebug, "Error"), new FlowEndpoint(escalateToSenior)),

                // 8. VALIDATE Invalid -> FAILED
                new(new FlowEndpoint(validateStory, "Invalid"),
                    new FlowEndpoint(failed)),

                // 9. VALIDATE Error -> FAILED
                new(new FlowEndpoint(validateStory, "Error"),
                    new FlowEndpoint(failed)),

                // =============================================================
                // ASSESSMENT PATH (loop max 3)
                // ASSESS -> [Correct] -> PLAN
                // ASSESS -> [Partial] -> IncrAttempt -> GuardRetries -> CLARIFY -> ASSESS
                // ASSESS -> [Incorrect] -> IncrAttempt -> GuardRetries -> RE_EXPLAIN -> ASSESS
                // =============================================================

                // 10. ASSESS Correct -> Adjust Skill +1 -> LLM Call -> PLAN_DECOMPOSITION
                new(new FlowEndpoint(assessJunior, "Correct"),
                    new FlowEndpoint(adjustSkillOnCorrect)),

                // 10b. Adjust Skill (Correct) -> LLM Call
                new(adjustSkillOnCorrect, llmCallWorkflow),

                // 11. LLM Call -> PLAN_DECOMPOSITION
                new(llmCallWorkflow, planDecomposition),

                // 12. ASSESS Partial -> Adjust Skill (no change) -> Increment Assessment Attempt
                new(new FlowEndpoint(assessJunior, "Partial"),
                    new FlowEndpoint(adjustSkillOnPartial)),

                // 12b. Adjust Skill (Partial) -> Increment Assessment Attempt
                new(adjustSkillOnPartial, incrementAssessmentAttempt),

                // 13. Increment -> Guard Assessment Retries
                new(incrementAssessmentAttempt, guardAssessmentRetries),

                // 14. Guard True (retries remaining) -> CLARIFY_REQUIREMENTS
                new(new FlowEndpoint(guardAssessmentRetries, "True"),
                    new FlowEndpoint(clarifyRequirements)),

                // 15. Guard False (max retries) -> ESCALATE_TO_SENIOR (prevents infinite loop)
                new(new FlowEndpoint(guardAssessmentRetries, "False"),
                    new FlowEndpoint(escalateToSenior)),

                // 16. ASSESS Incorrect -> Adjust Skill -1 -> RE_EXPLAIN_STORY
                new(new FlowEndpoint(assessJunior, "Incorrect"),
                    new FlowEndpoint(adjustSkillOnIncorrect)),

                // 16b. Adjust Skill (Incorrect) -> RE_EXPLAIN_STORY
                new(adjustSkillOnIncorrect, reExplainStory),

                // 17. ASSESS Error -> FAILED
                new(new FlowEndpoint(assessJunior, "Error"),
                    new FlowEndpoint(failed)),

                // 17b. ASSESS Timeout -> DIAGNOSE_BLOCKER
                // An explicit "no response" signal goes to a senior (escalation), not to the end
                // of the session; the assessment wait itself escalates and keeps waiting. Not
                // to the blocker ladder: entering the implementation loop from here gave the
                // loop a second entry, which Elsa cannot run.
                new(new FlowEndpoint(assessJunior, "Timeout"),
                    new FlowEndpoint(escalateToSenior)),

                // 18. CLARIFY Clarified -> ASSESS (re-assess after clarification)
                new(new FlowEndpoint(clarifyRequirements, "Clarified"),
                    new FlowEndpoint(assessJunior)),

                // 19. CLARIFY MaxRetries -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(clarifyRequirements, "MaxRetries"),
                    new FlowEndpoint(escalateToSenior)),

                // 20. CLARIFY Error -> FAILED
                new(new FlowEndpoint(clarifyRequirements, "Error"),
                    new FlowEndpoint(failed)),

                // 21. RE_EXPLAIN Explained -> ASSESS (re-assess after explanation)
                new(new FlowEndpoint(reExplainStory, "Explained"),
                    new FlowEndpoint(assessJunior)),

                // 22. RE_EXPLAIN MaxRetries -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(reExplainStory, "MaxRetries"),
                    new FlowEndpoint(escalateToSenior)),

                // 23. RE_EXPLAIN Error -> FAILED
                new(new FlowEndpoint(reExplainStory, "Error"),
                    new FlowEndpoint(failed)),

                // =============================================================
                // PLANNING PATH (loop max 2)
                // PLAN -> REVIEW -> [Approved] -> START_IMPLEMENTATION
                // PLAN -> REVIEW -> [NeedsAdjustment] -> ADJUST -> PLAN
                // =============================================================

                // 24. PLAN_DECOMPOSITION -> REVIEW_PLAN
                new(new FlowEndpoint(planDecomposition, "Planned"),
                    new FlowEndpoint(reviewPlan)),

                // 25. PLAN Error -> FAILED
                new(new FlowEndpoint(planDecomposition, "Error"),
                    new FlowEndpoint(failed)),

                // 26. REVIEW Approved -> START_IMPLEMENTATION directly
                new(new FlowEndpoint(reviewPlan, "Approved"),
                    new FlowEndpoint(startImplementation)),

                // 28. REVIEW NeedsAdjustment -> Increment Plan Iteration
                new(new FlowEndpoint(reviewPlan, "NeedsAdjustment"),
                    new FlowEndpoint(incrementPlanIteration)),

                // 29. Increment -> Guard Plan Iterations
                new(incrementPlanIteration, guardPlanIterations),

                // 30. Guard True (iterations remaining) -> ADJUST_PLAN
                new(new FlowEndpoint(guardPlanIterations, "True"),
                    new FlowEndpoint(adjustPlan)),

                // 31. Guard False (max iterations) -> START_IMPLEMENTATION anyway
                new(new FlowEndpoint(guardPlanIterations, "False"),
                    new FlowEndpoint(escalateToSenior)), // no accepted plan: a senior decides, never "start anyway"

                // 32. REVIEW MaxRetries -> START_IMPLEMENTATION (proceed with best plan)
                new(new FlowEndpoint(reviewPlan, "MaxRetries"),
                    new FlowEndpoint(escalateToSenior)), // rejected too often / escalated plan → a senior

                // 33. REVIEW Error -> FAILED
                new(new FlowEndpoint(reviewPlan, "Error"),
                    new FlowEndpoint(failed)),

                // 34. ADJUST Adjusted -> PLAN_DECOMPOSITION (re-plan)
                new(new FlowEndpoint(adjustPlan, "Adjusted"),
                    new FlowEndpoint(llmCallWorkflow)), // a new revision goes through the decision again

                // 35. ADJUST Error -> FAILED
                new(new FlowEndpoint(adjustPlan, "Error"),
                    new FlowEndpoint(failed)),

                // =============================================================
                // IMPLEMENTATION PATH
                // START -> TDD -> session check -> MONITOR -> [Complete] -> QUALITY
                // START -> TDD -> session check -> MONITOR -> [Stalled] -> DIAGNOSE
                // =============================================================

                // 36. START_IMPLEMENTATION -> TDD sub-workflow -> MONITOR_PROGRESS
                new(new FlowEndpoint(startImplementation, "Started"),
                    new FlowEndpoint(ensureStoryBranch)),
                new(new FlowEndpoint(ensureStoryBranch, "Created"), new FlowEndpoint(tddWorkflow)),
                new(new FlowEndpoint(ensureStoryBranch, "Error"), new FlowEndpoint(tddWorkflow)),

                // 36b. TDD sub-workflow -> MONITOR_PROGRESS
                new(tddWorkflow, checkAfterTdd),
                new(new FlowEndpoint(checkAfterTdd, "Active"), new FlowEndpoint(monitorProgress)),
                new(new FlowEndpoint(checkAfterTdd, "Cancelled"), new FlowEndpoint(cancelled)),
                new(new FlowEndpoint(checkAfterTdd, "TimedOut"), new FlowEndpoint(timeout)),

                // 37. START Error -> FAILED
                new(new FlowEndpoint(startImplementation, "Error"),
                    new FlowEndpoint(failed)),



                // 39. MONITOR Complete -> Reset Quality Retry -> QUALITY_GATE_CHECK
                new(new FlowEndpoint(monitorProgress, "Complete"),
                    new FlowEndpoint(resetQualityRetry)),

                // 40. Reset Quality Retry -> QUALITY_GATE_CHECK
                new(resetQualityRetry, testingWorkflow),

                // 41. MONITOR Stalled -> Blocker Diagnosis sub-workflow -> DIAGNOSE_BLOCKER
                new(new FlowEndpoint(monitorProgress, "Stalled"),
                    new FlowEndpoint(blockerDiagnosisWorkflow)),

                // 42. Blocker Diagnosis sub-workflow -> DIAGNOSE_BLOCKER
                new(blockerDiagnosisWorkflow, diagnoseBlocker),
                // 45. MONITOR Error -> DIAGNOSE_BLOCKER
                new(new FlowEndpoint(monitorProgress, "Error"),
                    new FlowEndpoint(diagnoseBlocker)),
                // =============================================================
                // BLOCKER ESCALATION PATH
                // DIAGNOSE -> [Hint] -> PROVIDE_HINT -> MONITOR
                // DIAGNOSE -> [Guidance] -> PROVIDE_GUIDANCE -> MONITOR
                // DIAGNOSE -> [Assistance] -> PROVIDE_ASSISTANCE -> IMPLEMENTATION
                // DIAGNOSE -> [Escalate] -> ESCALATE_TO_SENIOR
                // Escalation ladder: HINT -> GUIDANCE -> ASSISTANCE -> ESCALATE
                // =============================================================

                // 49. DIAGNOSE Hint -> Increment Blocker Level -> PROVIDE_HINT
                new(new FlowEndpoint(diagnoseBlocker, "Hint"),
                    new FlowEndpoint(incrementBlockerLevel)),

                // 50. Increment Blocker Level -> Guard Blocker Escalation
                new(incrementBlockerLevel, guardBlockerEscalation),

                // 51. Guard True (can still help) -> PROVIDE_HINT
                new(new FlowEndpoint(guardBlockerEscalation, "True"),
                    new FlowEndpoint(provideHint)),

                // 52. Guard False (escalation needed) -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(guardBlockerEscalation, "False"),
                    new FlowEndpoint(escalateToSenior)),

                // 53. DIAGNOSE Guidance -> PROVIDE_GUIDANCE
                new(new FlowEndpoint(diagnoseBlocker, "Guidance"),
                    new FlowEndpoint(provideGuidance)),

                // 54. DIAGNOSE Assistance -> PROVIDE_ASSISTANCE
                new(new FlowEndpoint(diagnoseBlocker, "Assistance"),
                    new FlowEndpoint(provideAssistance)),

                // 55. DIAGNOSE Escalate -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(diagnoseBlocker, "Escalate"),
                    new FlowEndpoint(escalateToSenior)),

                // 56. DIAGNOSE Error -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(diagnoseBlocker, "Error"),
                    new FlowEndpoint(escalateToSenior)),

                // 57. PROVIDE_HINT Done -> Reset Blocker Level -> MONITOR_PROGRESS
                new(new FlowEndpoint(provideHint, "Done"),
                    new FlowEndpoint(resetBlockerLevel)),

                // 58. Reset Blocker Level -> MONITOR_PROGRESS
                new(resetBlockerLevel, monitorProgress),

                // 59. PROVIDE_HINT Error -> PROVIDE_GUIDANCE (escalate to next level)
                new(new FlowEndpoint(provideHint, "Error"),
                    new FlowEndpoint(provideGuidance)),

                // 60. PROVIDE_GUIDANCE Done -> Reset Blocker Level -> MONITOR_PROGRESS
                new(new FlowEndpoint(provideGuidance, "Done"),
                    new FlowEndpoint(resetBlockerLevelForGuidance)),

                // 60b. Reset Blocker Level (Guidance) -> MONITOR_PROGRESS
                new(resetBlockerLevelForGuidance, monitorProgress),

                // 61. PROVIDE_GUIDANCE Error -> PROVIDE_ASSISTANCE (escalate)
                new(new FlowEndpoint(provideGuidance, "Error"),
                    new FlowEndpoint(provideAssistance)),

                // 62. PROVIDE_ASSISTANCE Done -> START_IMPLEMENTATION (restart impl)
                new(new FlowEndpoint(provideAssistance, "Done"),
                    new FlowEndpoint(startImplementation)),

                // 63. PROVIDE_ASSISTANCE Error -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(provideAssistance, "Error"),
                    new FlowEndpoint(escalateToSenior)),

                // 64. ESCALATE Escalated -> PAUSED (wait for senior intervention)
                new(new FlowEndpoint(escalateToSenior, "Escalated"),
                    new FlowEndpoint(paused)),

                // 65. ESCALATE Error -> FAILED
                new(new FlowEndpoint(escalateToSenior, "Error"),
                    new FlowEndpoint(failed)),

                // =============================================================
                // QUALITY PATH (retry max 3)
                // QUALITY -> [Passed] -> PREPARE_CODE_REVIEW
                // QUALITY -> [Failed] -> Guard -> AUTO_FIX -> QUALITY
                // AUTO_FIX -> [ManualFixNeeded] -> MANUAL_FIX -> QUALITY
                // =============================================================

                // 66. QUALITY Passed -> Testing sub-workflow -> PREPARE_CODE_REVIEW
                new(new FlowEndpoint(qualityGateCheck, "Passed"),
                    new FlowEndpoint(resetReviewIteration)),

                // 67. Testing sub-workflow -> Reset Review Iteration -> PREPARE_CODE_REVIEW
                new(testingWorkflow, qualityGateCheck),

                // 68. Reset Review Iteration -> PREPARE_CODE_REVIEW
                new(resetReviewIteration, prepareCodeReview),

                // 69. QUALITY Failed -> Increment Quality Retry
                new(new FlowEndpoint(qualityGateCheck, "Failed"),
                    new FlowEndpoint(incrementQualityRetry)),

                // 70. Increment -> Guard Quality Retries
                new(incrementQualityRetry, guardQualityRetries),

                // 71. Guard True (retries remaining) -> AUTO_FIX_ISSUES
                new(new FlowEndpoint(guardQualityRetries, "True"),
                    new FlowEndpoint(autoFixIssues)),

                // 72. Guard False (max retries) -> MANUAL_FIX_REQUIRED
                new(new FlowEndpoint(guardQualityRetries, "False"),
                    new FlowEndpoint(escalateToSenior)),

                // 73. QUALITY Error -> DIAGNOSE_BLOCKER
                new(new FlowEndpoint(qualityGateCheck, "Error"),
                    new FlowEndpoint(diagnoseBlocker)),


                // 75. AUTO_FIX ManualFixNeeded -> MANUAL_FIX_REQUIRED
                new(new FlowEndpoint(autoFixIssues, "ManualFixNeeded"),
                    new FlowEndpoint(manualFixRequired)),

                // 76. AUTO_FIX Error -> MANUAL_FIX_REQUIRED
                new(new FlowEndpoint(autoFixIssues, "Error"),
                    new FlowEndpoint(manualFixRequired)),


                // 78. MANUAL_FIX NeedHelp -> PROVIDE_GUIDANCE
                new(new FlowEndpoint(manualFixRequired, "NeedHelp"),
                    new FlowEndpoint(escalateToSenior)),

                // 79. MANUAL_FIX Error -> DIAGNOSE_BLOCKER
                new(new FlowEndpoint(manualFixRequired, "Error"),
                    new FlowEndpoint(diagnoseBlocker)),

                // =============================================================
                // REVIEW PATH (iteration max 5)
                // PREPARE -> Code Review sub-workflow -> MONITOR_REVIEW
                // MONITOR -> [Approved] -> MERGE
                // MONITOR -> [ChangesRequested] -> GUIDE_FIXES -> RE_REQUEST -> MONITOR
                // MONITOR -> [Pending] -> MONITOR (wait loop)
                // =============================================================

                // 80. PREPARE Prepared -> Code Review sub-workflow
                new(new FlowEndpoint(prepareCodeReview, "Prepared"),
                    new FlowEndpoint(codeReviewWorkflow)),

                // 81. Code Review sub-workflow -> MONITOR_REVIEW
                new(codeReviewWorkflow, checkAfterReview),
                new(new FlowEndpoint(checkAfterReview, "Active"), new FlowEndpoint(monitorReview)),
                new(new FlowEndpoint(checkAfterReview, "Cancelled"), new FlowEndpoint(cancelled)),
                new(new FlowEndpoint(checkAfterReview, "TimedOut"), new FlowEndpoint(timeout)),
                new(new FlowEndpoint(monitorReview, "TimedOut"), new FlowEndpoint(timeout)),

                // 82. PREPARE Error -> DIAGNOSE_BLOCKER
                // Escalate, not back into the implementation loop (a second loop entry).
                new(new FlowEndpoint(prepareCodeReview, "Error"),
                    new FlowEndpoint(escalateToSenior)),

                // 83. MONITOR_REVIEW Approved -> MERGE_AND_COMPLETE
                new(new FlowEndpoint(monitorReview, "Approved"),
                    new FlowEndpoint(mergeAndComplete)),

                // 84. MONITOR_REVIEW ChangesRequested -> Increment Review Iteration
                new(new FlowEndpoint(monitorReview, "ChangesRequested"),
                    new FlowEndpoint(incrementReviewIteration)),

                // 85. Increment -> Guard Review Iterations
                new(incrementReviewIteration, guardReviewIterations),

                // 86. Guard True (iterations remaining) -> GUIDE_FIXES
                new(new FlowEndpoint(guardReviewIterations, "True"),
                    new FlowEndpoint(guideFixes)),

                // 87. Guard False (max iterations) -> MERGE_AND_COMPLETE (force merge)
                new(new FlowEndpoint(guardReviewIterations, "False"),
                    new FlowEndpoint(escalateToSenior)),

                // 88. MONITOR_REVIEW Pending -> MONITOR_REVIEW (wait loop)


                // 89. MONITOR_REVIEW Error -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(monitorReview, "Error"),
                    new FlowEndpoint(escalateToSenior)),

                // 90. GUIDE_FIXES Guided -> RE_REQUEST_REVIEW
                new(new FlowEndpoint(guideFixes, "Guided"),
                    new FlowEndpoint(reRequestReview)),

                // 91. GUIDE_FIXES Error -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(guideFixes, "Error"),
                    new FlowEndpoint(escalateToSenior)),

                // 92. RE_REQUEST ReviewRequested -> MONITOR_REVIEW (back to monitoring)
                new(new FlowEndpoint(reRequestReview, "ReviewRequested"),
                    new FlowEndpoint(monitorReview)),

                // 93. RE_REQUEST MaxRetries -> MERGE_AND_COMPLETE (force merge)
                new(new FlowEndpoint(reRequestReview, "MaxRetries"),
                    new FlowEndpoint(escalateToSenior)),

                // 94. RE_REQUEST Error -> ESCALATE_TO_SENIOR
                new(new FlowEndpoint(reRequestReview, "Error"),
                    new FlowEndpoint(escalateToSenior)),

                // =============================================================
                // COMPLETION PATH
                // MERGE -> REPORT -> PROFILE -> COMPLETED
                // =============================================================

                // 95. MERGE Merged -> GENERATE_REPORT
                new(new FlowEndpoint(mergeAndComplete, "Merged"),
                    new FlowEndpoint(generateReport)),

                // 96. MERGE Error -> FAILED
                new(new FlowEndpoint(mergeAndComplete, "Error"),
                    new FlowEndpoint(failed)),

                // 97. GENERATE_REPORT Generated -> UPDATE_SKILL_PROFILE
                new(new FlowEndpoint(generateReport, "Generated"),
                    new FlowEndpoint(updateSkillProfile)),

                // 98. GENERATE_REPORT Error -> COMPLETED (still complete, just no report)
                new(new FlowEndpoint(generateReport, "Error"),
                    new FlowEndpoint(completed)),

                // 99. UPDATE_SKILL_PROFILE Updated -> COMPLETED
                new(new FlowEndpoint(updateSkillProfile, "Updated"),
                    new FlowEndpoint(completed)),

                // 100. UPDATE_SKILL_PROFILE Error -> COMPLETED (still complete)
                new(new FlowEndpoint(updateSkillProfile, "Error"),
                    new FlowEndpoint(completed)),
            }
        };

        // These nodes merge mutually exclusive branches, several of them behind awaited
        // children or loops. Explicit WaitAny joins keep them from becoming implicit
        // WaitAllActive joins that never fire (see FlowJoins).
        // Every branch in this flowchart is mutually exclusive (each node takes one outcome),
        // so every convergence point gets an explicit WaitAny join — found by Elsa's own
        // graph. Implicit WaitAllActive joins behind the loops (blocker ladder, quality
        // retries, plan revisions) otherwise never fire and the run ends silently half way.
        var graph = new Elsa.Workflows.Activities.Flowchart.Models.FlowGraph(flowchart.Connections, flowchart.Start);
        var convergencePoints = flowchart.Activities
            .Where(a => a is not FlowJoin && graph.GetForwardInboundConnections(a).Count > 1)
            .ToArray();
        FlowJoins.WaitAny(flowchart, convergencePoints);
        builder.Root = flowchart;
    }

    /// <summary>The branch a story is implemented on. Pure.</summary>
    internal static string StoryBranch(string? storyId) => string.IsNullOrWhiteSpace(storyId) ? "" : $"feature/{storyId.Trim()}";

    private static string StoryRepository(string? repositoryUrl)
        => Tamma.Activities.Testing.TriggerCIActivity.NormalizeRepository(repositoryUrl ?? "");
}
