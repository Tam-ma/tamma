using System.Text.Json;
using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Context;
using Tamma.Activities.Db;
using Tamma.Activities.Policy;
using Tamma.Api.Services.Agents;
using Tamma.Core.Db;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// One flow for every database task on a customer project (definition <c>db</c>): read,
/// update, delete, schema change and migration apply. The database is reachable only from the
/// project's own runner, so every database step is an agent run there (task <c>db-*</c>) with
/// the credential referenced by NAME (<c>TAMMA_DB_*</c> repository secret). Results come back
/// as counts in <c>.tamma/report.json</c>.
///
/// <list type="number">
///   <item>Classify the kind (a schema change is a migration; an unknown kind goes to a
///     person) and the environment (local, dev, qa, staging, prod; anything else is prod).</item>
///   <item>Access check: <see cref="CheckActionGateActivity"/> on <c>effect:db.read</c>,
///     <c>effect:db.write.{env}</c> or <c>effect:db.migrate.{env}</c> (local is never
///     gated). Denied stops the run. Anything but an automated answer (including an
///     unreadable gate) means a person approves before the database changes.</item>
///   <item>Read: <c>developer / query-data</c>, read-only (prod: no user-data columns). The
///     answer is posted on the issue.</item>
///   <item>Update / delete: dry run in a rolled-back transaction → in staging / prod a
///     recent backup must exist, else stop and file a finding → approval when needed → the
///     checked write commits only when the row count equals the dry run's.</item>
///   <item>Migration: <c>developer / write-migration</c> plans and writes up + down on a
///     <c>tamma/</c> branch and tests up, down, up on a throwaway database → the data-loss
///     review (<c>senior_developer / review-migration</c>); a failure or concerns go back to
///     the writer at most twice → pull request, CI, merge approval → apply.</item>
///   <item>Apply: count pending migrations and check the backup → approval when needed →
///     apply with the project's own tool and check the schema.</item>
/// </list>
///
/// <para>Tamma never copies rows itself: the project's own backups are the safety net.
/// Inputs: <c>repository, tenantId, issueNumber, issueTitle, baseBranch, environment, kind,
/// request, credentialName</c>. Outputs: <c>outcome</c> (<see cref="DbOutcome"/>),
/// <c>detail</c>, <c>prNumber</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity), typeof(WaitForDbApprovalActivity) })]
public class DbWorkflow : WorkflowBase
{
    public const string DefinitionId = "db";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Database Task";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Read, change or migrate a project's database from its runner: access check, dry run, backup check, approval, checked write";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var issueTitle = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var environment = builder.WithVariable<string>("Environment", DbEnvironments.Prod).Persisted();
        var kind = builder.WithVariable<string>("Kind", "").Persisted();
        var request = builder.WithVariable<string>("Request", "").Persisted();
        var credentialName = builder.WithVariable<string>("CredentialName", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var sessionSuffix = builder.WithVariable<string>("SessionSuffix", "").Persisted();

        var gateOutcome = builder.WithVariable<string>("GateOutcome", "").Persisted();
        var gateEnforced = builder.WithVariable<bool>("GateEnforced", true).Persisted();
        var gateReason = builder.WithVariable<string>("GateReason", "").Persisted();
        var needsHuman = builder.WithVariable<bool>("NeedsHuman", true).Persisted();
        var approvalStep = builder.WithVariable<string>("ApprovalStep", "").Persisted();
        var decision = builder.WithVariable<string>("Decision", "").Persisted();
        var feedback = builder.WithVariable<string>("Feedback", "").Persisted();
        var approver = builder.WithVariable<string>("Approver", "").Persisted();

        var readOk = builder.WithVariable<bool>("ReadOk", false).Persisted();
        var readReport = builder.WithVariable<string>("ReadReport", "").Persisted();
        var dryOk = builder.WithVariable<bool>("DryRunOk", false).Persisted();
        var dryReport = builder.WithVariable<string>("DryRunReport", "").Persisted();
        var writeOk = builder.WithVariable<bool>("WriteOk", false).Persisted();
        var writeReport = builder.WithVariable<string>("WriteReport", "").Persisted();
        var preOk = builder.WithVariable<bool>("PreflightOk", false).Persisted();
        var preReport = builder.WithVariable<string>("PreflightReport", "").Persisted();
        var applyOk = builder.WithVariable<bool>("ApplyOk", false).Persisted();
        var applyReport = builder.WithVariable<string>("ApplyReport", "").Persisted();
        var migOk = builder.WithVariable<bool>("MigrationOk", false).Persisted();
        var migReport = builder.WithVariable<string>("MigrationReport", "").Persisted();
        var revOk = builder.WithVariable<bool>("ReviewOk", false).Persisted();
        var revReport = builder.WithVariable<string>("ReviewReport", "").Persisted();
        var agentError = builder.WithVariable<string>("AgentError", "").Persisted();
        var attempt = builder.WithVariable<int>("Attempt", 0).Persisted();
        var previousProblem = builder.WithVariable<string>("PreviousProblem", "").Persisted();

        var branchResult = builder.WithVariable<IDictionary<string, object>>("BranchResult", null!).Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var findingResult = builder.WithVariable<IDictionary<string, object>>("FindingResult", null!).Persisted();
        var prResult = builder.WithVariable<IDictionary<string, object>>("PrResult", null!).Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var ciResult = builder.WithVariable<IDictionary<string, object>>("CiResult", null!).Persisted();
        var mergeResult = builder.WithVariable<IDictionary<string, object>>("MergeResult", null!).Persisted();

        var outcome = builder.WithVariable<string>("Outcome", DbOutcome.Failed).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();

        DbDryRunReport? DryRun(ExpressionExecutionContext ctx) => DbWork.ParseDryRun(dryReport.Get(ctx));
        DbPreflightReport? Preflight(ExpressionExecutionContext ctx) => DbWork.ParsePreflight(preReport.Get(ctx));
        DbMigrationReport? Migration(ExpressionExecutionContext ctx) => DbWork.ParseMigration(migReport.Get(ctx));

        // ── Init + classify ───────────────────────────────────────────────
        var init = new SetVariable
        {
            Id = "InitDb",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                issueTitle.Set(ctx, ctx.GetInput<string>("issueTitle") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b.Trim());
                environment.Set(ctx, DbEnvironments.Normalize(ctx.GetInput<string>("environment")));
                kind.Set(ctx, DbKinds.Normalize(ctx.GetInput<string>("kind")));
                request.Set(ctx, (ctx.GetInput<string>("request") ?? "").Trim());
                credentialName.Set(ctx, (ctx.GetInput<string>("credentialName") ?? "").Trim());
                sessionSuffix.Set(ctx, DependencyUpdatesWorkflow.SessionSuffix(ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "").Trim();
            }),
        };
        init.SetDisplayText("Init Inputs");

