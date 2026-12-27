using Elsa.Agents;
using Elsa.EntityFrameworkCore.Extensions;
using Elsa.EntityFrameworkCore.Modules.Management;
using Elsa.EntityFrameworkCore.Modules.Runtime;
using Elsa.Extensions;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Sinks.OpenSearch;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.Security;
using Tamma.ElsaServer.Workflows;

var builder = WebApplication.CreateBuilder(args);

// Story 42-10 (AC3, D4) — compose the shell execution profile before any catalog
// access, so the shell/process.spawn shipped level freezes correctly (same guard
// and ordering as Tamma.Api's Program.cs).
Tamma.Core.Actions.ShellExecutionProfile.Initialize(
    builder.Configuration.GetValue("Tools:Shell:Sandboxed", false));

// Story 43-2 AC13 — validate the Action Catalog at boot so a catalog
// violation fails startup as an unwrapped TammaError with its
// ACTION.CATALOG.* code in the message, instead of surfacing mid-workflow
// (or as a TypeInitializationException — the trap Validate() exists to
// avoid; same guard as Tamma.Api's Program.cs).
Tamma.Core.Actions.ActionCatalog.Validate();

// Configure Serilog with Console + File + OpenSearch sinks
var opensearchUrl = builder.Configuration["OpenSearch:Url"] ?? "http://opensearch:9200";
var opensearchEnabled = builder.Configuration.GetValue<bool>("OpenSearch:Enabled", true);
var opensearchAllowInvalidCerts = builder.Configuration.GetValue<bool>("OpenSearch:AllowInvalidCertificates", false);
var logIndexPrefix = builder.Configuration["OpenSearch:IndexPrefix"] ?? "tamma-elsa";

