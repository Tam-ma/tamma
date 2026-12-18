using System.Text.Json.Serialization;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents;

namespace Tamma.Core.Actions;

/// <summary>
/// The <c>effect:*</c> plane of the Action Catalog (Story 43-2 AC5): every
/// consequential side effect the engine reaches through the mediation seam, plus
/// the four surfaces no route sweep can see (process spawn, MCP, secret reveal)
/// and the two deploy stage transitions. Re-derived from the tree on 2026-07-27:
/// <c>grep 'RequireAuthorization("EngineServiceOnly")' Tamma.Api/Program.cs</c>
/// finds 26 routes of which 17 are MUTATING (the engine group's 5 writes + 12
/// app-level writes); the other 9 are GETs and are not catalogued. 17 + 5
/// non-route members = 22, matching the design's figure — plus Story 41-30's
/// <c>effect:schedule.create|update|delete</c> trio (the scheduled-trigger
/// admin mutations, which ride the ScheduleManage-gated /api/admin routes,
/// not EngineServiceOnly) = 25 — plus Story 44-2's ten NATIVE-tracker
/// mutations (<c>tracker.project.*</c>, <c>tracker.work-item.*</c>,
/// <c>tracker.preferences.*</c>, on the TrackerView/TrackerManage-gated
/// <c>/api</c> routes) = 35 — plus Story 43-8's four MENTORSHIP SESSION
/// LIFECYCLE mutations (<c>mentorship.session.*</c>, the repo's only
/// attribute-routed controller) = 39 — plus Story 43-12's per-target
/// merge/deploy zone-ladder edit: retire the two coarse effects
/// (git.pull-request.merge + deploy.promote-prod, -2) and mint
/// git.merge.{dev,qa,main}, deploy.{dev,qa,staging,prod}, git.checks.bypass,
/// git.webhook.register (+10) = 47.
///
/// <para>
/// LIMITATION (43-2 D9, recorded not hidden): unlike <c>agent-action</c> /
/// <c>document-type</c>, this enum validates only against itself until Story
/// 43-8's route-table reflection harness lands — a new mutating route does not
/// fail any test authored in 43-2/43-3.
/// <b>Closed 2026-07-30</b> for the route-backed members: 21 of them now carry a
/// live <c>.Governs</c>/<c>[Governs]</c> binding whose descriptor <c>SiteKey</c>
/// is checked ordinally against the registered route pattern by
/// <c>GovernedEndpointBindingSweepTests</c>.
/// </para>
/// </summary>
[JsonConverter(typeof(WireEnumJsonConverter<ExternalEffect>))]
public enum ExternalEffect
{
    // ── The engine mediation group's five writes (POST /api/engine/…) ──

    /// <summary><c>POST /api/engine/events</c> — <c>EngineEndpoints.AppendEvents</c> (DCB event append).</summary>
    [Wire("engine.events.append")] EngineEventsAppend,

    /// <summary><c>POST /api/engine/platform-events</c> — <c>EngineEndpoints.AppendPlatformEvents</c>.</summary>
    [Wire("engine.platform-events.append")] EnginePlatformEventsAppend,

    /// <summary><c>POST /api/engine/documents</c> — <c>DocumentEndpoints.PersistFromEngine</c>.</summary>
    [Wire("engine.document.persist")] EngineDocumentPersist,

    /// <summary><c>POST /api/engine/documents/{documentId}/status</c> — <c>DocumentEndpoints.SetStatusFromEngine</c>.</summary>
    [Wire("engine.document.set-status")] EngineDocumentSetStatus,

    /// <summary><c>POST /api/engine/channel/outbox</c> — <c>ChannelEndpoints.EnqueueFromEngine</c>.</summary>
    [Wire("engine.channel-outbox.enqueue")] EngineChannelOutboxEnqueue,

    // ── App-level mutating EngineServiceOnly routes ──

    /// <summary><c>POST /api/v1/llm/call</c> — <c>LlmCallEndpoints.CallLlm</c>. Seam A is observe-only PERMANENTLY (epic decision D1).</summary>
    [Wire("llm.call")] LlmCall,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/branches</c> — <c>GitEndpoints.CreateBranch</c>.</summary>
    [Wire("git.branch.create")] GitBranchCreate,

    /// <summary><c>DELETE /api/v1/git/{owner}/{repo}/branches</c> — <c>GitEndpoints.DeleteBranch</c>.</summary>
    [Wire("git.branch.delete")] GitBranchDelete,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/pull-requests</c> — <c>GitEndpoints.CreatePullRequest</c>.</summary>
    [Wire("git.pull-request.create")] GitPullRequestCreate,

    // ── Story 43-12 — the coarse effect:git.pull-request.merge is RETIRED and
    //    split per PR base branch (43-11 Amendment 3's zone ladder: merge to dev
    //    55 / qa 60 / main 65). The merge route binds all three and a per-request
    //    selector (MergeTargetActionKeySelector) picks by the PR's base, failing
    //    closed to git.merge.main. All three are performed by the ONE method
    //    TammaApiClient.MergePullRequestAsync ([PerformsEffect] × 3). ──

    /// <summary>Merge into the <c>dev</c> trunk — zone level 55.
    /// <c>PUT /api/v1/git/{owner}/{repo}/pull-requests/{n}/merge</c> when the PR base is <c>dev</c>.</summary>
    [Wire("git.merge.dev")] GitMergeDev,

    /// <summary>Merge into the <c>qa</c> trunk — zone level 60.
    /// <c>PUT /api/v1/git/{owner}/{repo}/pull-requests/{n}/merge</c> when the PR base is <c>qa</c>.</summary>
    [Wire("git.merge.qa")] GitMergeQa,

    /// <summary>Merge into <c>main</c> (and the fail-closed default for any other/unreadable base) — zone level 65.
    /// <c>PUT /api/v1/git/{owner}/{repo}/pull-requests/{n}/merge</c>.</summary>
    [Wire("git.merge.main")] GitMergeMain,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/releases</c> — <c>GitEndpoints.CreateRelease</c>.</summary>
    [Wire("git.release.create")] GitReleaseCreate,

