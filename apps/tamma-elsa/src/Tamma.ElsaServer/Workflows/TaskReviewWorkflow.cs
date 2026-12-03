using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using Tamma.Api.Services.Agents;
using Tamma.ElsaServer.Workflows.Helpers;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Task Review — 4-role LLM panel reviews implementation tasks.
/// Roles: Architect, Senior Developer, Developer, Tester.
/// No discussion rounds (unlike PlanReview). All must approve for "approved".
///
/// Each review runs through the single-reviewer producer (<c>review-single-reviewer</c>), the
/// same path as every other document review: the reply is validated as a Review document,
/// with the bounded repair ring, and the subject is the stored task-list document. Reviewers
/// run in order and each one receives the reviews already given (<c>previousReviews</c>).
///
/// Flow:
///   Init → Has task document? ── No → Output (needsHuman)
///     └─ Yes → Architect → Sr Dev → Dev → Tester (each: single-reviewer, then extract)
///   → Aggregate Verdicts → All Approve?
///     ├─ Yes → Output (approved)
///     └─ No  → Output (needsChanges + review notes)
///
/// Inputs: repository, issueNumber, tasksJson, planJson, tasksDocumentId, workItemJson,
///         conventions, tenantId
/// Outputs: decision (approved/needsChanges/needsHuman), tasksJson, reviewNotes
/// </summary>
public class TaskReviewWorkflow : WorkflowBase
{
    private static readonly string[] ReviewRoles =
    [
        "architect",
        "senior_developer",
        "developer",
        "tester",
    ];

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Task Review";
        builder.DefinitionId = "task-review";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "4-role panel reviews implementation tasks before execution";

        // ================================================================
        // Variables
        // ================================================================
        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var tasksJson = builder.WithVariable<string>("TasksJson", "[]").Persisted();
        var planJson = builder.WithVariable<string>("PlanJson", "").Persisted();
        var tasksDocumentId = builder.WithVariable<string>("TasksDocumentId", "").Persisted();
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();

        // Per-role review results
        var architectReview = builder.WithVariable<string>("ArchitectReview", "{}").Persisted();
        var seniorDevReview = builder.WithVariable<string>("SeniorDevReview", "{}").Persisted();
        var developerReview = builder.WithVariable<string>("DeveloperReview", "{}").Persisted();
        var testerReview = builder.WithVariable<string>("TesterReview", "{}").Persisted();

        // Aggregation
        var allReviewsJson = builder.WithVariable<string>("AllReviewsJson", "[]").Persisted();
        var allApproved = builder.WithVariable<bool>("AllApproved", false).Persisted();

        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();

        // Final outputs
        var decision = builder.WithVariable<string>("Decision", "needsHuman").Persisted();
        var reviewNotes = builder.WithVariable<string>("ReviewNotes", "").Persisted();

        // Shared LLM result
        var llmResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        // Role-variable mapping
        var roleVariables = new Dictionary<string, Variable<string>>
        {
            ["architect"] = architectReview,
            ["senior_developer"] = seniorDevReview,
            ["developer"] = developerReview,
            ["tester"] = testerReview,
        };