var logConfig = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("service", "tamma-elsa")
    .Enrich.WithProperty("environment", builder.Environment.EnvironmentName)
    .Enrich.WithMachineName()
    .WriteTo.Console()
    // Daily files deleted after 30 days (privacy policy). The age limit also
    // covers gaps in the daily files; the count limit is a backstop.
    .WriteTo.File(
        "logs/tamma-elsa-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        retainedFileTimeLimit: TimeSpan.FromDays(30));

if (opensearchEnabled)
{
    logConfig.WriteTo.OpenSearch(new OpenSearchSinkOptions(new Uri(opensearchUrl))
    {
        AutoRegisterTemplate = false, // We manage templates externally via setup.sh
        IndexFormat = $"{logIndexPrefix}-{{0:yyyy.MM.dd}}",
        BatchAction = OpenOpType.Create,
        // TLS certificates are verified. Skipping verification is an explicit,
        // logged opt-in (OpenSearch:AllowInvalidCertificates) for a self-signed
        // dev cluster only — these logs can contain personal data.
        ModifyConnectionSettings = conn => opensearchAllowInvalidCerts
            ? conn.ServerCertificateValidationCallback((_, _, _, _) => true)
            : conn,
        EmitEventFailure = EmitEventFailureHandling.WriteToSelfLog,
        FailureCallback = e => Console.Error.WriteLine(
            $"[Serilog-OpenSearch] Failed to submit: {e.MessageTemplate}"),
        BufferBaseFilename = "./logs/opensearch-buffer",
        BufferFileSizeLimitBytes = 50_000_000, // 50 MB buffer
        Period = TimeSpan.FromSeconds(2),
        BatchPostingLimit = 500,
    });
    Serilog.Debugging.SelfLog.Enable(Console.Error);
    if (opensearchAllowInvalidCerts)
        Console.Error.WriteLine(
            "[Serilog-OpenSearch] WARNING: OpenSearch:AllowInvalidCertificates=true — TLS certificate checks are OFF for the log sink.");
}

Log.Logger = logConfig.CreateLogger();

builder.Host.UseSerilog();

var brainCell = Tamma.ElsaServer.Endpoints.BrainCellEndpoints.AddBrainCell(builder.Services, builder.Configuration);
var desktopCell = brainCell.Enabled && brainCell.Pool == Tamma.ElsaServer.BrainCell.CellPool.Desktop;

// Pool capability policy: Desktop cells run full Elsa (management, runtime, seeder,
// admin-authenticated Studio API) while gating SaaS-only capabilities (GitHub Actions
// dispatch, ADL watchdog, remote SaaS event drain) to typed CELL.UNSUPPORTED_IN_POOL results.
Tamma.Activities.BrainCell.ICellCapabilityPolicy cellCapabilities = desktopCell
    ? Tamma.Activities.BrainCell.CellCapabilityPolicy.Desktop
    : brainCell.Enabled
        ? Tamma.Activities.BrainCell.CellCapabilityPolicy.Saas
        : Tamma.Activities.BrainCell.CellCapabilityPolicy.Standalone;
builder.Services.AddSingleton(cellCapabilities);
builder.Services.AddSingleton<Tamma.ElsaServer.WorkflowSeedReadiness>();
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (brainCell.Enabled && string.IsNullOrWhiteSpace(connectionString) &&
    builder.Configuration.GetConnectionString("Elsa") is { Length: > 0 } legacyConnection)
{
    Log.Warning("ConnectionStrings__Elsa is deprecated. Configure ConnectionStrings__DefaultConnection.");
    connectionString = legacyConnection;
}
if (!brainCell.Enabled && connectionString is null)
    connectionString = builder.Configuration.GetConnectionString("StandaloneDefault");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Connection string 'DefaultConnection' is required.");

// Downstream services read the resolved name from IConfiguration too.
builder.Configuration["ConnectionStrings:DefaultConnection"] = connectionString;

// B1 — Validate per-pool Elsa Identity signing key, admin password, and optional admin API key.
// In Production and on Brain cell hosts, startup fails closed on missing, weak, or committed/default credentials.
var adminAuthConfig = Tamma.ElsaServer.BrainCell.CellAdminAuth.ResolveAndValidate(
    builder.Configuration,
    isBrainCell: brainCell.Enabled,
    isProduction: !builder.Environment.IsDevelopment());
builder.Services.AddSingleton(adminAuthConfig);

// S2 — Cross-process PostgreSQL advisory lock provider shared by Elsa's runtime,
// WorkflowSeeder, and BrainCellBridgeService so multiple cells per pool DB never race.
var lockMaxPoolSize = Tamma.ElsaServer.BrainCell.PostgresAdvisoryDistributedLockProvider
    .ResolveMaxPoolSize(builder.Configuration, warning => Log.Warning("{Message}", warning));
var includeLockKeyComment = Tamma.ElsaServer.BrainCell.PostgresAdvisoryDistributedLockProvider
    .ResolveIncludeKeyComment(builder.Configuration);
Medallion.Threading.IDistributedLockProvider distributedLockProvider =
    new Tamma.ElsaServer.BrainCell.PostgresAdvisoryDistributedLockProvider(connectionString, lockMaxPoolSize, includeLockKeyComment);
builder.Services.AddSingleton(distributedLockProvider);

// Durable monotonic per-instance claim fence ("Elsa"."tamma_brain_run_claims" — same schema
// and connection role Elsa migrations already use, created once at startup under a cross-cell
// advisory lock before the cell reports healthy) checked inside the exact EF Core save/delete
// transactions so a cell whose advisory lock dropped cannot write stale state, bookmarks,
// child instances, or events after another cell took over.
var runClaimFence = new Tamma.ElsaServer.BrainCell.PostgresRunClaimFence(
    connectionString,
    allowLazyInit: !brainCell.Enabled);
var runClaimSaveInterceptor = new Tamma.ElsaServer.BrainCell.RunClaimFencingSaveChangesInterceptor();
var runClaimCommandInterceptor = new Tamma.ElsaServer.BrainCell.RunClaimFencingCommandInterceptor();
builder.Services.AddSingleton<Tamma.ElsaServer.BrainCell.IRunClaimFence>(runClaimFence);
builder.Services.AddSingleton(runClaimFence);

// Register seat-erasure coordination for enabled Brain cells.
if (brainCell.Enabled)
{
    builder.Services.AddSingleton(sp => new Tamma.ElsaServer.BrainCell.PostgresSeatErasureStore(
        connectionString,
        logger: sp.GetService<ILogger<Tamma.ElsaServer.BrainCell.PostgresSeatErasureStore>>()));
    builder.Services.AddSingleton<Tamma.ElsaServer.BrainCell.ISeatErasureStore>(
        sp => sp.GetRequiredService<Tamma.ElsaServer.BrainCell.PostgresSeatErasureStore>());
    builder.Services.AddHostedService<Tamma.ElsaServer.BrainCell.BrainCellSeatErasureMaintenanceService>();
}

// Add ELSA services
builder.Services.AddElsa(elsa =>
{
    // Workflow management — persists workflow definitions
    elsa.UseWorkflowManagement(management =>
        management.UseEntityFrameworkCore(ef =>
        {
            ef.UsePostgreSql(connectionString);
            var configureDb = ef.DbContextOptionsBuilder;
            ef.DbContextOptionsBuilder = (sp, db) =>
            {
                configureDb(sp, db);
                db.AddInterceptors(runClaimSaveInterceptor, runClaimCommandInterceptor);
            };
            ef.RunMigrations = true;
        }));

    // Workflow runtime — persists bookmarks, execution logs, and coordinates instances across
    // multi-cell pools via PostgreSQL advisory distributed locks.
    elsa.UseWorkflowRuntime(runtime =>
    {
        runtime.UseEntityFrameworkCore(ef =>
        {
            ef.UsePostgreSql(connectionString);
            var configureDb = ef.DbContextOptionsBuilder;
            ef.DbContextOptionsBuilder = (sp, db) =>
            {
                configureDb(sp, db);
                db.AddInterceptors(runClaimSaveInterceptor, runClaimCommandInterceptor);
            };
            ef.RunMigrations = true;
        });
        runtime.DistributedLockProvider = _ => distributedLockProvider;
    });

    // Identity & authentication (admin-only Studio and management API in both Desktop and SaaS pools).
    // Replaces Elsa's hardcoded admin/password and default all-zeros API key with validated per-pool secrets.
    elsa.UseIdentity(identity =>
    {
        identity.TokenOptions = options => options.SigningKey = adminAuthConfig.SigningKey;
        identity.UserProvider = sp => new Tamma.ElsaServer.BrainCell.ConfiguredAdminUserProvider(
            sp.GetRequiredService<Tamma.ElsaServer.BrainCell.CellAdminAuthConfig>(),
            sp.GetRequiredService<Elsa.Identity.Contracts.ISecretHasher>());
        identity.RoleProvider = _ => new Elsa.Identity.Providers.AdminRoleProvider();
    });
    elsa.UseDefaultAuthentication(auth =>
        auth.UseApiKeyAuthorization<Tamma.ElsaServer.BrainCell.ConfiguredAdminApiKeyProvider>());

    // Agents module — DB-backed agent config store with Studio UI and REST API.
    // Auto-creates AgentDefinitions, ApiKeysDefinitions, ServicesDefinitions tables.
    // We intentionally omit UseAgentActivities() to avoid registering Semantic Kernel's
    // AgentActivity — our llm-call workflow is the execution engine.
    elsa.UseAgentPersistence(p =>
        p.UseEntityFrameworkCore(ef => ef.UsePostgreSql(connectionString)));
    elsa.UseAgents();
    elsa.UseAgentsApi();

    // Scheduling (timer/cron activities, including durable human-wait expiry timers)
    elsa.UseScheduling();

    // REST API for workflow CRUD (admin-authenticated; used by Elsa Studio)
    elsa.UseWorkflowsApi();

    // HTTP trigger/response activities
    elsa.UseHttp(options =>
        options.ConfigureHttpOptions = httpOptions =>
            httpOptions.BaseUrl = new Uri(
                builder.Configuration["Elsa:Server:BaseUrl"] ?? "http://localhost:5000"));

    // Register all custom Tamma activities from both the Activities and ElsaServer assemblies
    // so Desktop cycle activities and WaitForHumanResponseActivity appear in Studio's palette
    // and materialize cleanly from DB-stored JSON definitions.
    elsa.AddActivitiesFrom<Tamma.Activities.AgentDispatch.WaitForAgentRunActivity>();
    elsa.AddActivitiesFrom<Tamma.ElsaServer.BrainCell.DesktopCycleInitActivity>();

    // Durable DCB-event persistence — drain the in-process tamma:events
    // transient list to POST /api/engine/events (-> tenant domain_events).
    // Desktop cells skip the remote SaaS HTTP drain via ICellCapabilityPolicy while
    // persisting run/stage events inside the pool's own Postgres WorkflowState.
    elsa.UseWorkflows(workflows => workflows.UseTammaEventPersistence());

    // Register every code-first workflow. Brain flows are not among them: WorkflowSeeder
    // seeds those from the signed flow store.
    elsa.UseWorkflowRuntime(runtime =>
    {
        var addWorkflowMethod = typeof(Elsa.Workflows.Runtime.Features.WorkflowRuntimeFeature)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .First(m => m.Name == nameof(Elsa.Workflows.Runtime.Features.WorkflowRuntimeFeature.AddWorkflow)
                        && m.IsGenericMethodDefinition
                        && m.GetParameters().Length == 0);
        foreach (var wfType in typeof(LlmCallWorkflow).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsInterface: false }
                        && typeof(Elsa.Workflows.IWorkflow).IsAssignableFrom(t)))
        {
            addWorkflowMethod.MakeGenericMethod(wfType).Invoke(runtime, null);
        }
    });
});

// Use the single-fire scheduler in every pool.
Tamma.ElsaServer.Scheduling.SingleFireSchedulerExtensions.AddSingleFireScheduler(builder.Services);
Tamma.ElsaServer.BrainCell.ErasedRunSkippingWorkflowResumerExtensions.AddErasedRunSkippingWorkflowResumer(builder.Services);
Tamma.ElsaServer.BrainCell.StartupSchemaGateExtensions.AddSchemaGatedBackgroundExecution(builder.Services);

// Story 43-14 (D5) — decorate IWorkflowDispatcher so every dispatched
// sub-workflow inherits the run correlation (the cycle instance id) from the
// ambient RunCorrelation, with ZERO per-dispatch-site edits. Registered AFTER
// AddElsa so Elsa's own IWorkflowDispatcher is the decorated inner instance.
// Manual decoration (no Scrutor dependency in this repo): capture Elsa's
// descriptor, then re-register the interface to a factory that wraps the inner.
{
    var innerDescriptor = builder.Services.LastOrDefault(
        d => d.ServiceType == typeof(Elsa.Workflows.Runtime.IWorkflowDispatcher));
    if (innerDescriptor is not null)
    {
        builder.Services.Remove(innerDescriptor);
        builder.Services.Add(new Microsoft.Extensions.DependencyInjection.ServiceDescriptor(
            typeof(Elsa.Workflows.Runtime.IWorkflowDispatcher),
            sp =>
            {
                Elsa.Workflows.Runtime.IWorkflowDispatcher inner = innerDescriptor switch
                {
                    { ImplementationInstance: Elsa.Workflows.Runtime.IWorkflowDispatcher i } => i,
                    { ImplementationFactory: { } f } =>
                        (Elsa.Workflows.Runtime.IWorkflowDispatcher)f(sp),
                    { ImplementationType: { } t } =>
                        (Elsa.Workflows.Runtime.IWorkflowDispatcher)
                            Microsoft.Extensions.DependencyInjection.ActivatorUtilities
                                .CreateInstance(sp, t),
                    _ => throw new InvalidOperationException(
                        "IWorkflowDispatcher descriptor has no resolvable implementation."),
                };
                return new Tamma.Activities.Core.CorrelationPropagatingWorkflowDispatcher(inner);
            },
            innerDescriptor.Lifetime));
    }
}