    /// <summary>RESERVED (Story 43-12) — bypass the required-status-checks gate on a
    /// merge (zone level 50). NO action in the tree performs it; the key is reserved
    /// before anything does, so the first caller cannot ship ungoverned.</summary>
    [Wire("git.checks.bypass")] GitChecksBypass,

    /// <summary>RESERVED — override a security scan block on a pull request (zone
    /// level 100, the top of the dial). NO action in the tree performs it: the issue
    /// cycle stops at a blocked scan and hands the issue to a person, who overrides by
    /// merging the pull request themselves. The key is in the matrix so the first
    /// automated override cannot ship ungoverned.</summary>
    [Wire("security.scan.override")] SecurityScanOverride,

    /// <summary>RESERVED (Story 43-12) — register a repo webhook, minting a durable
    /// ingress path (zone level 85, "create infrastructure"). Drivers implement
    /// <c>IGitPlatformClient.RegisterWebhookAsync</c> but NO caller exists;
    /// classified DUAL-dormant (admin setup by hand, or an LLM onboarding flow) —
    /// per Story 43-13 the level binds only an LLM path. If the first real caller
    /// turns out to be provisioning plumbing, this row moves to the machinery
    /// inventory in the wiring PR.</summary>
    [Wire("git.webhook.register")] GitWebhookRegister,

    // ── Story 31-13 — PR operations + the formerly-ungoverned issue callbacks ──

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/close</c> — <c>GitEndpoints.ClosePullRequest</c>.</summary>
    [Wire("git.pull-request.close")] GitPullRequestClose,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/reopen</c> — <c>GitEndpoints.ReopenPullRequest</c>.</summary>
    [Wire("git.pull-request.reopen")] GitPullRequestReopen,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/comments</c> — <c>GitEndpoints.PostPullRequestComment</c>.</summary>
    [Wire("git.pull-request.comment")] GitPullRequestComment,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/review-comments</c> — <c>GitEndpoints.PostPullRequestReviewComment</c>.</summary>
    [Wire("git.pull-request.review-comment")] GitPullRequestReviewComment,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/reviewers</c> — <c>GitEndpoints.RequestReviewers</c>.</summary>
    [Wire("git.pull-request.request-reviewers")] GitPullRequestRequestReviewers,

    /// <summary><c>PUT /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/labels</c> — <c>GitEndpoints.SetPullRequestLabels</c>.</summary>
    [Wire("git.pull-request.label")] GitPullRequestLabel,

    /// <summary><c>PUT /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/draft</c> — <c>GitEndpoints.SetPullRequestDraft</c>.</summary>
    [Wire("git.pull-request.set-draft")] GitPullRequestSetDraft,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/sync</c> — <c>GitEndpoints.SyncPullRequestBranch</c>.
    /// branch-sync: merge (or rebase) the base branch into a Tamma PR branch on the platform.</summary>
    [Wire("git.pull-request.sync-branch")] GitPullRequestSyncBranch,
    /// <summary><c>POST /api/v1/git/{owner}/{repo}/pull-requests/{n:int}/review-threads/reply</c> —
    /// <c>GitEndpoints.ReplyToReviewThread</c>. Replies inside a review thread and, when asked,
    /// resolves it (pr-review-feedback).</summary>
    [Wire("git.pull-request.review-reply")] GitPullRequestReviewReply,

    // ── Story 40-1 AC7 — the runner scaffold (install/upgrade the agent runner workflow) ──

    /// <summary><c>POST /api/v1/repos/{owner}/{repo}/runner/install</c> —
    /// <c>RunnerScaffoldEndpoints.Install</c>. Commits the canonical runner set onto
    /// a <c>tamma/runner-*</c> branch and opens a PR (never a direct push to the
    /// default branch).</summary>
    [Wire("git.runner.install")] GitRunnerInstall,

    /// <summary><c>POST /api/v1/git/{owner}/{repo}/project-setup/bootstrap</c> —
    /// <c>ProjectSetupEndpoints.Bootstrap</c>: the project-setup flow opens one pull request with
    /// <c>.tamma/config.json</c> and the agent runner set (never the default branch).</summary>
    [Wire("git.project-setup.bootstrap")] GitProjectSetupBootstrap,

    /// <summary><c>PATCH /api/v1/git/{owner}/{repo}/issues/{n}</c> — <c>GitEndpoints.UpdateIssue</c>.</summary>
    [Wire("git.issue.patch")] GitIssuePatch,

    /// <summary><c>PATCH /api/v1/jira/tickets/{ticketId}</c> — <c>JiraEndpoints.UpdateTicket</c>.</summary>
    [Wire("jira.ticket.patch")] JiraTicketPatch,

    // ── Story 31-13 — the formerly-ungoverned issue callbacks (native/engine issue ops) ──

    /// <summary><c>POST /api/engine/create-issue</c> — <c>EngineEndpoints.CreateIssue</c>.</summary>
    [Wire("git.issue.create")] GitIssueCreate,

    /// <summary><c>POST /api/engine/issue-comment</c> — <c>EngineEndpoints.PostIssueComment</c>.</summary>
    [Wire("git.issue.comment")] GitIssueComment,

    /// <summary><c>POST /api/engine/issue-labels</c> — <c>EngineEndpoints.PostIssueLabels</c>.</summary>
    [Wire("git.issue.labels.set")] GitIssueLabelsSet,

    /// <summary><c>DELETE /api/engine/issue-labels/{repo}/{issueNumber}/{label}</c> — <c>EngineEndpoints.DeleteIssueLabel</c>.</summary>
    [Wire("git.issue.labels.remove")] GitIssueLabelsRemove,

    /// <summary><c>POST /api/v1/ci/{owner}/{repo}/test-runs</c> — <c>CiEndpoints.TriggerTests</c>.</summary>
    [Wire("ci.tests.trigger")] CiTestsTrigger,

    /// <summary><c>POST /api/v1/agent-dispatch/{owner}/{repo}/runs</c> — <c>AgentDispatchEndpoints.TriggerRun</c>.</summary>
    [Wire("agent-dispatch.run")] AgentDispatchRun,