        EmitDbEventActivity Event(string id, string type, Func<ExpressionExecutionContext, object> data)
        {
            var e = new EmitDbEventActivity
            {
                Id = id,
                Name = $"Emit {type}",
                EventType = new Input<string>(type),
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
                DataJson = new Input<string?>(ctx => JsonSerializer.Serialize(data(ctx))),
            };
            e.SetDisplayText($"Emit {type}");
            return e;
        }

        SetVariable Outcome(string id, string name, string value, Func<ExpressionExecutionContext, string> why)
        {
            var s = new SetVariable
            {
                Id = id,
                Name = name,
                Variable = outcome,
                Value = new Input<object?>(ctx =>
                {
                    detail.Set(ctx, why(ctx));
                    return (object)value;
                }),
            };
            s.SetDisplayText(name);
            return s;
        }

        FlowDecision Decide(string id, string name, Func<ExpressionExecutionContext, bool> predicate)
        {
            var d = new FlowDecision(predicate) { Id = id, Name = name };
            d.SetDisplayText(name);
            return d;
        }

        var emitStarted = Event("EmitDbStarted", DbEvents.Started,
            ctx => new { kind = kind.Get(ctx), environment = environment.Get(ctx) });

        var kindKnown = Decide("DbKindKnown", "Kind Known?", ctx => kind.Get(ctx) != "");
        var setUnknownKind = Outcome("SetDbUnknownKind", "Unknown Kind", DbOutcome.NeedsHuman,
            _ => "the task kind is not read, update, delete, schema-change, migration or apply; a person must say what to do");

        var inputsOk = Decide("DbInputsOk", "Inputs Valid?", ctx => InputsValid(
            repository.Get(ctx), issueNumber.Get(ctx), kind.Get(ctx), environment.Get(ctx), request.Get(ctx), credentialName.Get(ctx)) is null);
        var setInvalid = Outcome("SetDbInvalid", "Invalid Inputs", DbOutcome.Failed,
            ctx => InputsValid(repository.Get(ctx), issueNumber.Get(ctx), kind.Get(ctx), environment.Get(ctx), request.Get(ctx), credentialName.Get(ctx)) ?? "");

        var readConfig = new ReadRepoConventionsActivity
        {
            Id = "ReadDbConfig",
            Name = "Read Repo Config",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Conventions = new Output<string>(conventions),
        };
        readConfig.SetDisplayText("Read Repo Config");

        // ── Access check ──────────────────────────────────────────────────
        var isLocal = Decide("DbIsLocal", "Local (Never Gated)?",
            ctx => DbAccess.GateKey(kind.Get(ctx), environment.Get(ctx)) is null);
        var setLocalRoute = new SetVariable
        {
            Id = "SetDbLocalRoute",
            Name = "Local: No Approval",
            Variable = needsHuman,
            Value = new Input<object?>(_ => (object)false),
        };
        setLocalRoute.SetDisplayText("Local: No Approval");

        var gate = new CheckActionGateActivity
        {
            Id = "CheckDbGate",
            Name = "Check Database Access Gate",
            ActionKey = new Input<string>(ctx => DbAccess.GateKey(kind.Get(ctx), environment.Get(ctx)) ?? ""),
            Operation = new Input<string?>(ctx => $"db:{kind.Get(ctx)}"),
            Target = new Input<string?>(ctx => $"{repository.Get(ctx)}#{environment.Get(ctx)}"),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Output<string?>(gateOutcome),
            Enforced = new Output<bool>(gateEnforced),
            Reason = new Output<string?>(gateReason),
        };
        gate.SetDisplayText("Check Database Access Gate");

        // Only an automated, readable answer skips the person. "unavailable" waits (fail closed).
        // A prod change always waits, whatever the dial says.
        var setGateRoute = new SetVariable
        {
            Id = "SetDbGateRoute",
            Name = "Approval Needed?",
            Variable = needsHuman,
            Value = new Input<object?>(ctx =>
                (object)(!DeploymentPipelineWorkflow.ProductionGateAutomates(gateEnforced.Get(ctx), gateOutcome.Get(ctx))
                    || DbAccess.AlwaysNeedsHuman(kind.Get(ctx) ?? "", environment.Get(ctx) ?? DbEnvironments.Prod))),
        };
        setGateRoute.SetDisplayText("Approval Needed?");

        var setDenied = Outcome("SetDbDenied", "Access Denied", DbOutcome.Denied, ctx =>
            $"the access table refused {DbAccess.GateKey(kind.Get(ctx), environment.Get(ctx))}"
            + (string.IsNullOrWhiteSpace(gateReason.Get(ctx)) ? "" : $" ({gateReason.Get(ctx).Trim()})"));
        var emitDenied = Event("EmitDbAccessDenied", DbEvents.AccessDenied,
            ctx => new { kind = kind.Get(ctx), environment = environment.Get(ctx), reason = gateReason.Get(ctx) });

        var isRead = Decide("DbIsRead", "Read?", ctx => kind.Get(ctx) == DbKinds.Read);
        var isWrite = Decide("DbIsWrite", "Update Or Delete?", ctx => DbKinds.IsWrite(kind.Get(ctx)));
        var isApply = Decide("DbIsApply", "Apply Only?", ctx => kind.Get(ctx) == DbKinds.Apply);