// Decorate IWorkflowRuntime so EVERY IWorkflowClient execution/resume/cancel — including
// Elsa's DelayFor timer (ResumeWorkflowTask) — acquires the shared PostgreSQL advisory lock
// `workflow-instance:{id}` and re-checks bookmark existence against post-lock state. This
// serializes timer firing against /respond across multiple cells sharing one pool Postgres DB.
{
    var runtimeDescriptor = builder.Services.LastOrDefault(
        d => d.ServiceType == typeof(Elsa.Workflows.Runtime.IWorkflowRuntime));
    if (runtimeDescriptor is not null)
    {
        builder.Services.Remove(runtimeDescriptor);
        builder.Services.Add(new Microsoft.Extensions.DependencyInjection.ServiceDescriptor(
            typeof(Elsa.Workflows.Runtime.IWorkflowRuntime),
            sp =>
            {
                Elsa.Workflows.Runtime.IWorkflowRuntime inner = runtimeDescriptor switch
                {
                    { ImplementationInstance: Elsa.Workflows.Runtime.IWorkflowRuntime i } => i,
                    { ImplementationFactory: { } f } =>
                        (Elsa.Workflows.Runtime.IWorkflowRuntime)f(sp),
                    { ImplementationType: { } t } =>
                        (Elsa.Workflows.Runtime.IWorkflowRuntime)
                            Microsoft.Extensions.DependencyInjection.ActivatorUtilities
                                .CreateInstance(sp, t),
                    _ => throw new InvalidOperationException(
                        "IWorkflowRuntime descriptor has no resolvable implementation."),
                };
                var elsaLockOpts = sp.GetService<Microsoft.Extensions.Options.IOptions<Elsa.Common.DistributedHosting.DistributedLockingOptions>>()?.Value;
                var lockTimeout = Tamma.ElsaServer.BrainCell.PostgresAdvisoryDistributedLockProvider
                    .ResolveLockAcquisitionTimeout(builder.Configuration, elsaLockOpts);
                return new Tamma.ElsaServer.BrainCell.DistributedLockingWorkflowRuntime(
                    inner,
                    sp.GetService<Medallion.Threading.IDistributedLockProvider>(),
                    sp.GetService<Tamma.ElsaServer.BrainCell.BrainCellInstanceLocks>(),
                    lockTimeout,
                    sp.GetService<Elsa.Scheduling.IWorkflowScheduler>(),
                    logger: sp.GetService<ILogger<Tamma.ElsaServer.BrainCell.DistributedLockingWorkflowRuntime>>(),
                    claimFence: sp.GetService<Tamma.ElsaServer.BrainCell.IRunClaimFence>(),
                    brainCellOptions: brainCell,
                    readiness: sp.GetService<Tamma.ElsaServer.WorkflowSeedReadiness>(),
                    instances: sp.GetService<Elsa.Workflows.Management.IWorkflowInstanceStore>(),
                    seatErasureStore: sp.GetService<Tamma.ElsaServer.BrainCell.ISeatErasureStore>(),
                    time: sp.GetService<TimeProvider>());
            },
            runtimeDescriptor.Lifetime));
    }
}

Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
    .TryAddSingleton<TimeProvider>(builder.Services, _ => TimeProvider.System);

// Desktop pool privacy: delete Tamma AI run data (Desktop workflow instances, their bookmarks
// and execution logs) once a run has been idle for BrainCell:RunRetentionHours (default 46, so
// with the 30-minute sweep within 47 h), or started more than BrainCell:RunMaxAgeHours (default 166) ago.
if (Tamma.ElsaServer.BrainCell.DesktopCellRetentionService.AppliesTo(brainCell))
{
    builder.Services.AddSingleton<Tamma.ElsaServer.BrainCell.DesktopCellRetentionMetrics>();
    builder.Services.AddHostedService<Tamma.ElsaServer.BrainCell.DesktopCellRetentionService>();
}

// Every pool: close runs parked at a client step that no client came back to (run_expired,
// children ended too) after BrainCell:ParkedRunHours (default 24) with nothing in them updated.
if (Tamma.ElsaServer.BrainCell.BrainCellParkedRunService.AppliesTo(brainCell))
    builder.Services.AddHostedService<Tamma.ElsaServer.BrainCell.BrainCellParkedRunService>();

// Every pool: periodically reconcile unsettled pending receipts and overdue deadlines via indexed claims queries.
if (Tamma.ElsaServer.BrainCell.BrainCellOverdueTimerService.AppliesTo(brainCell))
{
    builder.Services.AddSingleton<Tamma.ElsaServer.BrainCell.BrainCellTakeoverMetrics>();
    builder.Services.AddHostedService<Tamma.ElsaServer.BrainCell.BrainCellOverdueTimerService>();
}

// SaaS-only autonomous schedulers and watchdogs — gated OFF in Desktop cells.
if (cellCapabilities.AllowsAdlWatchdog)
{
    builder.Services.AddOptions<Tamma.ElsaServer.Workflows.HourlyAnalyticsRollupSchedulerOptions>()
        .Configure(opts =>
            builder.Configuration
                .GetSection(Tamma.ElsaServer.Workflows.HourlyAnalyticsRollupSchedulerOptions.SectionName)
                .Bind(opts));
    builder.Services.AddHostedService<Tamma.ElsaServer.Workflows.HourlyAnalyticsRollupScheduler>();

    builder.Services.AddSingleton<Tamma.Activities.ADL.AdlLoopConfigCache>();
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
        .TryAddSingleton<Tamma.Activities.ADL.IAdlStopSwitch>(
            builder.Services,
            sp => new Tamma.Activities.ADL.ConfigAdlStopSwitch(
                sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()));
    builder.Services.AddOptions<Tamma.ElsaServer.Workflows.AdlLoopWatchdogOptions>()
        .Configure(opts =>
            builder.Configuration
                .GetSection(Tamma.ElsaServer.Workflows.AdlLoopWatchdogOptions.SectionName)
                .Bind(opts));
    builder.Services.AddHostedService<Tamma.ElsaServer.Workflows.AdlLoopWatchdogService>();
    builder.Services.AddOptions<Tamma.ElsaServer.Workflows.OrphanedCycleRecoveryOptions>()
        .Configure(opts =>
            builder.Configuration
                .GetSection(Tamma.ElsaServer.Workflows.OrphanedCycleRecoveryOptions.SectionName)
                .Bind(opts));
    builder.Services.AddHostedService<Tamma.ElsaServer.Workflows.OrphanedCycleRecoveryService>();
}