    /// <summary><c>POST /api/v1/notifications/slack</c> — <c>NotificationEndpoints.QueueSlack</c>.</summary>
    [Wire("notify.slack.queue")] NotifySlackQueue,

    /// <summary><c>POST /api/v1/notifications/email</c> — <c>EmailEndpoints.SendEmail</c>.</summary>
    [Wire("notify.email.send")] NotifyEmailSend,

    // ── Surfaces no route sweep can see ──

    /// <summary>MCP tool invocation — ONE COARSE MEMBER, deliberately (epic risk
    /// list): server and tool names arrive in request bodies and are not
    /// enumerable. The C# site is the KB proxy route
    /// <c>POST /api/kb/mcp/tools/invoke</c> (<c>KbEndpoints.InvokeMcpTool</c>);
    /// the invocation it proxies executes inside the intelligence-server sidecar,
    /// so the C# side carries the governable call and no drift signal for the tool
    /// SET. Adding a server, or a tool on an existing server, changes nothing in
    /// the catalog — recorded, not closed.
    /// <para>Corrected 2026-07-29 (review F16): this doc and the descriptor SiteKey
    /// previously named <c>POST /api/kb/mcp/servers/{id}/start|stop</c>, which is
    /// not a route pattern — the alternation matches no registered route, making the
    /// member structurally unbindable by 43-8's ordinal SiteKey↔RawText check. The
    /// server start/stop pair is MCP-server LIFECYCLE, not tool invocation, and has
    /// no catalog member; giving it one is a vocabulary decision, not a repair.</para>
    /// </summary>
    [Wire("mcp.tool.invoke")] McpToolInvoke,

    /// <summary><c>GET /api/v1/secrets/reveal/{token}</c> —
    /// <c>SecretEndpoints.RevealSecret</c>, the PLUMBING credential fetch. This is
    /// MACHINERY (43-11 Amendment 4): the reveal is how an already-authorized
    /// action gets its credential, it can fire many times inside one run, and
    /// deterministic plumbing is never gated. <c>Enforceable=false</c>,
    /// <c>IsMachinery=true</c>. What the dial governs is <see cref="SecretRead"/> —
    /// an LLM reading a secret VALUE into its context — not this fetch.</summary>
    [Wire("secret.reveal")] SecretReveal,

    /// <summary>An LLM reads a secret VALUE into model context (43-11 Amendment 4:
    /// "secret read is ONE action at 90", manage-secrets zone). Distinct from
    /// <see cref="SecretReveal"/>'s plumbing fetch: a value entering a model
    /// transcript can leak, so it is a gated, audited decision. Enforced for real
    /// where an LLM-caller (43-13) reaches the reveal route; best-effort graded in
    /// the tool loop for shell reads. Caller-kind LLM — the dial governs the LLM
    /// only.</summary>
    [Wire("secret.read")] SecretRead,

    /// <summary>OS process spawn inside the tool loop —
    /// <c>ShellExecuteTool</c>'s <c>ProcessStartInfo</c> (also reached by
    /// <c>GitOperationsTool</c>/<c>RunTestsTool</c>, which are separately
    /// catalogued as tools).</summary>
    [Wire("process.spawn")] ProcessSpawn,

    // ── server-access / user-data-access — the access flows' gates ──
    /// <summary>Open a shell session on a server (<c>ServerAccessWorkflow</c>'s gate). The
    /// environment access table decides first; prod is never automatic.</summary>
    [Wire("shell.open")] ShellOpen,

    /// <summary>Use real user data in staging or prod (<c>UserDataAccessWorkflow</c>'s gate).
    /// A person always approves; the gate can only refuse.</summary>
    [Wire("user-data.access")] UserDataAccess,

    // ── Story 43-12 — the coarse effect:deploy.promote-prod is RETIRED and split
    //    per target environment. The environments are local / dev / qa / staging /
    //    prod (local never deploys). The shipped pipeline is dev -> staging -> prod,
    //    so effect:deploy.qa is a RESERVED key (a real catalog row at its zone level,
    //    no performer) until a project adds a qa stage. Seam E gates
    //    effect:deploy.prod where it gated deploy.promote-prod. ──

    /// <summary>Deploy to <c>dev</c> (zone level 70) — the dev stage transition in
    /// <c>Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow</c>.</summary>
    [Wire("deploy.dev")] DeployDev,

    /// <summary>RESERVED — deploy to <c>qa</c> (zone level 75). The pipeline has no qa
    /// stage (dev -> staging -> prod), so no action performs it yet.</summary>
    [Wire("deploy.qa")] DeployQa,

    /// <summary>Deploy to <c>staging</c> (zone level 85) — the staging stage transition in
    /// <c>Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow</c>.</summary>
    [Wire("deploy.staging")] DeployStaging,

    /// <summary>Production promotion stage transition (zone level 90) in
    /// <c>Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow</c> — Seam E gates
    /// this at the prod-approval decision. NOTE (epic risk 8): production deploy is
    /// an LLM tool loop, not a typed activity — gating this effect gates the STAGE
    /// TRANSITION; the deploy itself happens inside the loop under
    /// <c>tool:shell_execute</c>. This limitation must surface in the
    /// <c>deploy-control</c> group description, not only here.</summary>
    [Wire("deploy.prod")] DeployProd,

    /// <summary>Production rollback branch (<c>RollbackProduction</c>) in
    /// <c>Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow</c>. Same
    /// LLM-tool-loop limitation as <see cref="DeployPromoteProd"/>.</summary>
    [Wire("deploy.rollback")] DeployRollback,

    // ── db flow — work on a project's database, gated per target environment like
    //    deploy.*. The work runs in the project's own runner (DbWorkflow); these keys
    //    gate it. local is never gated; an unlabelled environment counts as prod. ──

    /// <summary>Read a project's database (any environment) — <c>Tamma.ElsaServer/Workflows/DbWorkflow</c>.</summary>
    [Wire("db.read")] DbRead,

    /// <summary>Change rows (update / delete) in the <c>dev</c> database — DbWorkflow.</summary>
    [Wire("db.write.dev")] DbWriteDev,

    /// <summary>Change rows in the <c>qa</c> database — DbWorkflow.</summary>
    [Wire("db.write.qa")] DbWriteQa,