        // ================================================================
        // 1. Init
        // ================================================================
        var init = new SetVariable
        {
            Id = "Init", Name = "Initialize",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                var repo = ctx.GetInput<string>("repository") ?? "";
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                tasksJson.Set(ctx, ctx.GetInput<string>("tasksJson") ?? "[]");
                planJson.Set(ctx, ctx.GetInput<string>("planJson") ?? "");
                tasksDocumentId.Set(ctx, ctx.GetInput<string>("tasksDocumentId") ?? "");
                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                return (object)repo;
            })
        };
        init.SetDisplayText("Initialize");

        // A review is validated against its subject, which has to name the stored
        // task-list document. Without one the reviews cannot be validated: hand over.
        var hasTaskDocument = new FlowDecision(ctx => Guid.TryParse(tasksDocumentId.Get(ctx), out _))
        { Id = "HasTaskDocument", Name = "Has Task Document?" };
        hasTaskDocument.SetDisplayText("Has Task Document?");

        var setNoDocument = new SetVariable
        {
            Id = "SetNoDocument", Name = "Set No Task Document",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                reviewNotes.Set(ctx, "The task list has no stored document id, so the task reviews could not run.");
                return (object)"needsHuman";
            })
        };
        setNoDocument.SetDisplayText("Set No Task Document");

        // ================================================================
        // 2. Role Reviews — 4 sequential single-reviewer dispatches
        // ================================================================
        var reviewInputs = new TaskReviewInputs(
            repository, issueNumber, tasksJson, planJson, tasksDocumentId, workItemJson, conventions, tenantId);
        var earlier = new List<(string Role, Variable<string> Review)>();

        // Architect review
        var archReviewCall = RoleReviewDispatch("ArchReview", "Architect Review", AgentRole.Architect,
            reviewInputs, earlier.ToArray(), llmResult);
        var extractArch = ExtractReview(architectReview, llmResult,
            "ExtractArchReview", "Extract Architect Review");
        earlier.Add(("architect", architectReview));

        // Senior Developer review
        var srDevReviewCall = RoleReviewDispatch("SrDevReview", "Sr Dev Review", AgentRole.SeniorDeveloper,
            reviewInputs, earlier.ToArray(), llmResult);
        var extractSrDev = ExtractReview(seniorDevReview, llmResult,
            "ExtractSrDevReview", "Extract Sr Dev Review");
        earlier.Add(("senior_developer", seniorDevReview));

        // Developer review
        var devReviewCall = RoleReviewDispatch("DevReview", "Developer Review", AgentRole.Developer,
            reviewInputs, earlier.ToArray(), llmResult);
        var extractDev = ExtractReview(developerReview, llmResult,
            "ExtractDevReview", "Extract Developer Review");
        earlier.Add(("developer", developerReview));

        // Tester review
        var testerReviewCall = RoleReviewDispatch("TesterReview", "Tester Review", AgentRole.Tester,
            reviewInputs, earlier.ToArray(), llmResult);
        var extractTester = ExtractReview(testerReview, llmResult,
            "ExtractTesterReview", "Extract Tester Review");

        // ================================================================
        // 3. Aggregate Verdicts
        // ================================================================
        var aggregate = new SetVariable
        {
            Id = "Aggregate", Name = "Aggregate Verdicts",
            Variable = allApproved,
            Value = new Input<object?>(ctx =>
            {
                var reviews = new List<object>();
                var approved = true;
                var notes = new List<string>();

                foreach (var role in ReviewRoles)
                {
                    var (verdict, comments, suggestedChanges) = ReadReview(roleVariables[role].Get(ctx));

                    if (verdict != "approve")
                    {
                        approved = false;
                        if (!string.IsNullOrWhiteSpace(comments))
                            notes.Add($"[{role}] {comments}");
                        if (!string.IsNullOrWhiteSpace(suggestedChanges))
                            notes.Add($"[{role} changes] {suggestedChanges}");
                    }

                    reviews.Add(new Dictionary<string, object>
                    {
                        ["role"] = role,
                        ["verdict"] = verdict,
                        ["comments"] = comments,
                        ["suggestedChanges"] = suggestedChanges,
                    });
                }

                allReviewsJson.Set(ctx, JsonSerializer.Serialize(reviews));
                reviewNotes.Set(ctx, string.Join("\n", notes));

                return (object)approved;
            })
        };
        aggregate.SetDisplayText("Aggregate Verdicts");

        // ================================================================
        // 4. All Approved?
        // ================================================================
        var allApprovedCheck = new FlowDecision(ctx => allApproved.Get(ctx))
        { Id = "AllApproved", Name = "All Approved?" };
        allApprovedCheck.SetDisplayText("All Approved?");

        // ================================================================
        // 5. Approved path
        // ================================================================
        var setApproved = new SetVariable
        {
            Id = "SetApproved", Name = "Set Approved",
            Variable = decision,
            Value = new Input<object?>(ctx =>
            {
                reviewNotes.Set(ctx, "All 4 reviewers approved the tasks.");
                return (object)"approved";
            })
        };
        setApproved.SetDisplayText("Set Approved");

        // ================================================================
        // 6. Not approved path — set needsChanges
        // ================================================================
        var setNeedsChanges = new SetVariable
        {
            Id = "SetNeedsChanges", Name = "Set Needs Changes",
            Variable = decision,
            Value = new Input<object?>(_ => (object)"needsChanges")
        };
        setNeedsChanges.SetDisplayText("Set Needs Changes");

        // ================================================================
        // 7. Set Outputs
        // ================================================================
        var setOutputs = new Sequence
        {
            Id = "SetOutputs", Name = "Set Outputs",
            Activities =
            {
                new SetOutput
                    { Id = "OutDecision", OutputName = new("decision"), OutputValue = new(ctx => (object)decision.Get(ctx)) },
                new SetOutput
                    { Id = "OutTasksJson", OutputName = new("tasksJson"), OutputValue = new(ctx => (object)tasksJson.Get(ctx)) },
                new SetOutput
                    { Id = "OutReviewNotes", OutputName = new("reviewNotes"), OutputValue = new(ctx => (object)reviewNotes.Get(ctx)) },
            }
        };
        setOutputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "Finish", Name = "Complete" };
        finish.SetDisplayText("Complete");

        // ================================================================
        // Flowchart
        // ================================================================
        builder.Root = new Flowchart
        {
            Id = "TaskReviewFlowchart",
            Start = init,
            Activities =
            {
                init, hasTaskDocument, setNoDocument,

                // 4 role reviews (sequential)
                archReviewCall, extractArch,
                srDevReviewCall, extractSrDev,
                devReviewCall, extractDev,
                testerReviewCall, extractTester,

                // Aggregate + branch
                aggregate, allApprovedCheck,

                // Paths
                setApproved, setNeedsChanges,

                // Outputs
                setOutputs, finish,
            },
            Connections =
            {
                // Init → task document? → sequential role reviews
                Connect(init, hasTaskDocument),
                ConnectOutcome(hasTaskDocument, "True", archReviewCall),
                ConnectOutcome(hasTaskDocument, "False", setNoDocument),
                Connect(setNoDocument, setOutputs),
                Connect(archReviewCall, extractArch),
                Connect(extractArch, srDevReviewCall),
                Connect(srDevReviewCall, extractSrDev),
                Connect(extractSrDev, devReviewCall),
                Connect(devReviewCall, extractDev),
                Connect(extractDev, testerReviewCall),
                Connect(testerReviewCall, extractTester),

                // → Aggregate
                Connect(extractTester, aggregate),
                Connect(aggregate, allApprovedCheck),

                // All approved → set approved → outputs → finish
                ConnectOutcome(allApprovedCheck, "True", setApproved),
                Connect(setApproved, setOutputs),

                // Not approved → set needsChanges → outputs → finish
                ConnectOutcome(allApprovedCheck, "False", setNeedsChanges),
                Connect(setNeedsChanges, setOutputs),

                // Outputs → finish
                Connect(setOutputs, finish),
            }
        };
    }

    /// <summary>The workflow variables a role review reads.</summary>
    private sealed record TaskReviewInputs(
        Variable<string> Repository, Variable<int> IssueNumber, Variable<string> TasksJson,
        Variable<string> PlanJson, Variable<string> TasksDocumentId, Variable<string> WorkItemJson,
        Variable<string> Conventions, Variable<string> TenantId);

    // ================================================================
    // Helper: Create a single-reviewer dispatch for a role review
    // ================================================================
    private static DispatchWorkflow RoleReviewDispatch(
        string id, string displayName, AgentRole role, TaskReviewInputs inputs,
        (string Role, Variable<string> Review)[] earlierReviews,
        Variable<IDictionary<string, object>?> result)
    {
        var dispatch = new DispatchWorkflow
        {
            Id = id, Name = displayName,
            WorkflowDefinitionId = new(SingleReviewerWorkflow.ReviewSingleReviewerDefinitionId),
            Input = new(ctx =>
            {
                var issueId = TaskReviewIssueId(inputs.Repository.Get(ctx), inputs.IssueNumber.Get(ctx));
                return new Dictionary<string, object>
                {
                    // The single reviewer resolves the action from the role
                    // (RolePhaseMap.GetReviewActionForRole) and runs it without tools.
                    ["reviewerRole"] = role.ToWire(),
                    ["subjectJson"] = BuildTaskReviewSubjectJson(inputs.TasksDocumentId.Get(ctx)),
                    ["variablesJson"] = BuildReviewVariablesJson(
                        inputs.TasksJson.Get(ctx), inputs.PlanJson.Get(ctx), inputs.WorkItemJson.Get(ctx),
                        inputs.Conventions.Get(ctx),
                        earlierReviews.Select(e => (e.Role, e.Review.Get(ctx))).ToArray()),
                    ["documentTypeKey"] = TaskReviewDocumentType,
                    ["issueId"] = issueId,
                    ["correlationId"] = issueId,
                    ["tenantId"] = inputs.TenantId.Get(ctx) ?? "",
                };
            }),
            WaitForCompletion = new(true),
            Result = new(result),
        };
        dispatch.SetDisplayText(displayName);
        return dispatch;
    }

    /// <summary>The document type of the task list under review (task-creation produces a plan).</summary>
    public const string TaskReviewDocumentType = "plan";

    /// <summary>
    /// The issue id the reviews are recorded under: the one the task-list document is stored
    /// under (<c>owner/repo#n#task-creation</c>), so the reviews sit in the same lineage.
    /// </summary>
    public static string TaskReviewIssueId(string? repository, int issueNumber)
        => CreationBindingHelper.ScopeIssueId(
            CreationBindingHelper.DeriveIssueId(repository ?? "", issueNumber), TaskCreationWorkflow.ProducerScope);

    /// <summary>
    /// The subject the reviewers copy into their reply: the stored task-list document.
    /// </summary>
    public static string BuildTaskReviewSubjectJson(string? tasksDocumentId)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["kind"] = "document",
            ["documentId"] = Guid.TryParse(tasksDocumentId, out var id) ? id : null,
            ["documentType"] = TaskReviewDocumentType,
        });

    /// <summary>
    /// The variables one reviewer receives: the tasks, the plan they come from, the work
    /// item, the conventions, and the reviews the reviewers before it gave
    /// (<c>previousReviews</c>, a JSON array of <c>{role, review}</c>; <c>[]</c> for the
    /// first reviewer). A review that is not JSON is passed as text. Pure.
    /// </summary>
    public static string BuildReviewVariablesJson(
        string? tasksJson, string? planJson, string? workItemJson, string? conventions,
        IReadOnlyList<(string Role, string? ReviewJson)> earlierReviews)
    {
        var previous = new List<Dictionary<string, object?>>();
        foreach (var (role, review) in earlierReviews)
        {
            object? body = review;
            if (!string.IsNullOrWhiteSpace(review))
            {
                try { body = JsonDocument.Parse(review).RootElement.Clone(); }
                catch (JsonException) { /* keep the text */ }
            }
            previous.Add(new Dictionary<string, object?> { ["role"] = role, ["review"] = body });
        }

        return JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["tasksJson"] = tasksJson ?? "[]",
            ["planJson"] = planJson ?? "",
            ["workItemJson"] = workItemJson ?? "",
            ["conventions"] = conventions ?? "",
            ["previousReviews"] = JsonSerializer.Serialize(previous),
        });
    }

    /// <summary>
    /// Read one reviewer's reply. The review prompts reply with
    /// <c>{decision, summary, issues[{description, suggestedFix}]}</c>; the older
    /// <c>{verdict, comments, suggestedChanges}</c> shape is still read. An
    /// <c>approve</c> counts only when the reply also has a summary and an
    /// <c>issues</c> array with no critical issue; anything unreadable or incomplete
    /// is a concern, never an approval.
    /// </summary>
    public static (string Verdict, string Comments, string SuggestedChanges) ReadReview(string? reviewJson)
    {
        const string concerns = "concerns";
        if (string.IsNullOrWhiteSpace(reviewJson) || reviewJson == "{}")
            return (concerns, "", "");

        try
        {
            using var doc = JsonDocument.Parse(reviewJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (concerns, reviewJson, "");

            if (ReadString(root, "decision") is { Length: > 0 } decision)
            {
                var notes = new List<string>();
                var fixes = new List<string>();
                var hasCritical = false;
                var hasSummary = false;
                if (ReadString(root, "summary") is { Length: > 0 } summary && !string.IsNullOrWhiteSpace(summary))
                {
                    hasSummary = true;
                    notes.Add(summary);
                }
                var hasIssueList = root.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array;
                if (hasIssueList)
                {
                    foreach (var issue in issues.EnumerateArray())
                    {
                        if (issue.ValueKind != JsonValueKind.Object) continue;
                        var severity = ReadString(issue, "severity") ?? "";
                        if (severity == "critical") hasCritical = true;
                        if (ReadString(issue, "description") is { Length: > 0 } description)
                            notes.Add($"- [{severity}] {description}");
                        if (ReadString(issue, "suggestedFix") is { Length: > 0 } fix)
                            fixes.Add(fix);
                    }
                }

                var verdict = decision != "approve" ? decision
                    : hasCritical ? "request-changes"
                    : hasSummary && hasIssueList ? decision
                    : concerns;
                return (verdict, string.Join("\n", notes), string.Join("; ", fixes));
            }

            return (
                ReadString(root, "verdict") ?? concerns,
                ReadString(root, "comments") ?? "",
                ReadString(root, "suggestedChanges") ?? "");
        }
        catch (JsonException)
        {
            return (concerns, reviewJson, "");
        }
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ================================================================
    // Helper: Extract a role's review from the single-reviewer result
    // ================================================================
    private static SetVariable ExtractReview(
        Variable<string> target,
        Variable<IDictionary<string, object>?> reviewerResult,
        string id, string displayName)
    {
        var sv = new SetVariable
        {
            Id = id, Name = displayName,
            Variable = target,
            Value = new Input<object?>(ctx => (object)ReadReviewerResult(reviewerResult.Get(ctx)))
        };
        sv.SetDisplayText(displayName);
        return sv;
    }

    /// <summary>
    /// The validated review from a single-reviewer result, or a <c>concerns</c> review that
    /// says why there is none (the reviewer failed, or its reply never passed validation).
    /// Pure.
    /// </summary>
    public static string ReadReviewerResult(IDictionary<string, object>? result)
    {
        var success = result != null && result.TryGetValue("success", out var s)
            && (s is true || (s is string str && bool.TryParse(str, out var b) && b));
        var review = result != null && result.TryGetValue("reviewJson", out var r) ? r?.ToString() : null;
        if (success && !string.IsNullOrWhiteSpace(review))
            return review!;

        var kind = result != null && result.TryGetValue("failureKind", out var k) ? k?.ToString() : null;
        return JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["verdict"] = "concerns",
            ["comments"] = $"The review did not produce a valid Review document ({(string.IsNullOrWhiteSpace(kind) ? "no result" : kind)}).",
            ["suggestedChanges"] = "",
        });
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