// Story 36-2 — dimensional analytics projection seams. The margin/pricing
// config is the Story 36-7 seam; until 36-7 lands the Null impl yields a zero
// margin (billed == cost) + WARN so the rollup stays green. The metrics
// singleton is a self-registering meter exposing
// tamma.analytics.projection_lag_seconds (KekRotationMetrics precedent).
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
    .TryAddSingleton<Tamma.Activities.Analytics.IAnalyticsPricingConfig,
        Tamma.Activities.Analytics.NullAnalyticsPricingConfig>(builder.Services);
builder.Services.AddSingleton<Tamma.Activities.Analytics.DimensionalProjectionMetrics>();

// Story 39-6 (D6) → Story 39-18 (D2) — the ACCEPT stage publishes the
// AcceptanceRequest through this seam. Story 39-18 REPLACES the no-op logging
// publisher with the real EngineChannelPublisher: it POSTs the ChannelEnvelope to
// POST /api/engine/channel/outbox (EngineServiceOnly) where the API mints the
// durable outbox row + best-effort SignalR fan-out. A transport failure is logged
// ERROR and swallowed (the gate still suspends — the request "waits, never
// defaulted"). Registered as BOTH IAcceptanceRequestPublisher (39-6's seam) and
// IEngineChannelPublisher (the broader envelope seam) via one instance.
builder.Services.AddSingleton<Tamma.Activities.Documents.EngineChannelPublisher>();
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
    .TryAddSingleton<Tamma.Activities.Documents.IAcceptanceRequestPublisher>(
        builder.Services,
        sp => sp.GetRequiredService<Tamma.Activities.Documents.EngineChannelPublisher>());
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
    .TryAddSingleton<Tamma.Activities.Documents.IEngineChannelPublisher>(
        builder.Services,
        sp => sp.GetRequiredService<Tamma.Activities.Documents.EngineChannelPublisher>());

// Story 39-10 (D1/D7) — crash re-entry. 2026-08-13 (engine-driven E2E follow-up):
// the ENGINE host default is the HTTP-backed read over the API's 39-11 surface —
// the REAL LifecycleReEntryService needs IDocumentInstanceRepository/IEventRepository,
// which only the API host composes (AddTammaData is API-only), so registering it
// here was a first-resolution landmine; before the HTTP seam existed the engine
// shipped with the Null seam permanently selected, which blinded the plan-review
// shim's latest-accepted read and terminated every engine-driven cycle needs-human.
// The Null seam stays a config-flag fallback: set Documents:ReEntryDisabled=true
// to disable a bad latest-accepted read by DI swap WITHOUT touching the lifecycle.
if (builder.Configuration.GetValue<bool>("Documents:ReEntryDisabled"))
    builder.Services.AddScoped<Tamma.Activities.Documents.ILifecycleReEntryService,
        Tamma.Activities.Documents.NullLifecycleReEntryService>();
else
    builder.Services.AddScoped<Tamma.Activities.Documents.ILifecycleReEntryService,
        Tamma.Activities.Documents.HttpLifecycleReEntryService>();

// Story 41-31 — the deploy history read behind the rollback target (emergency-rollback and the
// pipeline's in-flight rollback). The engine has no database of its own, so it reads the API's
// tenant-scoped event query over HTTP, like the re-entry read above.
builder.Services.AddScoped<Tamma.Activities.ADL.IDeployHistoryReader, Tamma.Activities.ADL.HttpDeployHistoryReader>();

// Story 41-7 — the standup window read: one repository's team events in a time window, through
// the same tenant-scoped event query over HTTP.
builder.Services.AddScoped<Tamma.Activities.Standup.IEventWindowReader, Tamma.Activities.Standup.HttpEventWindowReader>();

// Story D15-26 — StatusAnswerWorkflow's gather step, through the API's tenant-scoped
// GET /api/engine/status-answer/gather (the engine has no database of its own). The workflow's
// fix-stale step flags stale artifacts in its output; editing PR bodies is the chat path's job.
builder.Services.AddScoped<Tamma.Activities.StatusAnswer.IStatusAnswerGatherPort,
    Tamma.Activities.StatusAnswer.HttpStatusAnswerPorts>();

// Story 40-4 (AC6) — task-loop crash re-entry. The real read lives in Tamma.Api (tenant
// stores + git driver); the engine asks it over HTTP. Coding:TaskReEntryDisabled defaults to
// FALSE (re-entry ON; flipped by Story 40-7). Set it to true to switch re-entry off.
Tamma.Activities.AgentDispatch.TaskReEntryRegistration.AddTaskLoopReEntry<
    Tamma.Activities.AgentDispatch.HttpTaskLoopReEntryService>(builder.Services, builder.Configuration);

// Round-2 review M3 — bridge that polls platform_events for new
// TENANT.CLEANUP.REQUESTED rows and re-publishes the matching Elsa
// event so CleanUpFailedTenantWorkflow's starter trigger fires. The
// bridge needs a ControlPlaneDbContext to read the durable event log;
// if ConnectionStrings:ControlPlane is unset (dev / single-process
// composition) the registration short-circuits and the bridge logs a
// disabled message at startup. ConnectionStrings:DefaultConnection is
// the fallback so a single-DB dev composition still wires the bridge,
// but never on a Brain cell: its database has no control-plane tables.
if (brainCell.ControlPlaneConnection(builder.Configuration, connectionString) is { } cpConnection)
{
    builder.Services.AddDbContextFactory<Tamma.Data.ControlPlaneDbContext>(opts =>
        opts.UseNpgsql(cpConnection, npgsql =>
            // Must match ControlPlaneDesignTimeDbContextFactory and DependencyInjection.cs
            // (unified-tenancy Phase 0 reconciliation).
            npgsql.MigrationsHistoryTable("__ControlPlaneMigrationsHistory")));
    builder.Services.AddScoped(sp =>
        sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<
            Tamma.Data.ControlPlaneDbContext>>().CreateDbContext());

    builder.Services.AddOptions<Tamma.ElsaServer.Workflows.TenantCleanupRequestedTriggerOptions>()
        .Configure(opts =>
            builder.Configuration
                .GetSection(Tamma.ElsaServer.Workflows.TenantCleanupRequestedTriggerOptions.SectionName)
                .Bind(opts));
    builder.Services.AddHostedService<Tamma.ElsaServer.Workflows.TenantCleanupRequestedTrigger>();

    // Story 28-5 item #1 — bridge that dispatches DeleteTenantWorkflow from
    // TENANT.DELETE.REQUESTED rows (with the cooling-off + operator-cancel
    // checks). Mirrors the cleanup trigger above.
    builder.Services.AddOptions<Tamma.ElsaServer.Workflows.TenantDeleteRequestedTriggerOptions>()
        .Configure(opts =>
            builder.Configuration
                .GetSection(Tamma.ElsaServer.Workflows.TenantDeleteRequestedTriggerOptions.SectionName)
                .Bind(opts));
    builder.Services.AddHostedService<Tamma.ElsaServer.Workflows.TenantDeleteRequestedTrigger>();

    // Story 41-30 — the tenant-aware scheduled-trigger seam. Dispatches ANY
    // workflow definition per tenant per cron window, at most once across the
    // fleet (tenant-scoped advisory lock + the scheduled_trigger_fires
    // ON CONFLICT ledger). Registered INSIDE this conditional control-plane
    // block (Correction 6 — the TenantCleanupRequestedTrigger precedent): the
    // service reads scheduled_triggers/tenants via ControlPlaneDbContext, so a
    // dev composition without a control plane must not fail DI at startup.
    // Enabled=false by default (AC9) — set ScheduledTriggers:Enabled=true to
    // opt in.
    builder.Services.AddScoped<Tamma.Data.Abstractions.IScheduledTriggerRepository,
        Tamma.Data.Repositories.ScheduledTriggerRepository>();
    builder.Services.AddOptions<Tamma.ElsaServer.Workflows.TenantScheduledTriggerOptions>()
        .Configure(opts =>
            builder.Configuration
                .GetSection(Tamma.ElsaServer.Workflows.TenantScheduledTriggerOptions.SectionName)
                .Bind(opts));
    builder.Services.AddHostedService<Tamma.ElsaServer.Workflows.TenantScheduledTriggerService>();
    // Story 41-11 — issue-triage leaves debt issues to the tech-debt sweep only where it is scheduled.
    builder.Services.AddSingleton<Tamma.Activities.TechDebt.IDebtSweepScheduleLookup,
        Tamma.ElsaServer.Workflows.ScheduledDebtSweepLookup>();
}