    /// <summary>Change rows in the <c>staging</c> database — DbWorkflow.</summary>
    [Wire("db.write.staging")] DbWriteStaging,

    /// <summary>Change rows in the <c>prod</c> database — DbWorkflow.</summary>
    [Wire("db.write.prod")] DbWriteProd,

    /// <summary>Apply migrations to the <c>dev</c> database — DbWorkflow.</summary>
    [Wire("db.migrate.dev")] DbMigrateDev,

    /// <summary>Apply migrations to the <c>qa</c> database — DbWorkflow.</summary>
    [Wire("db.migrate.qa")] DbMigrateQa,

    /// <summary>Apply migrations to the <c>staging</c> database — DbWorkflow.</summary>
    [Wire("db.migrate.staging")] DbMigrateStaging,

    /// <summary>Apply migrations to the <c>prod</c> database — DbWorkflow.</summary>
    [Wire("db.migrate.prod")] DbMigrateProd,

    /// <summary>prod-logging-setup — deploy a new production logging setup (zone level 90).
    /// Seam E gates it in <c>Tamma.ElsaServer/Workflows/ProdLoggingSetupWorkflow</c> after a
    /// person merges the setup pull request; the deploy itself is deployment-pipeline's.</summary>
    [Wire("observability.setup")] ObservabilitySetup,
    /// <summary>Change a project's hosting or config (<c>HostingWorkflow</c>'s gate). A person
    /// always approves the change (the hosting PR merge and the pipeline's stage waits), so
    /// this key can only refuse.</summary>
    [Wire("hosting.change")] HostingChange,

    // ── Story 41-30 — scheduled-trigger admin mutations (the seam's
    //    effect:schedule.* trio; the background actor itself is
    //    automation:tenant-scheduled-trigger-service) ──

    /// <summary><c>POST /api/admin/scheduled-triggers</c> —
    /// <c>ScheduledTriggerEndpoints.Create</c>. Creating a schedule arms a
    /// recurring per-tenant workflow dispatch (run-now shares this member —
    /// it claims a <c>manual:*</c> ledger window on an existing schedule).</summary>
    [Wire("schedule.create")] ScheduleCreate,

    /// <summary><c>PUT /api/admin/scheduled-triggers/{id}</c> —
    /// <c>ScheduledTriggerEndpoints.Update</c> (cron / target / enabled /
    /// input changes, including disable).</summary>
    [Wire("schedule.update")] ScheduleUpdate,

    /// <summary><c>DELETE /api/admin/scheduled-triggers/{id}</c> —
    /// <c>ScheduledTriggerEndpoints.Delete</c>. Deleting a schedule silently
    /// stops a tenant's recurring audit — audited via
    /// <c>SCHEDULE.TRIGGER.CHANGED</c>.</summary>
    [Wire("schedule.delete")] ScheduleDelete,

    // ── Story 44-2 — the NATIVE tracker's ten mutating routes
    //    (TrackerEndpoints). Distinct from git.issue.patch / jira.ticket.patch,
    //    which mutate an EXTERNAL tracker: these write Tamma's own
    //    tenant-schema system of record. All ten sit in the issue-tracking
    //    group (Story 44-2 AC10) and ship at AutonomyDial.Min — nothing gates
    //    them today, and the catalog is behaviour-preserving. ──

    /// <summary><c>POST /api/projects</c> — <c>TrackerEndpoints.CreateProject</c>.
    /// Mints a project and, with it, a FROZEN key prefix every future work-item
    /// key inherits.</summary>
    [Wire("tracker.project.create")] TrackerProjectCreate,

    /// <summary><c>PATCH /api/projects/{projectId}</c> —
    /// <c>TrackerEndpoints.PatchProject</c> (name / description / repository
    /// binding / estimate scale / archive state).</summary>
    [Wire("tracker.project.update")] TrackerProjectUpdate,

    /// <summary><c>DELETE /api/projects/{projectId}</c> —
    /// <c>TrackerEndpoints.DeleteProject</c>. Refused while the project holds
    /// work items (FK RESTRICT → 409), but an empty project's removal is not
    /// recoverable.</summary>
    [Wire("tracker.project.delete")] TrackerProjectDelete,

    /// <summary><c>POST /api/work-items</c> —
    /// <c>TrackerEndpoints.CreateWorkItem</c>. Consumes the project's number
    /// sequence, so a create is never a no-op even when later deleted.</summary>
    [Wire("tracker.work-item.create")] TrackerWorkItemCreate,

    /// <summary><c>PATCH /api/work-items/{id}</c> —
    /// <c>TrackerEndpoints.PatchWorkItem</c> (single-field tri-state patch).</summary>
    [Wire("tracker.work-item.update")] TrackerWorkItemUpdate,

    /// <summary><c>DELETE /api/work-items/{id}</c> —
    /// <c>TrackerEndpoints.DeleteWorkItem</c>. Refused while children exist
    /// (409 naming them); otherwise the row and its relation edges are
    /// gone.</summary>
    [Wire("tracker.work-item.delete")] TrackerWorkItemDelete,

    /// <summary><c>POST /api/work-items/{id}/assign</c> —
    /// <c>TrackerEndpoints.AssignWorkItem</c>. Catalogued separately from the
    /// generic patch because assignment is the axis 39-20's access model will
    /// eventually govern.</summary>
    [Wire("tracker.work-item.assign")] TrackerWorkItemAssign,

    /// <summary><c>POST /api/work-items/{id}/status</c> —
    /// <c>TrackerEndpoints.SetWorkItemStatus</c>. Separate member because a
    /// status move is the transition an admin would most plausibly want to gate
    /// independently of editing a title.</summary>
    [Wire("tracker.work-item.set-status")] TrackerWorkItemSetStatus,

    /// <summary><c>PUT /api/tracker/preferences</c> —
    /// <c>TrackerEndpoints.PutPreferences</c>. In SaaS this row is TENANT-wide
    /// tracker configuration, not a personal setting.</summary>
    [Wire("tracker.preferences.set")] TrackerPreferencesSet,