        // ── Agent runs ────────────────────────────────────────────────────
        WaitForAgentRunActivity AgentRun(string id, string name, string task, string role, string action,
            Func<ExpressionExecutionContext, string> plan, Variable<bool> ok, Variable<string> report,
            Func<ExpressionExecutionContext, string> branch, Func<ExpressionExecutionContext, string?> workflowRef)
        {
            var run = new WaitForAgentRunActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                BranchName = new Input<string>(ctx => branch(ctx)),
                WorkflowRef = new Input<string?>(ctx => workflowRef(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx)),
                Task = new Input<string>(task),
                Role = new Input<string?>(role),
                Action = new Input<string?>(action),
                PlanJson = new Input<string>(ctx => plan(ctx)),
                SessionId = new Input<string>(ctx => $"db-{issueNumber.Get(ctx)}-{task}-{attempt.Get(ctx)}-{sessionSuffix.Get(ctx)}"),
                AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
                TimeoutMinutes = new Input<int>(30),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Success = new Output<bool>(ok),
                ErrorMessage = new Output<string?>(agentError),
                ReportJson = new Output<string?>(report),
            };
            run.SetDisplayText(name);
            return run;
        }

        // Database steps run on the base branch's runner and change no file.
        WaitForAgentRunActivity DbStep(string id, string name, string task, string step,
            Variable<bool> ok, Variable<string> report, Func<ExpressionExecutionContext, (string? Statement, int Expected)>? write = null)
            => AgentRun(id, name, task, AgentRole.Developer.ToWire(), AgentAction.QueryData.ToWire(),
                ctx =>
                {
                    var (statement, expected) = write?.Invoke(ctx) ?? (null, 0);
                    return DbWork.StepPlanJson(step, kind.Get(ctx), environment.Get(ctx), credentialName.Get(ctx),
                        request.Get(ctx), statement, expected);
                },
                ok, report, ctx => baseBranch.Get(ctx), ctx => baseBranch.Get(ctx));

        // ── Read ──────────────────────────────────────────────────────────
        var readNeedsHuman = Decide("DbReadNeedsHuman", "Read Needs Approval?", ctx => needsHuman.Get(ctx));
        var setApproveRead = SetStep("SetDbApproveRead", DbWork.StepRead, approvalStep);
        var readRun = DbStep("DbRead", "Read (agent run)", DbWork.ReadTask, DbWork.StepRead, readOk, readReport);
        var readValid = Decide("DbReadValid", "Read Report Readable?",
            ctx => readOk.Get(ctx) && DbWork.ParseRead(readReport.Get(ctx)) is not null);
        var postAnswer = IssueComment("DbPostReadAnswer", "Post The Answer On The Issue", repository, issueNumber, tenantId,
            ctx => $"**Database read ({environment.Get(ctx)})** — {DbWork.ParseRead(readReport.Get(ctx))?.RowCount ?? 0} row(s).\n\n{DbWork.ParseRead(readReport.Get(ctx))?.Answer}");
        var emitReadOk = Event("EmitDbReadSuccess", DbEvents.ReadSucceeded,
            ctx => new { environment = environment.Get(ctx), rowCount = DbWork.ParseRead(readReport.Get(ctx))?.RowCount ?? 0 });
        // The answer goes on the issue only; the run's detail (and DB.TASK.COMPLETED) holds the count.
        var setReadDone = Outcome("SetDbReadDone", "Read Done", DbOutcome.Done,
            ctx => $"read {DbWork.ParseRead(readReport.Get(ctx))?.RowCount ?? 0} row(s) in {environment.Get(ctx)}; the answer is on the issue");
        var setReadFailed = Outcome("SetDbReadFailed", "Read Failed", DbOutcome.Failed,
            ctx => DbWork.DescribeRunFailure("read", agentError.Get(ctx)));
        var emitReadFailed = Event("EmitDbReadFailed", DbEvents.ReadFailed, ctx => new { detail = detail.Get(ctx) });

        // ── Update / delete ───────────────────────────────────────────────
        var dryRun = DbStep("DbDryRun", "Dry Run, Rolled Back (agent run)", DbWork.DryRunTask, DbWork.StepDryRun, dryOk, dryReport);
        var dryValid = Decide("DbDryRunValid", "Dry Run Report Readable?", ctx => dryOk.Get(ctx) && DryRun(ctx) is not null);
        var emitDryRun = Event("EmitDbDryRun", DbEvents.WriteDryRun, ctx => new
        {
            environment = environment.Get(ctx),
            rowsAffected = DryRun(ctx)?.RowsAffected ?? 0,
            tables = DryRun(ctx)?.Tables.Count ?? 0,
            backupFound = DryRun(ctx)?.Backup.Found ?? false,
        });
        var setDryFailed = Outcome("SetDbDryRunFailed", "Dry Run Failed", DbOutcome.Failed,
            ctx => DbWork.DescribeRunFailure("dry run", agentError.Get(ctx)));
        var writeBackupOk = Decide("DbWriteBackupOk", "Recent Backup?",
            ctx => DbWork.BackupOk(environment.Get(ctx), DryRun(ctx)?.Backup, DateTimeOffset.UtcNow));
        var writeNeedsHuman = Decide("DbWriteNeedsHuman", "Write Needs Approval?", ctx => needsHuman.Get(ctx));
        var setApproveWrite = SetStep("SetDbApproveWrite", DbWork.StepWrite, approvalStep);
        var writeRun = DbStep("DbWrite", "Checked Write (agent run)", DbWork.WriteTask, DbWork.StepWrite, writeOk, writeReport,
            ctx => (DryRun(ctx)?.Statement, DryRun(ctx)?.RowsAffected ?? 0));
        var writeChecked = Decide("DbWriteChecked", "Committed With The Dry-Run Count?",
            ctx => writeOk.Get(ctx) && DbWork.WriteMatches(DryRun(ctx), DbWork.ParseWrite(writeReport.Get(ctx))));
        var emitWriteOk = Event("EmitDbWriteSuccess", DbEvents.WriteSucceeded, ctx => new
        {
            environment = environment.Get(ctx),
            rowsAffected = DbWork.ParseWrite(writeReport.Get(ctx))?.RowsAffected ?? 0,
        });
        var setWriteDone = Outcome("SetDbWriteDone", "Write Done", DbOutcome.Done,
            ctx => $"{DbWork.ParseWrite(writeReport.Get(ctx))?.RowsAffected ?? 0} row(s) changed in {environment.Get(ctx)}, as the dry run counted");
        var setWriteFailed = Outcome("SetDbWriteFailed", "Write Not Committed", DbOutcome.Failed, ctx =>
            DbWork.ParseWrite(writeReport.Get(ctx)) is { } w
                ? $"the write was rolled back: it changed {w.RowsAffected} row(s), the dry run counted {DryRun(ctx)?.RowsAffected ?? 0}"
                : DbWork.DescribeRunFailure("write", agentError.Get(ctx)));
        // A write run that never reported may or may not have committed: a person checks.
        var setWriteUnknown = Outcome("SetDbWriteUnknown", "Write State Unknown", DbOutcome.NeedsHuman,
            ctx => $"the write run did not report back ({agentError.Get(ctx)}); check whether it committed");
        var emitWriteFailed = Event("EmitDbWriteFailed", DbEvents.WriteFailed, ctx => new
        {
            environment = environment.Get(ctx),
            expected = DryRun(ctx)?.RowsAffected ?? 0,
            rowsAffected = DbWork.ParseWrite(writeReport.Get(ctx))?.RowsAffected ?? 0,
            detail = detail.Get(ctx),
        });

        // ── Missing backup (staging / prod) → a finding, and stop ─────────
        var fileFinding = new DispatchWorkflow
        {
            Id = "DbFileBackupFinding",
            Name = "File Missing-Backup Finding (create-issues)",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx =>
            {
                var backup = kind.Get(ctx) == DbKinds.Apply || kind.Get(ctx) == DbKinds.Migration
                    ? Preflight(ctx)?.Backup : DryRun(ctx)?.Backup;
                var (title, body) = DbWork.BackupFinding(environment.Get(ctx), issueNumber.Get(ctx), backup);
                return new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["issuesJson"] = JsonSerializer.Serialize(new[] { new { title, body, labels = new[] { DbWork.BackupFindingLabel } } }),
                    ["tenantId"] = tenantId.Get(ctx),
                };
            }),
            WaitForCompletion = new(true),
            Result = new(findingResult),
        };
        fileFinding.SetDisplayText("File Missing-Backup Finding (create-issues)");
        var emitBackupMissing = Event("EmitDbBackupMissing", DbEvents.BackupMissing, ctx => new
        {
            environment = environment.Get(ctx),
            findingFiled = ReadFlag(findingResult.Get(ctx), "success"),
        });
        var setNoBackup = Outcome("SetDbNoBackup", "No Recent Backup", DbOutcome.NoBackup, ctx =>
            $"{environment.Get(ctx)} has no backup from the last 24 hours; nothing was changed"
            + (ReadFlag(findingResult.Get(ctx), "success") ? " and a finding was filed" : " and the finding could not be filed"));

        // ── Approval (shared by read, write and apply) ────────────────────
        var askOnIssue = IssueComment("DbAskApproval", "Ask For Approval On The Issue", repository, issueNumber, tenantId,
            ctx => DbWork.ApprovalComment(approvalStep.Get(ctx), environment.Get(ctx), repository.Get(ctx), issueNumber.Get(ctx),
                sessionSuffix.Get(ctx), DryRun(ctx), Preflight(ctx)));
        var setAskFailed = Outcome("SetDbAskFailed", "Could Not Ask For Approval", DbOutcome.Failed,
            _ => "the approval request could not be posted on the issue, so nobody would see it");
        var emitApprovalRequested = Event("EmitDbApprovalRequested", DbEvents.ApprovalRequested, ctx => new
        {
            step = approvalStep.Get(ctx),
            environment = environment.Get(ctx),
            gate = gateOutcome.Get(ctx),
        });
        var wait = new WaitForDbApprovalActivity
        {
            Id = "DbWaitApproval",
            Name = "Wait For A Person (approve | reject)",
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            ApprovalId = new Input<string?>(ctx => sessionSuffix.Get(ctx)),
            Decision = new Output<string?>(decision),
            Feedback = new Output<string?>(feedback),
            Approver = new Output<string?>(approver),
        };
        wait.SetDisplayText("Wait For A Person (approve | reject)");
        var emitApproved = Event("EmitDbApproved", DbEvents.Approved,
            ctx => new { step = approvalStep.Get(ctx), environment = environment.Get(ctx), approver = approver.Get(ctx) });
        var emitRejected = Event("EmitDbRejected", DbEvents.Rejected,
            ctx => new { step = approvalStep.Get(ctx), environment = environment.Get(ctx), approver = approver.Get(ctx) });
        var setRejected = Outcome("SetDbRejected", "Rejected", DbOutcome.Rejected,
            ctx => $"{approver.Get(ctx)} rejected the {approvalStep.Get(ctx)} step" + (string.IsNullOrWhiteSpace(feedback.Get(ctx)) ? "" : $": {feedback.Get(ctx)}"));
        var setBadDecision = Outcome("SetDbBadDecision", "Unclear Decision", DbOutcome.NeedsHuman,
            _ => "the approval answer was neither approve nor reject; nothing was changed");
        var approvedRead = Decide("DbApprovedRead", "Approved A Read?", ctx => approvalStep.Get(ctx) == DbWork.StepRead);
        var approvedWrite = Decide("DbApprovedWrite", "Approved A Write?", ctx => approvalStep.Get(ctx) == DbWork.StepWrite);
        // The wait has no time limit, so the backup is checked again when the answer arrives.
        var writeStillBacked = Decide("DbWriteStillBacked", "Backup Still Recent?",
            ctx => DbWork.BackupOk(environment.Get(ctx) ?? DbEnvironments.Prod, DryRun(ctx)?.Backup, DateTimeOffset.UtcNow));
        var applyStillBacked = Decide("DbApplyStillBacked", "Backup Still Recent?",
            ctx => DbWork.BackupOk(environment.Get(ctx) ?? DbEnvironments.Prod, Preflight(ctx)?.Backup, DateTimeOffset.UtcNow));

        // ── Migration: write, test, review, PR, merge ─────────────────────
        var createBranch = new DispatchWorkflow
        {
            Id = "DbBranch",
            Name = "Create Or Reuse Branch (branch-creation)",
            WorkflowDefinitionId = new("branch-creation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = issueTitle.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["conflictStrategy"] = "reuse",
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(branchResult),
        };
        createBranch.SetDisplayText("Create Or Reuse Branch (branch-creation)");
        var branchOk = Decide("DbBranchOk", "Branch Ready?", ctx =>
        {
            var name = ReadString(branchResult.Get(ctx), "branchName");
            branchName.Set(ctx, name);
            return ReadFlag(branchResult.Get(ctx), "success") && !string.IsNullOrWhiteSpace(name);
        });
        var setBranchFailed = Outcome("SetDbBranchFailed", "Branch Failed", DbOutcome.Failed,
            ctx => $"the migration branch could not be created: {ReadString(branchResult.Get(ctx), "exitReason")}");

        var writeMigration = AgentRun("DbWriteMigration", "Plan, Write And Round-Trip The Migration (agent run)",
            DbWork.WriteMigrationTask, AgentRole.Developer.ToWire(), AgentAction.WriteMigration.ToWire(),
            ctx => DbWork.MigrationPlanJson(request.Get(ctx), environment.Get(ctx), baseBranch.Get(ctx), attempt.Get(ctx), previousProblem.Get(ctx)),
            migOk, migReport, ctx => branchName.Get(ctx), _ => null);
        var migValid = Decide("DbMigrationValid", "Migration Report Readable?", ctx => migOk.Get(ctx) && Migration(ctx) is not null);
        var emitPlanned = Event("EmitDbMigrationPlanned", DbEvents.MigrationPlanned, ctx => new
        {
            attempt = attempt.Get(ctx),
            files = Migration(ctx)?.Files.Count ?? 0,
            dataLoss = Migration(ctx)?.DataLoss ?? true,
        });
        var roundTripOk = Decide("DbRoundTripOk", "Up, Down, Up Passed?", ctx => Migration(ctx)?.RoundTripPassed == true);
        var emitTested = Event("EmitDbMigrationTested", DbEvents.MigrationTested, ctx => new { attempt = attempt.Get(ctx) });
        var retryAfterTest = Decide("DbRetryAfterTest", "Retry The Writer?", ctx => attempt.Get(ctx) < DbWork.MaxMigrationRetries);
        var bumpAfterTest = Bump("DbBumpAfterTest", attempt, previousProblem,
            ctx => $"The round trip (up, down, up) failed: {Migration(ctx)?.Detail}");
        var setTestExhausted = Outcome("SetDbTestExhausted", "Round Trip Keeps Failing", DbOutcome.NeedsHuman,
            ctx => $"the migration failed its round trip {attempt.Get(ctx) + 1} times: {Migration(ctx)?.Detail}");
        var setMigFailed = Outcome("SetDbMigrationRunFailed", "Migration Run Failed", DbOutcome.Failed,
            ctx => DbWork.DescribeRunFailure("write-migration", agentError.Get(ctx)));

        var reviewMigration = AgentRun("DbReviewMigration", "Data-Loss Review (agent run)",
            DbWork.ReviewMigrationTask, AgentRole.SeniorDeveloper.ToWire(), AgentAction.ReviewMigration.ToWire(),
            ctx => DbWork.ReviewPlanJson(request.Get(ctx), baseBranch.Get(ctx), branchName.Get(ctx), Migration(ctx)),
            revOk, revReport, ctx => branchName.Get(ctx), ctx => baseBranch.Get(ctx));
        var revValid = Decide("DbReviewValid", "Review Report Readable?",
            ctx => revOk.Get(ctx) && DbWork.ParseReview(revReport.Get(ctx)) is not null);
        var revApproved = Decide("DbReviewApproved", "No Data-Loss Concerns?",
            ctx => DbWork.ParseReview(revReport.Get(ctx))?.Approved == true);
        var emitReviewed = Event("EmitDbMigrationReviewed", DbEvents.MigrationReviewed, ctx => new { attempt = attempt.Get(ctx) });
        var retryAfterReview = Decide("DbRetryAfterReview", "Retry The Writer?", ctx => attempt.Get(ctx) < DbWork.MaxMigrationRetries);
        var bumpAfterReview = Bump("DbBumpAfterReview", attempt, previousProblem,
            ctx => "The data-loss review raised concerns: " + string.Join("; ", DbWork.ParseReview(revReport.Get(ctx))?.Concerns ?? []));
        var setReviewExhausted = Outcome("SetDbReviewExhausted", "Review Concerns Remain", DbOutcome.NeedsHuman,
            ctx => "the data-loss review still has concerns: " + string.Join("; ", DbWork.ParseReview(revReport.Get(ctx))?.Concerns ?? []));
        var setReviewFailed = Outcome("SetDbReviewRunFailed", "Review Run Failed", DbOutcome.Failed,
            ctx => DbWork.DescribeRunFailure("review-migration", agentError.Get(ctx)));

        var openPr = new DispatchWorkflow
        {
            Id = "DbPullRequest",
            Name = "Open Pull Request (pull-request)",
            WorkflowDefinitionId = new("pull-request"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = issueTitle.Get(ctx),
                ["planJson"] = DbWork.MigrationPlanJson(request.Get(ctx), environment.Get(ctx), baseBranch.Get(ctx), attempt.Get(ctx), null),
                ["issueLabelsJson"] = "[]",
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(prResult),
        };
        openPr.SetDisplayText("Open Pull Request (pull-request)");
        var prOk = Decide("DbPrOk", "Pull Request Open?", ctx =>
        {
            prNumber.Set(ctx, ReadInt(prResult.Get(ctx), "prNumber"));
            prUrl.Set(ctx, ReadString(prResult.Get(ctx), "prUrl"));
            return ReadFlag(prResult.Get(ctx), "success") && prNumber.Get(ctx) > 0;
        });
        var setPrFailed = Outcome("SetDbPrFailed", "Pull Request Failed", DbOutcome.Failed,
            ctx => $"the migration pull request could not be opened: {ReadString(prResult.Get(ctx), "errorCode")}");
        var ci = new DispatchWorkflow
        {
            Id = "DbCi",
            Name = "CI (ci-with-debug-retry, no retries)",
            WorkflowDefinitionId = new("ci-with-debug-retry"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["maxRetries"] = 0,
            }),
            WaitForCompletion = new(true),
            Result = new(ciResult),
        };
        ci.SetDisplayText("CI (ci-with-debug-retry, no retries)");
        var ciOk = Decide("DbCiOk", "CI Passed?", ctx => ReadFlag(ciResult.Get(ctx), "passed"));
        var setCiFailed = Outcome("SetDbCiFailed", "CI Failed", DbOutcome.NeedsHuman,
            ctx => $"CI failed on the migration pull request: {ReadString(ciResult.Get(ctx), "errorMessage")}");
        var mergeGate = new DispatchWorkflow
        {
            Id = "DbMergeApproval",
            Name = "Merge Approval (human)",
            WorkflowDefinitionId = new("merge-approval"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                // The migration still has to be applied; the caller closes the issue.
                ["closeAssociatedIssue"] = false,
            }),
            WaitForCompletion = new(true),
            Result = new(mergeResult),
        };
        mergeGate.SetDisplayText("Merge Approval (human)");
        var merged = Decide("DbMerged", "Merged?", ctx => ReadString(mergeResult.Get(ctx), "outcome") == "merge");
        var mergeRejected = Decide("DbMergeRejected", "Rejected?", ctx => ReadString(mergeResult.Get(ctx), "outcome") == "reject");
        var closePr = new ClosePullRequestActivity
        {
            Id = "DbClosePr",
            Name = "Close Rejected Pull Request",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        closePr.SetDisplayText("Close Rejected Pull Request");
        var setPrRejected = Outcome("SetDbPrRejected", "Migration Rejected", DbOutcome.Rejected,
            _ => "a person rejected the migration pull request; it was closed");
        var setCloseFailed = Outcome("SetDbCloseFailed", "Rejected, Close Failed", DbOutcome.NeedsHuman,
            _ => "a person rejected the migration pull request but it could not be closed; close it by hand");
        var setMergeOther = Outcome("SetDbMergeOther", "Merge Gate Needs A Person", DbOutcome.NeedsHuman,
            ctx => $"the merge gate ended with '{ReadString(mergeResult.Get(ctx), "outcome")}'");

        // ── Apply (after a merge, or kind=apply) ──────────────────────────
        var preflight = DbStep("DbPreflight", "Count Pending Migrations And Check Backup (agent run)",
            DbWork.DryRunTask, DbWork.StepPreflight, preOk, preReport);
        var preValid = Decide("DbPreflightValid", "Preflight Report Readable?", ctx => preOk.Get(ctx) && Preflight(ctx) is not null);
        var setPreFailed = Outcome("SetDbPreflightFailed", "Preflight Failed", DbOutcome.Failed,
            ctx => DbWork.DescribeRunFailure("apply preflight", agentError.Get(ctx)));
        var anyPending = Decide("DbAnyPending", "Pending Migrations?", ctx => Preflight(ctx)?.Pending > 0);
        var setNothingPending = Outcome("SetDbNothingPending", "Nothing To Apply", DbOutcome.Done,
            ctx => $"{environment.Get(ctx)} has no pending migrations");
        var applyBackupOk = Decide("DbApplyBackupOk", "Recent Backup?",
            ctx => DbWork.BackupOk(environment.Get(ctx), Preflight(ctx)?.Backup, DateTimeOffset.UtcNow));
        var applyNeedsHuman = Decide("DbApplyNeedsHuman", "Apply Needs Approval?", ctx => needsHuman.Get(ctx));
        var setApproveApply = SetStep("SetDbApproveApply", DbWork.StepApply, approvalStep);
        // The apply carries the preflight's count: the agent stops if more migrations are pending now.
        var applyRun = DbStep("DbApply", "Apply And Check The Schema (agent run)", DbWork.ApplyTask, DbWork.StepApply, applyOk, applyReport,
            ctx => ((string?)null, Preflight(ctx)?.Pending ?? 0));
        var applied = Decide("DbApplied", "Applied What Was Counted, Schema Matches?", ctx =>
            applyOk.Get(ctx) && DbWork.ApplyMatches(Preflight(ctx), DbWork.ParseApply(applyReport.Get(ctx))));
        var emitApplied = Event("EmitDbMigrationApplied", DbEvents.MigrationApplied, ctx => new
        {
            environment = environment.Get(ctx),
            applied = DbWork.ParseApply(applyReport.Get(ctx))?.Applied ?? 0,
        });
        var setApplyDone = Outcome("SetDbApplyDone", "Applied", DbOutcome.Done,
            ctx => $"{DbWork.ParseApply(applyReport.Get(ctx))?.Applied ?? 0} migration(s) applied to {environment.Get(ctx)}; the schema matches");
        var setApplyFailed = Outcome("SetDbApplyFailed", "Apply Failed", DbOutcome.Failed, ctx =>
            DbWork.ParseApply(applyReport.Get(ctx)) is { } a
                ? $"the migration did not apply cleanly ({(a.RolledBack ? "rolled back" : "NOT rolled back")}): {a.Detail}"
                : DbWork.DescribeRunFailure("apply", agentError.Get(ctx)));

        var emitMigFailed = Event("EmitDbMigrationFailed", DbEvents.MigrationFailed, ctx => new
        {
            environment = environment.Get(ctx),
            attempt = attempt.Get(ctx),
            detail = detail.Get(ctx),
        });

        // ── End ──────────────────────────────────────────────────────────
        var emitCompleted = Event("EmitDbCompleted", DbEvents.Completed, ctx => new
        {
            kind = kind.Get(ctx),
            environment = environment.Get(ctx),
            outcome = outcome.Get(ctx),
            detail = detail.Get(ctx),
        });
        var outputs = new Sequence
        {
            Id = "SetDbOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetDbOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Set Outcome"),
                WithLabel(new SetOutput { Id = "SetDbDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
                WithLabel(new SetOutput { Id = "SetDbPrNumber", OutputName = new("prNumber"), OutputValue = new(ctx => (object)prNumber.Get(ctx)) }, "Set PR Number"),
            },
        };
        outputs.SetDisplayText("Set Outputs");
        var finish = new Finish { Id = "FinishDb", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "DbFlowchart",
            Start = init,
            Activities =
            {
                init, emitStarted, kindKnown, setUnknownKind, inputsOk, setInvalid, readConfig,
                isLocal, setLocalRoute, gate, setGateRoute, setDenied, emitDenied, isRead, isWrite, isApply,
                readNeedsHuman, setApproveRead, readRun, readValid, postAnswer, emitReadOk, setReadDone, setReadFailed, emitReadFailed,
                dryRun, dryValid, emitDryRun, setDryFailed, writeBackupOk, writeNeedsHuman, setApproveWrite, writeRun, writeChecked,
                emitWriteOk, setWriteDone, setWriteFailed, setWriteUnknown, emitWriteFailed,
                fileFinding, emitBackupMissing, setNoBackup,
                askOnIssue, setAskFailed, emitApprovalRequested, wait, emitApproved, emitRejected, setRejected, setBadDecision,
                approvedRead, approvedWrite,
                createBranch, branchOk, setBranchFailed, writeMigration, migValid, emitPlanned, roundTripOk, emitTested,
                retryAfterTest, bumpAfterTest, setTestExhausted, setMigFailed,
                reviewMigration, revValid, revApproved, emitReviewed, retryAfterReview, bumpAfterReview, setReviewExhausted, setReviewFailed,
                openPr, prOk, setPrFailed, ci, ciOk, setCiFailed, mergeGate, merged, mergeRejected, closePr, setPrRejected, setCloseFailed, setMergeOther,
                preflight, preValid, setPreFailed, anyPending, setNothingPending, applyBackupOk, applyNeedsHuman, setApproveApply,
                writeStillBacked, applyStillBacked,
                applyRun, applied, emitApplied, setApplyDone, setApplyFailed, emitMigFailed,
                emitCompleted, outputs, finish,
            },
            Connections =
            {
                Connect(init, emitStarted),
                Connect(emitStarted, kindKnown),
                ConnectOutcome(kindKnown, "False", setUnknownKind),
                Connect(setUnknownKind, emitCompleted),
                ConnectOutcome(kindKnown, "True", inputsOk),
                ConnectOutcome(inputsOk, "False", setInvalid),
                Connect(setInvalid, emitCompleted),
                ConnectOutcome(inputsOk, "True", readConfig),
                Connect(readConfig, isLocal),
                ConnectOutcome(isLocal, "True", setLocalRoute),
                Connect(setLocalRoute, isRead),
                ConnectOutcome(isLocal, "False", gate),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeAutomated, setGateRoute),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeRequiresHuman, setGateRoute),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeDenied, setDenied),
                Connect(setDenied, emitDenied),
                Connect(emitDenied, emitCompleted),
                Connect(setGateRoute, isRead),
                ConnectOutcome(isRead, "True", readNeedsHuman),
                ConnectOutcome(isRead, "False", isWrite),
                ConnectOutcome(isWrite, "True", dryRun),
                ConnectOutcome(isWrite, "False", isApply),
                ConnectOutcome(isApply, "True", preflight),
                ConnectOutcome(isApply, "False", createBranch),

                // Read
                ConnectOutcome(readNeedsHuman, "True", setApproveRead),
                Connect(setApproveRead, askOnIssue),
                ConnectOutcome(readNeedsHuman, "False", readRun),
                ConnectOutcome(readRun, WaitForAgentRunActivity.OutcomeReceived, readValid),
                ConnectOutcome(readRun, WaitForAgentRunActivity.OutcomeTimeout, setReadFailed),
                ConnectOutcome(readRun, WaitForAgentRunActivity.OutcomeFailed, setReadFailed),
                ConnectOutcome(readValid, "False", setReadFailed),
                ConnectOutcome(readValid, "True", postAnswer),
                ConnectOutcome(postAnswer, "Updated", emitReadOk),
                ConnectOutcome(postAnswer, "Failed", emitReadOk),
                Connect(emitReadOk, setReadDone),
                Connect(setReadDone, emitCompleted),
                Connect(setReadFailed, emitReadFailed),
                Connect(emitReadFailed, emitCompleted),

                // Update / delete
                ConnectOutcome(dryRun, WaitForAgentRunActivity.OutcomeReceived, dryValid),
                ConnectOutcome(dryRun, WaitForAgentRunActivity.OutcomeTimeout, setDryFailed),
                ConnectOutcome(dryRun, WaitForAgentRunActivity.OutcomeFailed, setDryFailed),
                ConnectOutcome(dryValid, "False", setDryFailed),
                Connect(setDryFailed, emitWriteFailed),
                ConnectOutcome(dryValid, "True", emitDryRun),
                Connect(emitDryRun, writeBackupOk),
                ConnectOutcome(writeBackupOk, "False", fileFinding),
                ConnectOutcome(writeBackupOk, "True", writeNeedsHuman),
                ConnectOutcome(writeNeedsHuman, "True", setApproveWrite),
                Connect(setApproveWrite, askOnIssue),
                ConnectOutcome(writeNeedsHuman, "False", writeRun),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeReceived, writeChecked),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeTimeout, setWriteUnknown),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeFailed, setWriteFailed),
                ConnectOutcome(writeChecked, "True", emitWriteOk),
                Connect(emitWriteOk, setWriteDone),
                Connect(setWriteDone, emitCompleted),
                ConnectOutcome(writeChecked, "False", setWriteFailed),
                Connect(setWriteFailed, emitWriteFailed),
                Connect(setWriteUnknown, emitWriteFailed),
                Connect(emitWriteFailed, emitCompleted),

                // Missing backup
                Connect(fileFinding, emitBackupMissing),
                Connect(emitBackupMissing, setNoBackup),
                Connect(setNoBackup, emitCompleted),

                // Approval
                ConnectOutcome(askOnIssue, "Updated", emitApprovalRequested),
                ConnectOutcome(askOnIssue, "Failed", setAskFailed),
                Connect(setAskFailed, emitCompleted),
                Connect(emitApprovalRequested, wait),
                ConnectOutcome(wait, WaitForDbApprovalActivity.OutcomeApprove, emitApproved),
                ConnectOutcome(wait, WaitForDbApprovalActivity.OutcomeReject, emitRejected),
                ConnectOutcome(wait, WaitForDbApprovalActivity.OutcomeInvalid, setBadDecision),
                Connect(emitRejected, setRejected),
                Connect(setRejected, emitCompleted),
                Connect(setBadDecision, emitCompleted),
                Connect(emitApproved, approvedRead),
                ConnectOutcome(approvedRead, "True", readRun),
                ConnectOutcome(approvedRead, "False", approvedWrite),
                ConnectOutcome(approvedWrite, "True", writeStillBacked),
                ConnectOutcome(writeStillBacked, "True", writeRun),
                ConnectOutcome(writeStillBacked, "False", fileFinding),
                ConnectOutcome(approvedWrite, "False", applyStillBacked),
                ConnectOutcome(applyStillBacked, "True", applyRun),
                ConnectOutcome(applyStillBacked, "False", fileFinding),

                // Migration
                Connect(createBranch, branchOk),
                ConnectOutcome(branchOk, "False", setBranchFailed),
                Connect(setBranchFailed, emitMigFailed),
                ConnectOutcome(branchOk, "True", writeMigration),
                ConnectOutcome(writeMigration, WaitForAgentRunActivity.OutcomeReceived, migValid),
                ConnectOutcome(writeMigration, WaitForAgentRunActivity.OutcomeTimeout, setMigFailed),
                ConnectOutcome(writeMigration, WaitForAgentRunActivity.OutcomeFailed, setMigFailed),
                ConnectOutcome(migValid, "False", setMigFailed),
                Connect(setMigFailed, emitMigFailed),
                ConnectOutcome(migValid, "True", emitPlanned),
                Connect(emitPlanned, roundTripOk),
                ConnectOutcome(roundTripOk, "False", retryAfterTest),
                ConnectOutcome(retryAfterTest, "True", bumpAfterTest),
                Connect(bumpAfterTest, writeMigration),
                ConnectOutcome(retryAfterTest, "False", setTestExhausted),
                Connect(setTestExhausted, emitMigFailed),
                ConnectOutcome(roundTripOk, "True", emitTested),
                Connect(emitTested, reviewMigration),
                ConnectOutcome(reviewMigration, WaitForAgentRunActivity.OutcomeReceived, revValid),
                ConnectOutcome(reviewMigration, WaitForAgentRunActivity.OutcomeTimeout, setReviewFailed),
                ConnectOutcome(reviewMigration, WaitForAgentRunActivity.OutcomeFailed, setReviewFailed),
                ConnectOutcome(revValid, "False", setReviewFailed),
                Connect(setReviewFailed, emitMigFailed),
                ConnectOutcome(revValid, "True", revApproved),
                ConnectOutcome(revApproved, "False", retryAfterReview),
                ConnectOutcome(retryAfterReview, "True", bumpAfterReview),
                Connect(bumpAfterReview, writeMigration),
                ConnectOutcome(retryAfterReview, "False", setReviewExhausted),
                Connect(setReviewExhausted, emitMigFailed),
                ConnectOutcome(revApproved, "True", emitReviewed),
                Connect(emitReviewed, openPr),
                Connect(openPr, prOk),
                ConnectOutcome(prOk, "False", setPrFailed),
                Connect(setPrFailed, emitMigFailed),
                ConnectOutcome(prOk, "True", ci),
                Connect(ci, ciOk),
                ConnectOutcome(ciOk, "False", setCiFailed),
                Connect(setCiFailed, emitMigFailed),
                ConnectOutcome(ciOk, "True", mergeGate),
                Connect(mergeGate, merged),
                ConnectOutcome(merged, "True", preflight),
                ConnectOutcome(merged, "False", mergeRejected),
                ConnectOutcome(mergeRejected, "True", closePr),
                ConnectOutcome(closePr, "Closed", setPrRejected),
                ConnectOutcome(closePr, "Error", setCloseFailed),
                Connect(setPrRejected, emitCompleted),
                Connect(setCloseFailed, emitCompleted),
                ConnectOutcome(mergeRejected, "False", setMergeOther),
                Connect(setMergeOther, emitCompleted),

                // Apply
                ConnectOutcome(preflight, WaitForAgentRunActivity.OutcomeReceived, preValid),
                ConnectOutcome(preflight, WaitForAgentRunActivity.OutcomeTimeout, setPreFailed),
                ConnectOutcome(preflight, WaitForAgentRunActivity.OutcomeFailed, setPreFailed),
                ConnectOutcome(preValid, "False", setPreFailed),
                Connect(setPreFailed, emitMigFailed),
                ConnectOutcome(preValid, "True", anyPending),
                ConnectOutcome(anyPending, "False", setNothingPending),
                Connect(setNothingPending, emitCompleted),
                ConnectOutcome(anyPending, "True", applyBackupOk),
                ConnectOutcome(applyBackupOk, "False", fileFinding),
                ConnectOutcome(applyBackupOk, "True", applyNeedsHuman),
                ConnectOutcome(applyNeedsHuman, "True", setApproveApply),
                Connect(setApproveApply, askOnIssue),
                ConnectOutcome(applyNeedsHuman, "False", applyRun),
                ConnectOutcome(applyRun, WaitForAgentRunActivity.OutcomeReceived, applied),
                ConnectOutcome(applyRun, WaitForAgentRunActivity.OutcomeTimeout, setApplyFailed),
                ConnectOutcome(applyRun, WaitForAgentRunActivity.OutcomeFailed, setApplyFailed),
                ConnectOutcome(applied, "True", emitApplied),
                Connect(emitApplied, setApplyDone),
                Connect(setApplyDone, emitCompleted),
                ConnectOutcome(applied, "False", setApplyFailed),
                Connect(setApplyFailed, emitMigFailed),
                Connect(emitMigFailed, emitCompleted),

                Connect(emitCompleted, outputs),
                Connect(outputs, finish),
            },
        };

        // Every branch here is exclusive, so each convergence point proceeds on the first branch.
        var graph = new FlowGraph(flowchart.Connections, flowchart.Start);
        FlowJoins.WaitAny(flowchart, flowchart.Activities
            .Where(a => graph.GetForwardInboundConnections(a).Count >= 2).ToArray());
        builder.Root = flowchart;
    }

    /// <summary>Why the inputs cannot run, or null when they can.</summary>
    public static string? InputsValid(string? repository, int issueNumber, string? kind, string? environment, string? request, string? credentialName)
    {
        if (string.IsNullOrWhiteSpace(repository) || !repository.Contains('/')) return "the repository must be owner/repo";
        if (issueNumber <= 0) return "a database task needs the issue it belongs to (issueNumber)";
        if (kind != DbKinds.Apply && string.IsNullOrWhiteSpace(request)) return "the request is empty";
        if (DbKinds.UsesDatabase(kind ?? "") && !DbAccess.CredentialMatchesEnvironment(credentialName, environment ?? DbEnvironments.Prod))
            return $"credentialName must name the {environment} repository secret TAMMA_DB_{(environment ?? DbEnvironments.Prod).ToUpperInvariant()} (or TAMMA_DB_{(environment ?? DbEnvironments.Prod).ToUpperInvariant()}_*), by name only, never the value";
        return null;
    }

    private static SetVariable SetStep(string id, string step, Variable<string> approvalStep)
    {
        var s = new SetVariable
        {
            Id = id,
            Name = $"Approval Step: {step}",
            Variable = approvalStep,
            Value = new Input<object?>(_ => (object)step),
        };
        s.SetDisplayText($"Approval Step: {step}");
        return s;
    }

    private static SetVariable Bump(string id, Variable<int> attempt, Variable<string> previousProblem,
        Func<ExpressionExecutionContext, string> problem)
    {
        var s = new SetVariable
        {
            Id = id,
            Name = "Back To The Writer",
            Variable = attempt,
            Value = new Input<object?>(ctx =>
            {
                previousProblem.Set(ctx, problem(ctx));
                return (object)(attempt.Get(ctx) + 1);
            }),
        };
        s.SetDisplayText("Back To The Writer");
        return s;
    }

    private static UpdateIssueStatusActivity IssueComment(string id, string name, Variable<string> repository,
        Variable<int> issueNumber, Variable<string> tenantId, Func<ExpressionExecutionContext, string> body)
    {
        var a = new UpdateIssueStatusActivity
        {
            Id = id,
            Name = name,
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Message = new Input<string>(ctx => body(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        a.SetDisplayText(name);
        return a;
    }

    private static bool ReadFlag(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v)
           && (v is true || string.Equals(v?.ToString(), "True", StringComparison.OrdinalIgnoreCase));

    private static string ReadString(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    private static int ReadInt(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) && int.TryParse(v?.ToString(), out var n) ? n : 0;

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