// CORS for Tamma API and Dashboard
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(
                builder.Configuration["Cors:ApiUrl"] ?? "http://localhost:3000",
                builder.Configuration["Cors:DashboardUrl"] ?? "http://localhost:3001",
                builder.Configuration["Cors:StudioUrl"] ?? "http://localhost:5000")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .WithExposedHeaders("x-elsa-workflow-instance-id"));
});

// HttpClientFactory — used by activities that call external APIs (e.g. CallLlmInlineActivity)
builder.Services.AddHttpClient();
// Tenant purge → intelligence sidecar collection delete: bounded wait.
builder.Services.AddHttpClient(
    Tamma.Activities.TenantLifecycle.DeleteTenantVectorCollectionActivity.HttpClientName,
    c => c.Timeout = TimeSpan.FromSeconds(30));

// Story 38-1 (Epic 38) — the ADL git activities (CreateBranch /
// CreatePullRequest / MergePullRequest / UpdateIssueStatus / AnalyzeReview) NO
// LONGER resolve IGitHubIntegrationService or hold a GitHub token in the engine.
// A workflow step never calls GitHub over the wire: each thin activity POSTs to
// the internal /api/v1/git/{owner}/{repo}/... endpoints in Tamma.Api (via
// TammaApiClient), where the per-tenant token lives, the tenant↔repo guard runs,
// and the platform call + audit happen. So there is deliberately NO
// IGitHubIntegrationService registration and no config-credentialed GitHub client
// in the engine process (the highest-blast-radius rule-1 violation is closed).

// Story 9-11: Tamma API client — used by simplified activities to delegate
// agent config, health, diagnostics, and provider execution to the central
// Fastify/ASP.NET API plane.
builder.Services.AddHttpClient<Tamma.Activities.LlmCall.TammaApiClient>();

// Production blocker fix (post-Story 27-18) — Engine → API authentication for
// the resolve activities. ResolveConventionsActivity (Story 27-13) and
// ResolvePromptFromRegistryActivity (Story 27-18) POST to API endpoints gated
// by AuthenticatedAny / SettingsView; previously they used a plain
// CreateClient() with NO Authorization header, which 401'd in production
// (Dev mode silently passed via AllowAnonymousHandler, masking the issue).
//
// The DelegatingHandler reads Tamma:ApiToken (env: TAMMA_API_TOKEN) — the
// same key TammaApiClient already uses — and stamps Authorization: Bearer
// <token> on every request to a configured API address. Token absent → no-op (dev-friendly).
//
// Activities resolve this client via IHttpClientFactory.CreateClient("tamma-engine").
Tamma.Activities.Core.EngineApiClient.AddEngineApiClient(builder.Services);

// Story 44-7 AC3 / D4 — fail-loud keyed work-intake source registry
// (platform-issue + native tracker). Validated at startup so an unknown
// Intake:Sources configuration name fails fast rather than at first tick.
builder.Services.AddSingleton<Tamma.Activities.ADL.IWorkIntakeSource, Tamma.Activities.ADL.PlatformIssueIntakeSource>();
builder.Services.AddSingleton<Tamma.Activities.ADL.IWorkIntakeSource, Tamma.Activities.ADL.TrackerIntakeSource>();
builder.Services.AddSingleton<Tamma.Activities.ADL.WorkIntakeSourceRegistry>(sp =>
{
    var registry = new Tamma.Activities.ADL.WorkIntakeSourceRegistry(
        sp.GetServices<Tamma.Activities.ADL.IWorkIntakeSource>());
    var configured = Tamma.Activities.ADL.WorkIntakeSourceRegistry.ReadConfiguredSourceNames(
        sp.GetService<IConfiguration>());
    _ = registry.ResolveConfigured(configured);
    return registry;
});

// Wave C.4 §4 — per-process health monitor for TammaApiClient. Singleton
// so the rolling 5-min window is shared across every call site. Fires
// PLATFORM.API.UNHEALTHY via IAlertEventEmitter when sustained failures
// cross threshold. Only wired if alerts are registered (Scoped
// IAlertEventEmitter resolved per-call via IServiceProvider).
builder.Services.AddSingleton<Tamma.Activities.LlmCall.TammaApiHealthMonitor>(sp =>
    new Tamma.Activities.LlmCall.TammaApiHealthMonitor(
        new Tamma.Activities.LlmCall.ScopedAlertEventEmitter(sp),
        sp.GetService<TimeProvider>()));

// Story 32-5 (AC9) — the agentic tool-loop tool catalog (IToolExecutor* +
// IToolExecutorRegistry) was REMOVED from the engine. The loop now runs in
// Tamma.Api (where the request-scoped provider key is resolved), so the tool
// executors are registered there, not here.

// ─── Epic 19: Agent dispatch services (stories 19-2 / 3 / 4 / 5) ───────
//
// Story 38-2 (Class-C cutover): the engine NO LONGER resolves the co-hosted,
// credential-holding IGitHubActionsClient — the former NullGitHubActionsClient
// registration is REMOVED. The three phase services below are now thin
// TammaApiClient clients (registered at AddHttpClient<TammaApiClient> above);
// every workflow_dispatch / poll / collect goes over the wire to Tamma.Api's
// /api/v1/agent-dispatch endpoints, where the per-repo GitHub App installation
// token lives, the tenant↔repo guard runs, and the audit event is emitted.

// Real engine→API platform-events publisher. The tenant-lifecycle activities
// (TenantLifecycleActivity / CleanupStepActivity /
// EmitCleanupTerminalEventActivity) resolve IPlatformEventPublisher via
// GetRequiredService. EngineApiPlatformEventPublisher POSTs to
// POST /api/engine/platform-events (Task 3 of the engine→platform_events
// callback plan) so the 13 emitters that previously dropped events now
// land durably. On POST failure it degrades to WARN+null (never throws)
// so lifecycle workflows complete even when the callback is briefly
// unavailable. This is DISTINCT from the tenant domain_events drain, which
// flows through POST /api/engine/events + the event-persistence middleware.
// NullPlatformEventPublisher is kept below (documents the seam; may be used
// in tests).
Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
    .TryAddSingleton<Tamma.Data.Abstractions.IPlatformEventPublisher,
        Tamma.Activities.TenantLifecycle.EngineApiPlatformEventPublisher>(builder.Services);