    /// <summary><c>DELETE /api/tracker/preferences</c> —
    /// <c>TrackerEndpoints.DeletePreferences</c> (falls back to the shipped
    /// defaults).</summary>
    [Wire("tracker.preferences.delete")] TrackerPreferencesDelete,

    // ── Story 43-8 (AC1 step 2, carve-out §A1 #1, closed 2026-07-30) — the
    //    MENTORSHIP SESSION LIFECYCLE. These four are the ONLY attribute-routed
    //    controller actions in the repo (MentorshipController), and they were
    //    baselined `no-catalog-member` when 43-8's harnesses landed because no
    //    member described them.
    //
    //    WHY THEY ARE CATALOGUED NOW, and why that is not "inventing a member to
    //    make a test green" (43-8 D10 forbids exactly that):
    //    POST /api/Mentorship/start does not merely write a row — it dispatches
    //    the Elsa `tamma-autonomous-mentorship` workflow
    //    (MentorshipController.cs:80 → ElsaWorkflowService.StartWorkflowAsync →
    //    POST /elsa/api/workflow-definitions/{name}/execute), i.e. it ARMS an
    //    autonomous, LLM-driven agent run across MentorshipWorkflow's 28 states.
    //    That is a real, executing capability, not a placeholder, and it is the
    //    same KIND of thing as effect:schedule.create (arms a recurring workflow
    //    dispatch) and effect:agent-dispatch.run (triggers an agent run) — both
    //    already catalogued, both reached from a UI rather than by the engine.
    //    Pause/resume/cancel are the controls over that in-flight run.
    //
    //    All four ship at AutonomyDial.Min (behaviour-preserving, epic decision
    //    D1): nothing gates them today and cataloguing them changes no behaviour.

    /// <summary><c>POST /api/Mentorship/start</c> —
    /// <c>MentorshipController.StartMentorship</c>. Mints a mentorship session AND
    /// dispatches the <c>tamma-autonomous-mentorship</c> Elsa workflow: after this
    /// completes, an autonomous agent run is under way.</summary>
    [Wire("mentorship.session.start")] MentorshipSessionStart,

    /// <summary><c>POST /api/Mentorship/sessions/{sessionId}/pause</c> —
    /// <c>MentorshipController.PauseSession</c>. Suspends the running mentorship
    /// workflow; <see cref="MentorshipSessionResume"/> restores it exactly.</summary>
    [Wire("mentorship.session.pause")] MentorshipSessionPause,

    /// <summary><c>POST /api/Mentorship/sessions/{sessionId}/resume</c> —
    /// <c>MentorshipController.ResumeSession</c>. Puts a paused mentorship
    /// workflow back into execution.</summary>
    [Wire("mentorship.session.resume")] MentorshipSessionResume,

    /// <summary><c>POST /api/Mentorship/sessions/{sessionId}/cancel</c> —
    /// <c>MentorshipController.CancelSession</c>. Terminates the mentorship
    /// workflow instance: the in-flight run is abandoned and cannot be
    /// resumed.</summary>
    [Wire("mentorship.session.cancel")] MentorshipSessionCancel,

    // ── Story 43-17 follow-up — the two engine callbacks that had NO OWNER ──
    // Both are live, LLM-reachable /api/engine routes that sat beside four
    // siblings governed by 31-13 while carrying no catalog member and no
    // enforcement. Appended at the END so the existing wire-pin order is
    // untouched.

    /// <summary>Dispatch a CI workflow run on the git platform via the engine
    /// callback <c>POST /api/engine/trigger-ci</c> (GitHub Actions
    /// <c>workflow_dispatch</c> for an arbitrary workflow file).
    ///
    /// <para>DISTINCT from <c>effect:ci.tests.trigger</c>, which is the
    /// <c>/api/v1/ci/...</c> MEDIATION route: an effect binds at exactly one site,
    /// so the engine-callback plane needs its own key. Same effect CLASS, hence the
    /// same level (30).</para></summary>
    [Wire("ci.workflow.dispatch")] CiWorkflowDispatch,

    /// <summary>Run an LLM-driven task via the engine callback
    /// <c>POST /api/engine/execute-task</c> (<c>IExecuteTaskService</c> →
    /// <c>ILlmProxyService</c>).
    ///
    /// <para>This is an LLM invocation that can ENABLE TOOLS (<c>EnableTools</c> on
    /// the request), so it is the model-invocation plane, not a bookkeeping
    /// callback. DISTINCT from <c>effect:llm.call</c>, which is the
    /// <c>/api/v1/llm/call</c> mediation route — same reason as above, and the same
    /// level (20).</para></summary>
    [Wire("llm.task.execute")] LlmTaskExecute,

    // ── Story 43-6 (2026-11-07) — the group-enforce policy write ──
    // Appended at the END so the existing wire-pin order is untouched.

    /// <summary><c>PUT /api/actions/policy/groups/{group}/enforce</c> —
    /// <c>ActionPolicyEndpoints.PutGroupEnforce</c>. Writes the
    /// <c>enforce</c> field on the caller's group-scope assignment row.
    ///
    /// <para>MACHINERY (Story 43-13), so it is never dial-governed: a person
    /// editing autonomy policy must not be gated by that same policy (the
    /// circularity 43-9 D17 names for <c>/decide</c>). It exists so the route
    /// can be BOUND — 43-9's ratchets forbid a new ungoverned mutating route —
    /// and so an admin can still switch it off with <c>enabled=false</c>.</para></summary>
    [Wire("governance.policy.group-enforce.set")] GovernancePolicyGroupEnforceSet,

    // ── Story 43-18 (2026-11-26) — platform action-level override writes ──
    // Appended at the END so the existing wire-pin order is untouched.

    /// <summary><c>PUT /api/admin/actions/levels/{ns}/{key}</c> —
    /// <c>ActionPolicyEndpoints.PutActionLevelOverride</c>. Sets a platform-scope
    /// override for an action's shipped automation level.
    ///
    /// <para>MACHINERY (Story 43-13): platform-owner policy administration is
    /// never dial-governed; bound so 43-9's shrink-only ungoverned-route ratchet
    /// stays intact.</para></summary>
    [Wire("governance.action-level.set")] GovernanceActionLevelSet,

