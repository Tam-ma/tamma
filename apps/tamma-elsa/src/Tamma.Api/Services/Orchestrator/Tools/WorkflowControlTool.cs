using System.Diagnostics;
using System.Text.Json;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Git;
using Tamma.Api.Services.Documents;
using Tamma.Api.Services.Tasks;
using Tamma.Core;
using Tamma.Core.Documents;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Orchestrator.Tools;

/// <summary>
/// Story 39-17 (AC2 / AC4 / D5 / D6) + Story 39-19 (AC2 / AC5 / D5 / D8) — workflow
/// inspection and control tool backed by <see cref="IElsaWorkflowService"/>.
///
/// <para>Read verb (<c>inspect</c>) is always available. Write-capable verbs
/// (<c>dispatch</c>, <c>resume</c>, <c>cancel</c>) are individually allowlisted
/// and strictly gated on <see cref="OrchestratorToolContext.AllowWriteVerbs"/>:
/// when serving an unprivileged user in chat, write verbs are refused server-side.</para>
///
/// <para><b>Story 39-19 chat safeguards when <c>ActingUserId != null</c>:</b>
/// <list type="bullet">
///   <item><c>dispatch</c> MUST flow through <see cref="IChatWorkflowInitiationService"/>
///     (enforces 39-20 authorization, stamps server-derived <c>initiatedBy</c>, emits
///     <c>CHAT.WORKFLOW.INITIATED</c>/<c>REFUSED</c>); fails closed if unwired.</item>
///   <item><c>resume</c> routes document decisions ONLY through Story 39-8's
///     <see cref="DocumentDecisionSubmissionService"/> with server-derived decider
///     (= acting user id) and channel (<c>user</c>), ignoring any caller-supplied
///     identity fields (no chat backdoor, AC5). What it decides on, and whether the person may
///     read that, comes from the session's own stored request (<see cref="DocumentAccess"/>).</item>
///   <item><c>inspect</c> reads only runs the person may read (<see cref="EventAccess"/>).</item>
/// </list></para>
/// </summary>
public sealed class WorkflowControlTool : IPrincipalScopedToolExecutor
{
    public static readonly IReadOnlySet<string> ReadVerbs =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "inspect" };

    public static readonly IReadOnlySet<string> WriteVerbs =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dispatch", "resume", "cancel" };

    private readonly OrchestratorToolContext _ctx;
    private readonly IElsaWorkflowService _elsa;
    private readonly IChatWorkflowInitiationService? _chatInitiation;
    private readonly DocumentDecisionSubmissionService? _decisionSubmission;
    private readonly IGitRepoAuthorizer? _repoAuthorizer;
    private readonly ITaskAudienceResolver? _audienceResolver;
    private readonly ITaskAssignmentService? _taskAssignment;
    private readonly IEventRepository? _events;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;
    private readonly EventAccess? _eventAccess;
    private readonly DocumentAccess? _documentAccess;
    private readonly IDocumentInstanceRepository? _documents;

    public WorkflowControlTool(
        OrchestratorToolContext ctx,
        IElsaWorkflowService elsa,
        IChatWorkflowInitiationService? chatInitiation = null,
        DocumentDecisionSubmissionService? decisionSubmission = null,
        ITaskAudienceResolver? audienceResolver = null,
        ITaskAssignmentService? taskAssignment = null,
        IGitRepoAuthorizer? repoAuthorizer = null,
        IEventRepository? events = null,
        Microsoft.Extensions.Logging.ILogger? logger = null,
        EventAccess? eventAccess = null,
        DocumentAccess? documentAccess = null,
        IDocumentInstanceRepository? documents = null)
    {
        _eventAccess = eventAccess;
        _documentAccess = documentAccess;
        _documents = documents;
        _logger = logger;
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _elsa = elsa ?? throw new ArgumentNullException(nameof(elsa));
        _chatInitiation = chatInitiation;
        _decisionSubmission = decisionSubmission;
        _audienceResolver = audienceResolver;
        _taskAssignment = taskAssignment;
        _repoAuthorizer = repoAuthorizer;
        _events = events;
    }

    public string ToolName => "workflow_control";
    public ToolDescriptor Descriptor => ToolDescriptor.Default;
    public string Description =>
        "Inspect or control Elsa workflows. Read verb: 'inspect' (instanceId). " +
        "Individually allowlisted write verbs (require write permission): 'dispatch' (workflowName, repo, input; only the workflows and inputs in the model-startable list; a dispatch with anything else is refused and the refusal names it), " +
        "'resume' (instanceId or sessionId+decisionKind; accept is never submitted from chat, the person accepts in the UI; or, for a person's answer to an agent run that waits on them, " +
        "agentRun {repository, branchName, sessionId} + answer reply|stop + note), 'cancel' (instanceId).";

    public Dictionary<string, object> InputSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new Dictionary<string, object>
        {
            ["verb"] = new Dictionary<string, object> { ["type"] = "string", ["enum"] = new[] { "inspect", "dispatch", "resume", "cancel" } },
            ["instanceId"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Workflow instance id (for inspect/resume/cancel)." },
            ["workflowName"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Workflow definition name (for dispatch)." },
            ["repo"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Target repository full name owner/repo (required for dispatch)." },
            ["input"] = new Dictionary<string, object> { ["type"] = "object", ["description"] = "Optional workflow input dictionary (for dispatch)." },
            ["sessionId"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Document decision session id (for chat decision resume)." },
            ["decisionKind"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Decision kind: accept | request-revision | reject | escalate." },
            ["notes"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Optional revision notes." },
            ["reason"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Optional reject/escalate reason." },
            ["detail"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Optional escalate detail." },
            ["feedback"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "Optional decision feedback." },
            ["agentRun"] = new Dictionary<string, object>
            {
                ["type"] = "object",
                ["description"] = "The agent run that waits on the person (resume): repository, branchName, sessionId exactly as given.",
                ["properties"] = new Dictionary<string, object>
                {
                    ["repository"] = new Dictionary<string, object> { ["type"] = "string" },
                    ["branchName"] = new Dictionary<string, object> { ["type"] = "string" },
                    ["sessionId"] = new Dictionary<string, object> { ["type"] = "string" },
                },
            },
            ["answer"] = new Dictionary<string, object> { ["type"] = "string", ["enum"] = new[] { "reply", "stop" }, ["description"] = "The person's answer to the agent's question (with agentRun)." },
            ["note"] = new Dictionary<string, object> { ["type"] = "string", ["description"] = "The person's own words (required for reply)." },
        },
        ["required"] = new[] { "verb" },
    };

    public async Task<ToolExecutionResult> ExecuteAsync(
        string toolCallId,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            if (string.IsNullOrWhiteSpace(argumentsJson))
                return Fail(toolCallId, sw, "verb is required ('inspect', 'dispatch', 'resume', or 'cancel').");

            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Fail(toolCallId, sw, "Arguments must be a JSON object.");

            var root = doc.RootElement;
            var verb = root.TryGetProperty("verb", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()?.Trim().ToLowerInvariant()
                : null;

            if (string.IsNullOrWhiteSpace(verb) || (!ReadVerbs.Contains(verb) && !WriteVerbs.Contains(verb)))
                return Fail(toolCallId, sw, $"Unknown workflow_control verb '{verb}'. Allowed: inspect, dispatch, resume, cancel.");

            if (WriteVerbs.Contains(verb) && !_ctx.AllowWriteVerbs)
                return Fail(toolCallId, sw, $"Write verb '{verb}' is denied for the current acting principal (attenuated read-only scope).");

            switch (verb)
            {
                case "inspect":
                {
                    var instanceId = GetString(root, "instanceId");
                    if (string.IsNullOrWhiteSpace(instanceId))
                        return Fail(toolCallId, sw, "instanceId is required for verb 'inspect'.");
                    // A run the person may not read is answered as one that does not exist.
                    if (_ctx.ActingUserId is { } reader
                        && (_eventAccess is null || _ctx.TenantId is not { } readerTenant
                            || !await _eventAccess.CanReadRunAsync(reader, readerTenant, instanceId, cancellationToken).ConfigureAwait(false)))
                        return Fail(toolCallId, sw, $"Workflow run '{instanceId}' not found in tenant scope.");
                    var status = await _elsa.GetWorkflowStatusAsync(instanceId).ConfigureAwait(false);
                    return Ok(toolCallId, sw, JsonSerializer.Serialize(status));
                }
                case "dispatch":
                {
                    var workflowName = GetString(root, "workflowName");
                    if (string.IsNullOrWhiteSpace(workflowName))
                        return Fail(toolCallId, sw, "workflowName is required for verb 'dispatch'.");

                    // The model writes this dispatch on both paths below (a chat user's turn, and the
                    // orchestrator's own acceptance and escalation turns). Both apply
                    // ModelStartableWorkflows.Check: only listed workflows start, and a dispatch with any
                    // unlisted input is refused whole. A chat turn's check runs in the chat service, so
                    // its refusals are written to the chat audit trail.
                    var repo = (GetString(root, "repo") ?? GetString(root, "repository") ?? string.Empty).Trim();
                    var chatUserId = _ctx.ActingUserId is { } acting && acting != Guid.Empty ? acting : (Guid?)null;
                    var conversationId = ParseChatConversationId(_ctx.CorrelationId);
                    var issueId = GetString(root, "issueId") ?? _ctx.IssueId;

                    // An input that is there but is not an object is refused, never dropped: the
                    // workflow would otherwise start without what the model meant to pass.
                    var rawInput = new Dictionary<string, object>();
                    if (root.TryGetProperty("input", out var inputEl) && inputEl.ValueKind != JsonValueKind.Null)
                    {
                        if (inputEl.ValueKind != JsonValueKind.Object)
                            return await RefuseAsync(toolCallId, sw, chatUserId, conversationId, workflowName, repo, issueId,
                                $"'{workflowName}' was not started: input must be a JSON object of named inputs, not {inputEl.ValueKind.ToString().ToLowerInvariant()}.")
                                .ConfigureAwait(false);
                        foreach (var prop in inputEl.EnumerateObject())
                            rawInput[prop.Name] = prop.Value.Clone();
                    }

                    // Story 39-19 AC2 / D5: chat-originated dispatches MUST flow through
                    // IChatWorkflowInitiationService (authorizer + server-derived initiatedBy + audit).
                    if (chatUserId is { } actingUserId)
                    {
                        if (_chatInitiation is null)
                            return await RefuseAsync(toolCallId, sw, chatUserId, conversationId, workflowName, repo, issueId,
                                "Chat workflow initiation service is not configured; refusing un-authorized chat dispatch.")
                                .ConfigureAwait(false);

                        var initResult = await _chatInitiation.InitiateAsync(
                            new ChatWorkflowInitiationRequest(
                                TenantId: _ctx.TenantId,
                                UserId: actingUserId,
                                WorkflowName: workflowName,
                                RepoFullName: repo,
                                ConversationId: conversationId,
                                TurnId: UuidV7.NewGuid(),
                                Input: rawInput,
                                IssueId: issueId),
                            cancellationToken).ConfigureAwait(false);

                        if (!initResult.Allowed)
                            return Fail(toolCallId, sw, $"Workflow initiation refused: {initResult.RefusalReason}");

                        return Ok(toolCallId, sw, JsonSerializer.Serialize(new
                        {
                            dispatched = true,
                            workflowName,
                            instanceId = initResult.WorkflowInstanceId,
                            initiatedBy = actingUserId.ToString("D"),
                        }));
                    }

                    // The orchestrator's own dispatch: no acting user, so no user-access check. It may
                    // name only a repository its tenant may use (the tenant-boundary fence), and the
                    // server sets the tenant and repository inputs.
                    // Each refusal is recorded (WORKFLOW.START.REFUSED, source orchestrator).
                    var check = ModelStartableWorkflows.Check(workflowName, repo, rawInput);
                    if (!check.Allowed)
                        return await RefuseAsync(toolCallId, sw, null, conversationId, workflowName, repo, issueId, check.Reason!).ConfigureAwait(false);
                    var input = check.Input;
                    if (string.IsNullOrEmpty(repo))
                        return await RefuseAsync(toolCallId, sw, null, conversationId, workflowName, repo, issueId, "repo is required for verb 'dispatch' (owner/name).").ConfigureAwait(false);
                    if (_ctx.TenantId is not { } tid || tid == Guid.Empty)
                        return Fail(toolCallId, sw, "A tenant is required to dispatch a workflow.");
                    if (_repoAuthorizer is null)
                        return await RefuseAsync(toolCallId, sw, null, conversationId, workflowName, repo, issueId, "Repository authorization is not configured; refusing the dispatch.").ConfigureAwait(false);
                    var repoDecision = await _repoAuthorizer.AuthorizeAsync(tid, repo, cancellationToken).ConfigureAwait(false);
                    if (!repoDecision.Allowed)
                        return await RefuseAsync(toolCallId, sw, null, conversationId, workflowName, repo, issueId, $"Dispatch refused: {repoDecision.Reason ?? $"the tenant may not use '{repo}'"}").ConfigureAwait(false);

                    input["tenantId"] = tid.ToString("D");
                    input["repository"] = repo;

                    var instanceId = await _elsa.StartWorkflowAsync(workflowName, input).ConfigureAwait(false);
                    return Ok(toolCallId, sw, JsonSerializer.Serialize(new { dispatched = true, workflowName, instanceId }));
                }
                case "resume":
                {
                    // Story 39-19 AC5 / D8: when acting for a chat user, task completion MUST flow
                    // through Story 39-8's DocumentDecisionSubmissionService with server-derived
                    // decider identity (never a caller/LLM-supplied decider or raw workflow bypass).
                    if (root.TryGetProperty("agentRun", out var agentRun) && agentRun.ValueKind != JsonValueKind.Null)
                        return await AnswerAgentRunAsync(toolCallId, sw, root, agentRun).ConfigureAwait(false);

                    if (_ctx.ActingUserId is { } actingUserId && actingUserId != Guid.Empty)
                    {
                        var sessionRaw = GetString(root, "sessionId");
                        var decisionKind = GetString(root, "decisionKind") ?? GetString(root, "kind");
                        if (!Guid.TryParse(sessionRaw, out var sessionId) || sessionId == Guid.Empty)
                            return Fail(toolCallId, sw, "Chat resume requires a valid decision sessionId and decisionKind (no raw workflow resume backdoor).");

                        if (string.IsNullOrWhiteSpace(decisionKind) || !DocumentDecisionSubmissionService.IsAllowedKind(decisionKind))
                            return Fail(toolCallId, sw, "decisionKind must be one of: accept, request-revision, reject, escalate.");

                        // The repository is the stored request's, never one the model gives. A session the
                        // person may not read is answered as one that does not wait.
                        if (_documentAccess is null || _documents is null || _ctx.TenantId is not { } tenantId
                            || await _documentAccess.DecisionAsync(actingUserId, tenantId, sessionId, _documents, cancellationToken)
                                .ConfigureAwait(false) is not { } subject)
                            return Fail(toolCallId, sw, GateNotWaiting);

                        // An accept typed by the chat agent is the model's words, not the person's
                        // action, and a prompt-injected model could send it on the user channel. No
                        // confirmation step exists that the model cannot fake, so the tool never submits
                        // accept: the person accepts in the UI (the document decision endpoint).
                        if (string.Equals(decisionKind.Trim(), "accept", StringComparison.OrdinalIgnoreCase))
                        {
                            return Ok(toolCallId, sw, JsonSerializer.Serialize(new
                            {
                                submitted = false,
                                status = "needs_person_in_ui",
                                sessionId = sessionId.ToString("D"),
                                message = "Accepting a document needs the person's own action. Ask the user to accept it " +
                                          "in the Tamma UI (the document's decision page); the chat assistant cannot accept for them.",
                            }));
                        }

                        var submission = _decisionSubmission ?? new DocumentDecisionSubmissionService(_elsa);
                        var req = new DocumentDecisionEndpoints.DecisionRequest(
                            Kind: decisionKind,
                            Notes: GetString(root, "notes"),
                            Reason: GetString(root, "reason"),
                            Detail: GetString(root, "detail"),
                            Feedback: GetString(root, "feedback"));

                        // Server-derived decider = actingUserId, channel = User (NEVER read from args!).
                        var res = await submission.SubmitAsync(
                            sessionId,
                            req,
                            _ctx.TenantId,
                            deciderId: actingUserId.ToString("D"),
                            channel: ApprovalChannel.User).ConfigureAwait(false);

                        if (res.GateNotFound)
                            return Fail(toolCallId, sw, GateNotWaiting);

                        // AC5: emit TASK.COMPLETED.SUCCESS (surface: "chat") so every role-holder's inbox clears.
                        if (res.Resumed && _taskAssignment is not null && _ctx.TenantId is { } compTid && compTid != Guid.Empty)
                        {
                            var compTask = new TaskRef(compTid, InitiatorUserId: null, subject.Repository, subject.IssueId, DocumentId: subject.DocumentId);
                            await _taskAssignment.CompleteAsync(
                                compTid, compTask, actingUserId, TaskEvents.SurfaceChat, cancellationToken).ConfigureAwait(false);
                        }

                        return Ok(toolCallId, sw, JsonSerializer.Serialize(new
                        {
                            resumed = res.Resumed,
                            workflowInstanceId = res.WorkflowInstanceId,
                            kind = decisionKind.Trim().ToLowerInvariant(),
                            decider = actingUserId.ToString("D"),
                            channel = ApprovalChannel.User.ToWire(),
                        }));
                    }

                    var instanceId = GetString(root, "instanceId");
                    if (string.IsNullOrWhiteSpace(instanceId))
                        return Fail(toolCallId, sw, "instanceId is required for verb 'resume'.");
                    await _elsa.ResumeWorkflowAsync(instanceId).ConfigureAwait(false);
                    return Ok(toolCallId, sw, JsonSerializer.Serialize(new { resumed = true, instanceId }));
                }
                case "cancel":
                {
                    if (_ctx.ActingUserId is { } actingUid && actingUid != Guid.Empty)
                        return Fail(toolCallId, sw, "Write verb 'cancel' is denied for chat user scope.");

                    var instanceId = GetString(root, "instanceId");
                    if (string.IsNullOrWhiteSpace(instanceId))
                        return Fail(toolCallId, sw, "instanceId is required for verb 'cancel'.");
                    await _elsa.CancelWorkflowAsync(instanceId).ConfigureAwait(false);
                    return Ok(toolCallId, sw, JsonSerializer.Serialize(new { cancelled = true, instanceId }));
                }
                default:
                    return Fail(toolCallId, sw, $"Unsupported verb '{verb}'.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(toolCallId, sw, $"workflow_control failed: {ex.Message}");
        }
    }

    private const string GateNotWaiting = "gate_not_waiting: no document decision is currently suspended for this session.";

    /// <summary>
    /// The answers the agent's question takes from chat. A missing program's skip and
    /// alternative stay on <c>POST /api/adl/agent-run/rerun</c>: against a question they would
    /// re-arm the wait with no answer recorded while the chat says the task went on.
    /// </summary>
    public static readonly IReadOnlySet<string> AgentRunAnswers =
        new HashSet<string>(StringComparer.Ordinal) { "reply", "stop" };

    /// <summary>
    /// A person's answer, given in the main chat, to an agent run that waits on them (port of
    /// tamma-desktop #578: the agent's question). Only for a chat user who is an admin or owner
    /// able to see the repository, the people the question goes to and the ones
    /// <c>POST /api/adl/agent-run/rerun</c> admits: the answerer recorded on
    /// <c>AGENT_RUN.QUESTION.ANSWERED</c> is the acting user, never a value from the arguments,
    /// and the engine folds the caller's tenant into the wait it looks up. The Orchestrator
    /// never answers for a person here.
    /// </summary>
    private async Task<ToolExecutionResult> AnswerAgentRunAsync(
        string toolCallId, Stopwatch sw, JsonElement root, JsonElement agentRun)
    {
        if (_ctx.ActingUserId is not { } actingUserId || actingUserId == Guid.Empty)
            return Fail(toolCallId, sw, "Only a person answers an agent run that waits on them: agentRun needs a chat user.");
        if (_ctx.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return Fail(toolCallId, sw, "agentRun needs the tenant.");
        if (agentRun.ValueKind != JsonValueKind.Object)
            return Fail(toolCallId, sw, "agentRun must be an object {repository, branchName, sessionId}.");

        var repository = GetString(agentRun, "repository")?.Trim();
        var branchName = GetString(agentRun, "branchName")?.Trim();
        var sessionId = GetString(agentRun, "sessionId")?.Trim();
        if (string.IsNullOrEmpty(repository) || string.IsNullOrEmpty(branchName) || string.IsNullOrEmpty(sessionId))
            return Fail(toolCallId, sw, "agentRun needs repository, branchName and sessionId.");

        var answer = GetString(root, "answer")?.Trim().ToLowerInvariant();
        if (answer is null || !AgentRunAnswers.Contains(answer))
            return Fail(toolCallId, sw, "answer must be reply or stop.");
        var note = GetString(root, "note") ?? GetString(root, "notes");
        if (answer is "reply" && (note is null || !note.Any(c => !char.IsControl(c) && !char.IsWhiteSpace(c))))
            return Fail(toolCallId, sw, $"answer '{answer}' needs the person's words in note.");
        if (note is { Length: > AdlEndpoints.MaxRerunNoteChars })
            return Fail(toolCallId, sw, $"note must be at most {AdlEndpoints.MaxRerunNoteChars} characters.");

        // Fail closed: with no audience check, nobody answers from chat.
        if (_audienceResolver is null)
            return Fail(toolCallId, sw, "The task's audience cannot be checked, so the answer is refused.");
        if (!await AgentQuestionAudience.CanAnswerAsync(_audienceResolver, tenantId, repository, actingUserId).ConfigureAwait(false))
            return Fail(toolCallId, sw, "Acting user is not authorized to answer for this repository: an agent's question is answered by an admin or owner who can see it.");

        var result = await _elsa.RerunAgentRunAsync(
            tenantId.ToString("D"), repository, branchName, sessionId, actingUserId.ToString("D"), answer, note).ConfigureAwait(false);
        if (result.GateNotFound)
            return Fail(toolCallId, sw, "run_not_held: no agent run waits for an answer under this repository, branch and session.");

        return Ok(toolCallId, sw, JsonSerializer.Serialize(new
        {
            resumed = result.Resumed,
            workflowInstanceId = result.WorkflowInstanceId,
            answer,
            requestedBy = actingUserId.ToString("D"),
        }));
    }

    /// <summary>
    /// Refuse a dispatch, and record it. On a chat user's turn the refusal goes to the chat audit
    /// trail (<see cref="ChatEvents.WorkflowRefused"/>), as the initiation service does for its own
    /// refusals. On the orchestrator's own turn (no acting user) it is written as
    /// <see cref="Tamma.Api.Endpoints.TenantWorkflowStartEndpoints.StartRefusedEvent"/> with source
    /// <c>orchestrator</c>. A record that can't be written never turns the refusal into an error.
    /// </summary>
    private async Task<ToolExecutionResult> RefuseAsync(string toolCallId, Stopwatch sw, Guid? chatUserId, Guid conversationId,
        string workflowName, string repo, string? issueId, string reason)
    {
        try
        {
            await RecordRefusalAsync(chatUserId, conversationId, workflowName, repo, issueId, reason).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The refusal stands; only its record is lost, which is logged.
            if (_logger is not null)
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(_logger, ex,
                    "The refusal to start {Workflow} could not be recorded; the start is still refused", workflowName);
        }
        return Fail(toolCallId, sw, reason);
    }

    private async Task RecordRefusalAsync(Guid? chatUserId, Guid conversationId, string workflowName, string repo, string? issueId, string reason)
    {
        if (_events is null) return;
        if (chatUserId is null)
        {
            if (_ctx.TenantId is not { } tenant || tenant == Guid.Empty) return;
            var tags = new Dictionary<string, string> { ["tenantId"] = tenant.ToString("D"), ["source"] = "orchestrator" };
            if (!string.IsNullOrWhiteSpace(repo)) tags["repository"] = repo;
            if (!string.IsNullOrWhiteSpace(issueId)) tags["issueId"] = issueId.Trim();
            if (!string.IsNullOrWhiteSpace(_ctx.CorrelationId)) tags["correlationId"] = _ctx.CorrelationId!;
            await _events.AppendAsync(new DomainEvent
            {
                Id = UuidV7.NewGuid(),
                Type = Tamma.Api.Endpoints.TenantWorkflowStartEndpoints.StartRefusedEvent,
                TenantId = tenant,
                Tags = JsonSerializer.Serialize(tags),
                Metadata = """{"workflowVersion":"1.0.0","eventSource":"orchestrator"}""",
                Data = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["definitionId"] = workflowName,
                    ["repository"] = repo,
                    ["reason"] = reason,
                }),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
            return;
        }
        {
            var userId = chatUserId.Value;
            await _events.AppendAsync(ChatWorkflowAudit.Event(
                ChatEvents.WorkflowRefused,
                _ctx.TenantId,
                userId,
                conversationId,
                UuidV7.NewGuid(),
                issueId,
                new Dictionary<string, object?>
                {
                    ["workflowName"] = workflowName,
                    ["repo"] = repo,
                    ["reason"] = reason,
                })).ConfigureAwait(false);
        }
    }

    private static Guid ParseChatConversationId(string? correlationId)
    {
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            const string prefix = "chat:";
            var raw = correlationId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? correlationId[prefix.Length..]
                : correlationId;
            if (Guid.TryParse(raw, out var g) && g != Guid.Empty)
                return g;
        }
        return UuidV7.NewGuid();
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private ToolExecutionResult Ok(string toolCallId, Stopwatch sw, string output) =>
        new(toolCallId, ToolName, true, output, sw.ElapsedMilliseconds);

    private ToolExecutionResult Fail(string toolCallId, Stopwatch sw, string msg) =>
        new(toolCallId, ToolName, false, msg, sw.ElapsedMilliseconds);
}