// Story 29-6 — engine-side rotation audit emitter. RotateSecretWorkflow runs
// HERE (the engine), and RotateSecretSagaActivity resolves
// IRotationAuditEmitter via GetRequiredService. The concrete RotationAuditEmitter
// lives in Tamma.Api (it forwards to IPlatformEventPublisher) and can't be
// referenced from the engine — so without this registration the resolve threw
// "No service for type IRotationAuditEmitter" and crashed the saga, losing the
// audit trail. DrainRotationAuditEmitter maps each rotation event to a
// TammaEvent on the workflow's tamma:events list (via the ambient
// RotationAuditDrainScope the saga opens) so the events ride the durable DCB
// drain (EventPersistenceMiddleware) → POST /api/engine/events → domain_events,
// matching the EventType + tag keys the Api-side emitter produces.
builder.Services.AddSingleton<Tamma.Activities.SecretsRotation.Contracts.IRotationAuditEmitter,
    Tamma.Activities.SecretsRotation.Activities.DrainRotationAuditEmitter>();

if (cellCapabilities.AllowsGitHubActionsDispatch)
{
    builder.Services.AddScoped<Tamma.Activities.AgentDispatch.IAgentDispatchService,
        Tamma.Activities.AgentDispatch.AgentDispatchService>();
    builder.Services.AddScoped<Tamma.Activities.AgentDispatch.IAgentMonitorService,
        Tamma.Activities.AgentDispatch.AgentMonitorService>();
    builder.Services.AddScoped<Tamma.Activities.AgentDispatch.IAgentResultCollectorService,
        Tamma.Activities.AgentDispatch.AgentResultCollectorService>();
}
else
{
    builder.Services.AddScoped<Tamma.Activities.AgentDispatch.IAgentDispatchService,
        Tamma.Activities.BrainCell.DesktopPoolUnsupportedAgentDispatchService>();
    builder.Services.AddScoped<Tamma.Activities.AgentDispatch.IAgentMonitorService,
        Tamma.Activities.BrainCell.DesktopPoolUnsupportedAgentMonitorService>();
    builder.Services.AddScoped<Tamma.Activities.AgentDispatch.IAgentResultCollectorService,
        Tamma.Activities.BrainCell.DesktopPoolUnsupportedAgentResultCollectorService>();
}
builder.Services.AddSingleton<Tamma.Activities.AgentDispatch.IProcessRunner,
    Tamma.Activities.AgentDispatch.DefaultProcessRunner>();
builder.Services.AddScoped<Tamma.Activities.AgentDispatch.GitHubActionsExecutor>();
// Story 40-2 — early-completion buffer for WaitForAgentRunActivity: a completion
// signal that finds no committed bookmark yet is recorded here and consumed by the
// wait (before/after registering, and on its post-commit reconcile timer).
builder.Services.AddSingleton<Tamma.Activities.AgentDispatch.PendingAgentRunCompletionBuffer>();
// Story 40-3 — reconcile-after-persist: a completion buffered by AgentRunResumeEndpoint
// (it beat the bookmark commit) is resumed once the bookmark is actually saved.
builder.Services.AddNotificationHandler<Tamma.ElsaServer.Handlers.ReconcileBufferedAgentRunHandler>();

// 2026-08-13 (engine-driven E2E run 39) — the self-merge race buffer: a
// merged-PR webhook that arrives BEFORE WaitForPRMerged registers its bookmark
// is recorded here by PrMergedResumeEndpoint and consumed by the wait at
// registration (reconcile-on-register). Singleton on purpose: the buffer
// bridges an in-process ordering race; the durable 12h SLA stays the
// restart-safe exception path.
builder.Services.AddSingleton<Tamma.Activities.ADL.PendingPrMergeBuffer>();
// The wait's own buffer checks cannot see a webhook that lands after them but
// before the workflow commits its bookmark; this handler re-checks the buffer
// once the bookmark is actually persisted and queues the resume.
builder.Services.AddNotificationHandler<Tamma.ElsaServer.Handlers.ReconcileBufferedPrMergeHandler>();
// Review of #758 (rounds 2 and 3): a document decision saved before its gate was stored is
// delivered once the gate is stored; the sweep delivers it again after a restart.
builder.Services.AddNotificationHandler<Tamma.ElsaServer.Handlers.ReconcileEarlyDocumentDecisionHandler>();
builder.Services.AddHostedService<Tamma.ElsaServer.Handlers.EarlyDocumentDecisionSweep>();

// Story 28-5 AC4 — optional pre-drop tenant backup (pg_dump). Disabled
// by default; the DeleteTenantWorkflow's BackupTenantDatabaseActivity
// reads this to decide whether to snapshot before DROP DATABASE.
builder.Services.AddOptions<Tamma.Activities.TenantLifecycle.TenantBackupOptions>()
    .Configure(opts =>
        builder.Configuration
            .GetSection(Tamma.Activities.TenantLifecycle.TenantBackupOptions.SectionName)
            .Bind(opts));

// Security services (Epic 11 — LLM injection hardening).
// Story 32-5 (AC9): IContentSanitizer was REMOVED from the engine — input-prompt
// sanitization runs SERVER-SIDE in ManagedAgent (Tamma.Api), where the tool loop
// now executes. IErrorRedactor is KEPT — RecordDiagnostics* and the tenant
// cleanup classifier (engine-resident) still redact error strings with it.
builder.Services.AddSingleton<IErrorRedactor, ErrorRedactor>();

// Provider allowlist (Story 11.5 — fail-closed guards)
builder.Services.Configure<ProviderAllowlistOptions>(
    builder.Configuration.GetSection("Security:ProviderAllowlist"));
builder.Services.AddSingleton<ProviderAllowlist>();

// 2026-08-13 (Epic 31 P5 follow-up) — the OPT-IN scripted LLM provider, engine
// side. The engine never serves scripted responses (the responder lives in
// Tamma.Api); all it does here is ALLOW-LIST the "scripted" key so the
// LlmCallWorkflow provider chain can name it (Llm:DefaultProviderChain /
// caller / agent-config chains — see LlmProviderChainHelper). Default: no-op.
// Flag on + any SaaS/production signal ⇒ the engine REFUSES TO START (the same
// structural guard as the API host).
if (ScriptedProviderPosture.AssertAllowed(builder.Configuration))
{
    builder.Services.PostConfigure<ProviderAllowlistOptions>(o =>
    {
        if (!o.AdditionalProviders.Contains(
                ScriptedProviderPosture.ProviderKey, StringComparer.OrdinalIgnoreCase))
        {
            o.AdditionalProviders.Add(ScriptedProviderPosture.ProviderKey);
        }
    });
}

// Story 32-5 (AC9) — the engine holds NO LLM provider key.
//
// The 32-3 engine credential-resolver wiring was DELETED here: after the Epic-32
// pivot a workflow STEP never calls an external provider. Every LLM call routes
// through POST /api/v1/llm/call in Tamma.Api (via TammaApiClient.CallLlmAsync),
// which holds the request-scoped credential, gates, runs the agentic tool loop
// server-side, and meters. The CallLlm activities and the TDD/ADL/Debug/AI
// callers are thin clients over that endpoint.
//
// Consequently the provider-side collaborators that only ever fed the in-engine
// loop are NO LONGER registered in the engine — they live in the API process
// where the runner now executes: the content sanitizer, the tool-call validator
// + action gate, the tool-executor catalog + registry, the context compactor,
// and the tool-loop runner. (IErrorRedactor is KEPT — it is still used by
// RecordDiagnostics* and the tenant-lifecycle cleanup path. ProviderAllowlist is
// KEPT — LlmCallWorkflow still filters the provider chain through it; no key.)