    /// <summary><c>DELETE /api/admin/actions/levels/{ns}/{key}</c> —
    /// <c>ActionPolicyEndpoints.DeleteActionLevelOverride</c>. Removes a
    /// platform-scope level override so the shipped catalog constant applies again.
    ///
    /// <para>MACHINERY (Story 43-13): platform-owner policy administration is
    /// never dial-governed; bound so 43-9's shrink-only ungoverned-route ratchet
    /// stays intact.</para></summary>
    [Wire("governance.action-level.delete")] GovernanceActionLevelDelete,

    // ── Story 44-3 — hierarchy, ranking, and the BacklogOrdering apply seam ──
    // Appended at the END so the existing wire-pin order is untouched.
    // All three carry the `tracker.` wire prefix (selected by
    // TrackerRbacTests.Every_mutating_route_has_a_descriptor) and are born
    // `.Governs`-bound in Program.cs (Story 44-3 AC10/AC11).

    /// <summary><c>POST /api/work-items/{id:guid}/parent</c> —
    /// <c>TrackerEndpoints.SetParent</c>. Reparents a work item inside its
    /// project after validating cycles, max depth, and the Epic kind rule.</summary>
    [Wire("tracker.work-item.reparent")] TrackerWorkItemReparent,

    /// <summary><c>POST /api/work-items/{id:guid}/move</c> —
    /// <c>TrackerEndpoints.MoveWorkItem</c>. Reorders a work item between two
    /// neighbours via a single-row fractional-index rank update.</summary>
    [Wire("tracker.work-item.move")] TrackerWorkItemMove,

    /// <summary><c>POST /api/projects/{projectId:guid}/apply-ordering</c> —
    /// <c>TrackerEndpoints.ApplyOrdering</c>. Applies an accepted
    /// <c>backlog-ordering</c> document to a project's backlog ranks in one
    /// idempotent transaction.</summary>
    [Wire("tracker.backlog.apply-ordering")] TrackerBacklogApplyOrdering,

    // ── Story 44-4 — iterations, commitment, and the SprintPlan apply seam ──
    // Appended at the END so the existing wire-pin order is untouched.
    // All six carry the `tracker.` wire prefix and are born `.Governs`-bound
    // in Program.cs (Story 44-4 AC11/AC12).

    /// <summary><c>POST /api/projects/{projectId:guid}/iterations</c> —
    /// <c>TrackerEndpoints.CreateIteration</c>. Creates a time-boxed iteration
    /// in a project.</summary>
    [Wire("tracker.iteration.create")] TrackerIterationCreate,

    /// <summary><c>PATCH /api/iterations/{id:guid}</c> —
    /// <c>TrackerEndpoints.PatchIteration</c>. Updates an iteration's metadata
    /// or transitions its lifecycle (<c>planned → active → closed</c> with carry-over).</summary>
    [Wire("tracker.iteration.update")] TrackerIterationUpdate,

    /// <summary><c>DELETE /api/iterations/{id:guid}</c> —
    /// <c>TrackerEndpoints.DeleteIteration</c>. Permanently deletes an iteration
    /// (work items survive with <c>IterationId = NULL</c> via FK <c>SET NULL</c>).</summary>
    [Wire("tracker.iteration.delete")] TrackerIterationDelete,

    /// <summary><c>POST /api/iterations/{id:guid}/items</c> —
    /// <c>TrackerEndpoints.CommitIterationItems</c>. Bulk-commits work items
    /// into an iteration.</summary>
    [Wire("tracker.iteration.commit")] TrackerIterationCommit,

    /// <summary><c>DELETE /api/iterations/{id:guid}/items/{workItemId:guid}</c> —
    /// <c>TrackerEndpoints.UncommitIterationItem</c>. Removes a work item from
    /// an iteration (returns it to backlog).</summary>
    [Wire("tracker.iteration.uncommit")] TrackerIterationUncommit,

    /// <summary><c>POST /api/iterations/{id:guid}/apply-plan</c> —
    /// <c>TrackerEndpoints.ApplySprintPlan</c>. Applies an accepted
    /// <c>sprint-plan</c> document's committed items to an iteration in one
    /// idempotent transaction.</summary>
    [Wire("tracker.iteration.apply-plan")] TrackerIterationApplyPlan,

    // ── Story 39-20 — tenant-scoped teams & repository access grants (machinery) ──
    // Appended at the END so the existing wire-pin order is untouched.
    // All 11 are human-operated tenant-admin access-control routes mounted under
    // /api/v1/orgs/{tenantId:guid}/{teams,repos}; born `.Governs`-bound as machinery
    // members (Story 43-13) so 43-9's shrink-only ungoverned-route ratchet stays intact.

    /// <summary><c>POST /api/v1/orgs/{tenantId:guid}/teams</c> — <c>TeamEndpoints.CreateTeam</c>.</summary>
    [Wire("access.team.create")] AccessTeamCreate,

    /// <summary><c>PUT /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid}</c> — <c>TeamEndpoints.UpdateTeam</c>.</summary>
    [Wire("access.team.update")] AccessTeamUpdate,

    /// <summary><c>DELETE /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid}</c> — <c>TeamEndpoints.DeleteTeam</c>.</summary>
    [Wire("access.team.delete")] AccessTeamDelete,

    /// <summary><c>POST /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid}/members</c> — <c>TeamEndpoints.AddMember</c>.</summary>
    [Wire("access.team.member.add")] AccessTeamMemberAdd,

    /// <summary><c>PUT /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid}/members/{userId:guid}</c> — <c>TeamEndpoints.UpdateMemberRole</c>.</summary>
    [Wire("access.team.member.role.update")] AccessTeamMemberRoleUpdate,

    /// <summary><c>DELETE /api/v1/orgs/{tenantId:guid}/teams/{teamId:guid}/members/{userId:guid}</c> — <c>TeamEndpoints.RemoveMember</c>.</summary>
    [Wire("access.team.member.remove")] AccessTeamMemberRemove,

    /// <summary><c>POST /api/v1/orgs/{tenantId:guid}/repos</c> — <c>RepoAccessEndpoints.RegisterRepo</c>.</summary>
    [Wire("access.repo.register")] AccessRepoRegister,