// Health checks: no cell reports healthy until its claim-fence schema is ready, and a Brain cell also
// waits for its seat-erasure schema and triggers, so a permission or schema failure stops a rolling
// deploy at the first cell.
var healthChecks = builder.Services.AddHealthChecks()
    .AddCheck("claim-fence", () =>
        runClaimFence.IsReady
            ? Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy()
            : Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Unhealthy(
                runClaimFence.FailureReason ?? "Claim fence schema is not initialized."));
if (brainCell.Enabled)
{
    healthChecks.AddTypeActivatedCheck<Tamma.ElsaServer.BrainCell.SeatErasureHealthCheck>("seat-erasure");
    healthChecks.AddTypeActivatedCheck<Tamma.ElsaServer.BrainInstanceIdHealthCheck>("brain-instance-ids");
}

// Seed workflow definitions from code / JSON at startup (serialized across pool cells via Postgres advisory lock)
builder.Services.AddHostedService<Tamma.ElsaServer.WorkflowSeeder>();

var app = builder.Build();

// NB: the DCB-event drain is wired at AddElsa build time via
// elsa.UseWorkflows(w => w.UseTammaEventPersistence()) above — it must APPEND
// to the Elsa default activity/workflow pipelines, not replace them, or the
// activity invoker is dropped and every workflow becomes a no-op.

app.UseCors();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseWorkflowsApi();
app.UseWorkflows();
app.UseStaticFiles();
app.MapHealthChecks("/health");

// IMPORTANT-2 — in-process resume seam for the merge-approval human gate.
// Tamma.Api's tenant-scoped, RBAC-gated POST /api/adl/merge-approval/resume
// forwards here; this endpoint looks up the gate's tenant+repo-scoped named
// bookmark and runs the owning instance with the {decision,feedback,approver}
// payload injected as input.
//
// SECURITY C3 — this is an engine control surface (it can drive a real merge).
// It MUST NOT be drivable unauthenticated from the public internet. We require
// an authenticated caller: the only legitimate caller is the Tamma.Api→engine
// hop, which presents the Elsa admin API key (Authorization: ApiKey ...) that
// UseAdminApiKey() validates into an authenticated principal. Anonymous public
// callers fail .RequireAuthorization() with 401. The route is ALSO excluded
// from the public nginx /elsa/api/ block (internal hop only) — defense in depth.
// The C1/C2 tenant/repo constraints are enforced inside the handler via the
// bookmark name.
app.MapPost("/elsa/api/adl/merge-approval/resume",
    Tamma.ElsaServer.Endpoints.MergeApprovalResumeEndpoint.Resume)
    .RequireAuthorization();

// Story 43-14 (D3) — the LOCATE half of the seam: find the bookmark + its run
// correlation WITHOUT running, so Tamma.Api can mint the merge-composite
// correlation-standing grant BEFORE it resumes (Resume runs the merge
// synchronously; a mint after would lose the race). Same auth as resume.
app.MapPost("/elsa/api/adl/merge-approval/locate",
    Tamma.ElsaServer.Endpoints.MergeApprovalResumeEndpoint.Locate)
    .RequireAuthorization();

// Completeness audit P0 item 3 — in-process resume seam for the deployment
// pipeline's production-approval human gate. Tamma.Api's tenant-scoped,
// RBAC-gated POST /api/adl/deploy-approval/resume forwards here; this endpoint
// looks up the gate's tenant+repo+SHA-scoped named bookmark and runs the owning
// instance with the {decision,feedback,approver} payload injected. Same
// engine-control-surface / RequireAuthorization rationale as the merge gate.
app.MapPost("/elsa/api/adl/deploy-approval/resume",
    Tamma.ElsaServer.Endpoints.DeploymentApprovalResumeEndpoint.Resume)
    .RequireAuthorization();

// Story 43-14 (D3) — LOCATE half for the deploy gate (mint deploy-tail grants
// before resume). Same auth as resume.
app.MapPost("/elsa/api/adl/deploy-approval/locate",
    Tamma.ElsaServer.Endpoints.DeploymentApprovalResumeEndpoint.Locate)
    .RequireAuthorization();

// db flow — resume a database step waiting for a person (WaitForDbApprovalActivity).
// Tamma.Api's owner/admin-only POST /api/adl/db-approval/resume forwards here with the
// caller's tenant and the server-derived approver. Engine service only.
app.MapPost("/elsa/api/adl/db-approval/resume",
    Tamma.ElsaServer.Endpoints.DbApprovalResumeEndpoint.Resume)
    .RequireAuthorization();

// Follow-up #15 — in-process resume seam for the blocker-diagnosis progressive
// resolution ladder. Tamma.Api's RBAC-gated, tenant-scoped POST /api/adl/blocker/resume
// forwards here (after verifying the caller's tenant OWNS the mentorship session);
// this endpoint looks up the session-scoped progress / escalation bookmark and runs the
// owning instance with the {ProgressDetected,...} / {Resolved,SeniorResponse} payload
// injected. It closes the "Resolved terminal is unreachable in production" gap called out
// in BlockerDiagnosisWorkflow. Same engine-control-surface / RequireAuthorization rationale
// as the merge/deploy gates.
app.MapPost("/elsa/api/adl/blocker/resume",
    Tamma.ElsaServer.Endpoints.BlockerResumeEndpoint.Resume)
    .RequireAuthorization();

// Story 3.5 — in-process resume seam for the clarifying-questions workflow's
// human-answer gate. Tamma.Api's RBAC-gated, tenant-scoped POST /api/adl/clarify/resume
// forwards here; this endpoint looks up the tenant+session-scoped
// clarify-answers-{tenant}-{session} bookmark and runs the owning instance with the
// {Answered, Answers} payload injected. Same engine-control-surface /
// RequireAuthorization rationale as the merge/deploy/blocker gates.
app.MapPost("/elsa/api/adl/clarify/resume",
    Tamma.ElsaServer.Endpoints.ClarifyResumeEndpoint.Resume)
    .RequireAuthorization();

// Story 3.7 — in-process resume seam for the design-proposal workflow's human review
// gate. Tamma.Api's RBAC-gated, tenant-scoped POST /api/adl/design/resume forwards here;
// this endpoint looks up the tenant+session-scoped design-approval-{tenant}-{session}
// bookmark and runs the owning instance with the {Approved, Feedback} payload injected
// (the gate branches Approved/Rejected off the flag). Same engine-control-surface /
// RequireAuthorization rationale as the merge/deploy/blocker/clarify gates.
app.MapPost("/elsa/api/adl/design/resume",
    Tamma.ElsaServer.Endpoints.DesignResumeEndpoint.Resume)
    .RequireAuthorization();

// Story 39-8 — in-process resume seam for the ONE generic document-decision gate.
// Tamma.Api's RBAC-gated, tenant-scoped POST /api/documents/decisions/{sessionId}/resume
// forwards here; this endpoint looks up the tenant+session-scoped
// document-decision-{tenant}-{session} bookmark and runs the owning instance with the
// {DecisionJson, Feedback, DeciderId, DeciderDisplay, Channel, RulesReference} payload
// injected (the gate maps DecisionJson onto the 39-5 AcceptanceDecision and branches
// Accept/RequestRevision/Reject/Escalate off it). Same engine-control-surface /
// RequireAuthorization rationale as the merge/deploy/blocker/clarify/design gates.
app.MapPost("/elsa/api/documents/decision/resume",
    Tamma.ElsaServer.Endpoints.DocumentDecisionResumeEndpoint.Resume)
    .RequireAuthorization();

// Story 39-13 — in-process resume seam for the ONE generic domain-input gate
// (WaitForDocumentInputActivity). The legacy POST /api/adl/clarify/resume forwards here (via
// ClarifyResumeEndpoint's adapter); this endpoint looks up the tenant+session-scoped
// document-input-{tenant}-{session} bookmark and runs the owning instance with the
// {Received, InputJson} payload injected. Same engine-control-surface / RequireAuthorization
// rationale as the merge/deploy/blocker/clarify/design/decision gates.
app.MapPost("/elsa/api/documents/input/resume",
    Tamma.ElsaServer.Endpoints.DocumentInputResumeEndpoint.Resume)
    .RequireAuthorization();

// Issue-reply resume: Tamma.Api's issue-comment webhook handler forwards a person's reply on
// the issue here; the endpoint resumes the clarification wait armed on the tenant+repo+issue
// issue-reply-{tenant}-{repo}-{n} bookmark (WaitForDocumentInputActivity's second resume path).
// Same auth model and engine-internal ungoverned-route accounting as the pr-merged resume seam.
app.MapPost("/elsa/api/adl/issue-reply/resume",
    Tamma.ElsaServer.Endpoints.IssueReplyResumeEndpoint.Resume)
    .RequireAuthorization();

// pr-review-feedback start: Tamma.Api's pull_request_review webhook handler (and later a
// Desktop or dashboard trigger) starts one run per PR here. Same auth model and engine-internal
// ungoverned-route accounting as the resume seams above.
app.MapPost("/elsa/api/adl/review-feedback/start",
    Tamma.ElsaServer.Endpoints.ReviewFeedbackStartEndpoint.Start)
    .RequireAuthorization();

// release start: a person's command (dashboard, CLI, or a service on their behalf) starts one
// release run per repository here. A tenant schedule starts the same workflow through
// scheduled_triggers. Same auth model and engine-internal ungoverned-route accounting as above.
app.MapPost("/elsa/api/adl/release/start",
    Tamma.ElsaServer.Endpoints.ReleaseStartEndpoint.Start)
    .RequireAuthorization();

// access flows — a tenant owner/admin answers a server-access or user-data-access request.
// Tamma.Api's POST /api/access/requests/{requestId}/decision forwards here with the caller's
// tenant, the server-derived approver and the org's member count. Same auth model as above.
app.MapPost("/elsa/api/adl/access-approval/resume",
    Tamma.ElsaServer.Endpoints.AccessApprovalResumeEndpoint.Resume)
    .RequireAuthorization();
// emergency-rollback (Story 41-31) — a tenant owner/admin approves or rejects rolling production
// back. Tamma.Api's POST /api/adl/rollback-approval/resume forwards here with the caller's tenant
// and the server-derived approver. Same auth model as above.
app.MapPost("/elsa/api/adl/rollback-approval/resume",
    Tamma.ElsaServer.Endpoints.RollbackApprovalResumeEndpoint.Resume)
    .RequireAuthorization();
// project-setup: a tenant owner/admin starts setup for a repository and answers its
// conventions wait. Tamma.Api's POST /api/project-setup/{start,conventions} forward here with
// the caller's tenant. Same auth model and engine-internal ungoverned-route accounting as above.
app.MapPost("/elsa/api/adl/project-setup/start",
    Tamma.ElsaServer.Endpoints.ProjectSetupEndpoints.Start)
    .RequireAuthorization();
app.MapPost("/elsa/api/adl/project-setup/conventions",
    Tamma.ElsaServer.Endpoints.ProjectSetupEndpoints.AnswerConventions)
    .RequireAuthorization();

// Epic 31 P3 (DG-5) — the engine-side half of the CI completion poller.
// Tamma.Api's CiCompletionPollerService enumerates suspended CI-result waits
// here (the WaitForCIResultsActivity bookmark under the common
// "ci-result-wait" stimulus name), polls each run's status through the
// tenant's resolved platform driver API-side, and posts the terminal result
// back to the resume endpoint, which runs the owning instance from the exact
// bookmark id. A burned bookmark (timeout won the race) answers 404 — a late
// resume can never double-advance. Same engine-control-surface /
// RequireAuthorization rationale as the merge/deploy/blocker resume seams.
app.MapGet("/elsa/api/ci/waits",
    Tamma.ElsaServer.Endpoints.CiWaitEndpoints.ListWaits)
    .RequireAuthorization();
app.MapPost("/elsa/api/ci/waits/resume",
    Tamma.ElsaServer.Endpoints.CiWaitEndpoints.Resume)
    .RequireAuthorization();

// Epic 31 P4 M2 (DG-6) — merged-PR webhook resume: Tamma.Api's platform
// webhook handlers (GitHub pull_request.closed(merged=true), Gitea/Forgejo
// equivalent, GitLab merge_request action=merge) forward here to resume the
// cycle's WaitForPRMerged wait on the Merged edge with the mergeSha. The 12h
// TimedOut SLA stays as the exception path. Bookmark lookup is tenant+repo-
// qualified (the merge-approval C1/C2 convention) with a legacy unqualified
// fallback bounded by the 12h SLA transition window; ambiguity refuses (409).
// Same engine-control-surface / RequireAuthorization rationale — and the same
// ungoverned-route accounting — as the merge/deploy/CI resume seams: this is
// engine-internal surface reached only over the authenticated Tamma.Api→engine
// hop, outside the Tamma.Api host the coverage sweep pins (its declared
// engine-HTTP blind spot, GovernanceHostFixture docs; accounted 2026-08-08).
app.MapPost("/elsa/api/adl/pr-merged/resume",
    Tamma.ElsaServer.Endpoints.PrMergedResumeEndpoint.Resume)
    .RequireAuthorization();

// Story 40-3 (AC3) — agent-run resume seam: Tamma.Api's AgentRunResumer (driven by the
// workflow_run.completed webhook + the durable agent_run_waits row) resumes the
// WaitForAgentRunActivity bookmark here. Same auth model and same engine-internal
// ungoverned-route accounting as the pr-merged / CI-wait resume seams above.
app.MapPost("/elsa/api/agent-runs/resume",
    Tamma.ElsaServer.Endpoints.AgentRunResumeEndpoint.Resume)
    .RequireAuthorization();
// A person's re-run of an agent run held after a model_unavailable stop. Tamma.Api's
// RBAC-gated, tenant-scoped POST /api/adl/agent-run/rerun forwards here with the caller's
// tenant folded into the recomputed bookmark name. Same auth model as the resume seam above.
app.MapPost("/elsa/api/agent-runs/rerun",
    Tamma.ElsaServer.Endpoints.AgentRunRerunEndpoint.Rerun)
    .RequireAuthorization();
app.MapGet("/elsa/api/agent-runs/reconciliation-inventory",
    Tamma.ElsaServer.Endpoints.AgentRunReconciliationEndpoint.GetInventory)
    .RequireAuthorization();

// Wave 15A — the tamma-brain cell surface. Mapped only when enabled; every POST is gated by
// BrainCellAuthFilter (pool/cell 403, HMAC-SHA256 + 30 s freshness 401, caller 400). These
// routes carry no Elsa auth on purpose: the gateway's per-pool HMAC IS the authentication,
// and the cell must listen on the internal network only (no public ingress).
Tamma.ElsaServer.Endpoints.BrainCellEndpoints.MapBrainCellEndpoints(app, brainCell);
if (brainCell.Enabled)
    Log.Information("Brain cell enabled: pool={Pool} cell={CellId}", brainCell.Pool.ToString().ToLowerInvariant(), brainCell.CellId);

app.UseSerilogRequestLogging();

Log.Information("Tamma ELSA Server starting up...");

app.Run();