    /// <summary><c>PUT /api/v1/orgs/{tenantId:guid}/repos/{repoId:guid}/visibility</c> — <c>RepoAccessEndpoints.UpdateVisibility</c>.</summary>
    [Wire("access.repo.visibility.update")] AccessRepoVisibilityUpdate,

    /// <summary><c>PUT /api/v1/orgs/{tenantId:guid}/repos/{repoId:guid}/grants</c> — <c>RepoAccessEndpoints.UpsertGrant</c>.</summary>
    [Wire("access.repo.grant.upsert")] AccessRepoGrantUpsert,

    /// <summary><c>DELETE /api/v1/orgs/{tenantId:guid}/repos/{repoId:guid}/grants/{grantId:guid}</c> — <c>RepoAccessEndpoints.RevokeGrantById</c>.</summary>
    [Wire("access.repo.grant.revoke-by-id")] AccessRepoGrantRevokeById,

    /// <summary><c>DELETE /api/v1/orgs/{tenantId:guid}/repos/{repoId:guid}/grants</c> — <c>RepoAccessEndpoints.RevokeGrantByGrantee</c>.</summary>
    [Wire("access.repo.grant.revoke-by-grantee")] AccessRepoGrantRevokeByGrantee,

    // ── Story 39-17 — per-tenant orchestrator agent configuration writes (machinery) ──
    /// <summary><c>PUT /api/orchestrator/config</c> — <c>OrchestratorConfigEndpoints.Upsert</c>.</summary>
    [Wire("orchestrator.config.set")] OrchestratorConfigSet,

    /// <summary><c>DELETE /api/orchestrator/config</c> — <c>OrchestratorConfigEndpoints.Delete</c>.</summary>
    [Wire("orchestrator.config.delete")] OrchestratorConfigDelete,

    // ── Story 34-10 — idempotent pricing backfill admin re-run trigger (machinery) ──
    /// <summary><c>POST /api/admin/pricing/backfill</c> — <c>AdminPricingBackfillEndpoint.Run</c>.</summary>
    [Wire("pricing.backfill.run")] PricingBackfillRun,

    // ── release — start the release workflow on command (machinery) ──
    /// <summary><c>POST /api/releases/start</c> — <c>ReleaseEndpoints.Start</c>.</summary>
    [Wire("release.run.start")] ReleaseRunStart,

    // ── access flows — a person answers an access request (machinery) ──
    /// <summary><c>POST /api/access/requests/{requestId}/decision</c> — <c>AccessEndpoints.Decide</c>.</summary>
    [Wire("access.request.decide")] AccessRequestDecide,
    // ── db flow — a person answers a database step's approval wait (machinery) ──
    /// <summary><c>POST /api/adl/db-approval/resume</c> — <c>AdlEndpoints.ResumeDbApproval</c>.</summary>
    [Wire("db.approval.resume")] DbApprovalResume,
    // ── emergency-rollback (Story 41-31) — a person answers the rollback's approval wait (machinery) ──
    /// <summary><c>POST /api/adl/rollback-approval/resume</c> — <c>RollbackEndpoints.ResumeApproval</c>.</summary>
    [Wire("rollback.approval.resume")] RollbackApprovalResume,
    // ── agent-run re-run — a person re-runs a run held after model_unavailable (machinery) ──
    /// <summary><c>POST /api/adl/agent-run/rerun</c> — <c>AdlEndpoints.RerunAgentRun</c>.</summary>
    [Wire("agent_run.rerun")] AgentRunRerun,

    // ── project-setup flow — a person starts setup and answers its conventions wait (machinery) ──
    /// <summary><c>POST /api/project-setup/start</c> — <c>ProjectSetupEndpoints.Start</c>.</summary>
    [Wire("project.setup.start")] ProjectSetupStart,

    /// <summary><c>POST /api/project-setup/conventions</c> — <c>ProjectSetupEndpoints.AnswerConventions</c>.</summary>
    [Wire("project.setup.conventions")] ProjectSetupConventions,

    // ── runner channel — the runner in a tenant's Actions job opens its live channel (machinery) ──
    /// <summary><c>POST /api/runner/channel/session</c> and the <c>/api/runner/channel</c> socket — <c>RunnerChannelEndpoints</c>.</summary>
    [Wire("runner.channel.open")] RunnerChannelOpen,

    // ── account erasure — a person deletes their own account (machinery) ──
    /// <summary><c>DELETE /api/auth/me</c> — <c>AccountEndpoints.DeleteMe</c>.</summary>
    [Wire("account.self.erase")] AccountSelfErase,

    // ── account self-service — a person edits their own profile / personal API keys (machinery, #438) ──
    /// <summary><c>PATCH /api/auth/me</c> — <c>AccountEndpoints.UpdateMe</c>.</summary>
    [Wire("account.self.profile.update")] AccountSelfProfileUpdate,
    /// <summary><c>POST /api/v1/me/keys</c> — <c>AccountEndpoints.CreateMyApiKey</c>.</summary>
    [Wire("account.self.apikey.create")] AccountSelfApiKeyCreate,
    /// <summary><c>DELETE /api/v1/me/keys/{keyId:guid}</c> — <c>AccountEndpoints.RevokeMyApiKey</c>.</summary>
    [Wire("account.self.apikey.revoke")] AccountSelfApiKeyRevoke,

    // ── compliance — a tenant admin turns prompt/response storage on or off (machinery, #440) ──
    /// <summary><c>PUT /api/v1/compliance/transcripts/policy</c> — <c>TranscriptEndpoints.PutPolicy</c>.</summary>
    [Wire("compliance.transcripts.policy.set")] ComplianceTranscriptPolicySet,

    [Wire("billing.webhook.receive")] BillingWebhookReceive,
    [Wire("billing.webhook.replay")] BillingWebhookReplay,
    [Wire("billing.subscription.checkout")] BillingSubscriptionCheckout,
    [Wire("billing.subscription.change")] BillingSubscriptionChangePlan,
    [Wire("billing.subscription.cancel")] BillingSubscriptionCancel,
    [Wire("billing.subscription.seats")] BillingSubscriptionChangeSeats,

    /// <summary><c>POST /api/workflows/definitions/{definitionId}/start</c> —
    /// <c>TenantWorkflowStartEndpoints.Start</c>. Starts an allowlisted Elsa
    /// workflow for the caller's tenant (machinery).</summary>
    [Wire("workflow.tenant.start")] WorkflowTenantStart,

    /// <summary><c>DELETE /api/actions/approval-memory/{id}</c> —
    /// <c>ActionAuthorizationEndpoints.RemoveApprovalMemory</c>. Stops a person's remembered
    /// answer to a tool approval from answering (port of tamma-desktop #581). MACHINERY, as
    /// for the other policy writes: a person administering approvals is never dial-governed.</summary>
    [Wire("governance.approval-memory.remove")] GovernanceApprovalMemoryRemove,

    /// <summary><c>PUT /api/v1/onboarding/installations/{installationId}/settings</c> —
    /// <c>InstallationSettingsEndpoints.Put</c> (Story 18-4 AC5). A tenant owner/admin sets the
    /// GitHub App installation's default branch, auto-run and trigger labels in the dashboard.
    /// MACHINERY: a person's configuration surface, never dial-governed.</summary>
    [Wire("onboarding.installation-settings.set")] OnboardingInstallationSettingsSet,

    // ── the runner agent's other Claude Code tools, graded like Tamma Desktop's ──
    // (crates/tamma-decide/src/matrix/action-matrix-v2.toml). The runner's agent asks about
    // each call over the run's channel (RunnerToolApprovalHandler); ToolNameAliases maps the
    // tool names here. Every command maps to an action, so none of these tools is turned off.

    /// <summary>The agent reads a public web page (<c>WebFetch</c>). Level 30.</summary>
    [Wire("web.fetch")] WebFetch,

    /// <summary>The agent searches the web (<c>WebSearch</c>). Level 15.</summary>
    [Wire("web.search")] WebSearch,

    /// <summary>The agent starts a subagent (<c>Agent</c>, <c>Task</c>). Level 35. The
    /// subagent's own tool calls are asked about one by one, like the agent's.</summary>
    [Wire("agent.delegate")] AgentDelegate,

    /// <summary>A planning step that only changes the agent's own notes: its to-do and task
    /// lists (<c>TodoWrite</c>, <c>TaskCreate</c>, <c>TaskUpdate</c>, <c>TaskList</c>,
    /// <c>TaskGet</c>) and loading a tool's definition (<c>ToolSearch</c>). Level 5, as for a
    /// file read (Desktop: 1; nothing runs on its own at dial 1 in SaaS).</summary>
    [Wire("agent.analyze")] AgentAnalyze,

    /// <summary>The agent enters or leaves plan mode (<c>EnterPlanMode</c>,
    /// <c>ExitPlanMode</c>). Level 100: a person decides below the top of the dial (Desktop:
    /// always a person; no shipped SaaS action is, 43-11 M6).</summary>
    [Wire("agent.mode.switch")] AgentModeSwitch,

    /// <summary>A command Tamma cannot read: a skill or slash command, whose file's commands
    /// are never seen (<c>Skill</c>, <c>SlashCommand</c>). Level 100, as for a mode switch.</summary>
    [Wire("shell.opaque")] ShellOpaque,

    /// <summary>The agent asks the person a question (<c>AskUserQuestion</c>). Level 100, as
    /// Desktop's 101 (no shipped SaaS action is always a person, 43-11 M6). The dial never
    /// answers it: an approval carries no answer, so the runner's hook sends the question to
    /// the Orchestrator (RunnerAgentQuestionHandler), which routes it to a person by rule
    /// (<c>agent_question</c>) and the task waits for the answer (Desktop #578).</summary>
    [Wire("agent.ask.person")] AgentAskPerson,

    /// <summary>A file write to the files that decide what an agent runs unasked: hooks,
    /// permissions, subagents and skills (<c>.claude/</c> and the other agents' config
    /// folders), MCP server lists (<c>.mcp.json</c>) and Tamma's own config
    /// (<c>.tamma/config.json</c>, which holds the test command). Graded from a file write by its path at the tool-loop gate
    /// (FilePathScreen). Level 100 (Desktop's <c>fs.write.agent_permissions</c>: 101, locked;
    /// no shipped SaaS action is always a person, 43-11 M6).</summary>
    [Wire("fs.write.agent-permissions")] AgentPermissionsWrite,

    /// <summary>A shell command Desktop's shell reader (<c>tamma-shell-reader</c>) graded
    /// above the shell's own level, as a program no more specific SaaS action names (Desktop's
    /// action id is recorded beside it). Its level is the reader's level for the command; the
    /// catalog level (5) is only a floor.</summary>
    [Wire("shell.run")] ShellRun,

    /// <summary>A shell command no shell accepts (an unclosed quote, a missing command around
    /// an operator), as the shell reader reads it. Desktop's level 101: a person decides at
    /// every dial.</summary>
    [Wire("shell.invalid")] ShellInvalid,

    /// <summary>A shell command past what the shell reader reads in one decision (over 256 KB,
    /// nested too deep, too many commands). Desktop's level 101: a person decides at every
    /// dial.</summary>
    [Wire("shell.oversize")] ShellOversize,

    /// <summary>A shell command that reads a file outside the run's folders, as the shell
    /// reader reads it (an unknown value in a read's argument counts: it can name any file).
    /// Level 90, as Desktop.</summary>
    [Wire("fs.read.outside")] FsReadOutside,

    /// <summary><c>POST /api/engine/channel/outbox/acceptance-request</c> —
    /// <c>ChannelEndpoints.EnqueueAcceptanceRequestFromEngine</c>. Asking the Orchestrator for a
    /// decision on a document; the route refuses every other message kind (review of #758 round 2).</summary>
    [Wire("engine.channel-outbox.acceptance-request")] EngineAcceptanceRequestEnqueue,

}

/// <summary><see cref="ExternalEffect"/> wire helper.</summary>
public static class ExternalEffectExtensions
{
    /// <summary>The canonical wire string for <paramref name="effect"/>.</summary>
    public static string ToWire(this ExternalEffect effect) => EnumWire<ExternalEffect>.ToWire(effect);
}
