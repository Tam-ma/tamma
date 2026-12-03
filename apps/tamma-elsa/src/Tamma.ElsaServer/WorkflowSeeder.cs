using System.Security.Cryptography;
using System.Text;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Management.Models;
using Medallion.Threading;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer;

/// <summary>
/// Tracks when startup workflow seeding has completed so readiness probes
/// (<c>/internal/brain/v1/health</c>) stay 503 until seeded definitions are published in Postgres.
/// Never marks ready if seeding failed.
/// </summary>
public sealed class WorkflowSeedReadiness
{
    private volatile bool _ready;
    private volatile bool _failed;
    public bool IsReady => _ready;
    public bool HasFailed => _failed;
    public void MarkReady() => _ready = true;
    public void MarkFailed()
    {
        _ready = false;
        _failed = true;
    }
}

/// <summary>
/// Seeds workflow definitions into Elsa's persistent <see cref="IWorkflowDefinitionStore"/>
/// (Postgres in production, in-memory store in tests) as editable, versioned definitions
/// (<c>IsReadonly = false</c>, <c>MaterializerName = "Json"</c>).
///
/// <para><b>Versioning &amp; Studio edit preservation:</b></para>
/// <list type="bullet">
///   <item>First boot: seeds as version 1, published and latest.</item>
///   <item>Unchanged restart: content hash matches <c>Tamma:SeedHash</c> → skipped (no-op).</item>
///   <item>Studio edit: when an operator edits and saves/publishes in Elsa Studio, the stored
///     <c>StringData</c> hash diverges from <c>Tamma:SeedHash</c>; restarts preserve Studio's
///     version untouched unless <c>ELSA_SEED_FORCE=true</c>.</item>
///   <item>Code update (no Studio edit): publishes a new incremented version (<c>v+1</c>) while
///     leaving prior version rows in Postgres so in-flight runs stay pinned to their version.</item>
/// </list>
/// </summary>
public class WorkflowSeeder : BackgroundService
{
    public const string SeedHashPropertyKey = "Tamma:SeedHash";
    public const string SeedDistributedLockName = "tamma:workflow-seeder";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<WorkflowSeeder> _logger;
    private readonly BrainCellOptions? _brainCell;
    private readonly WorkflowSeedReadiness? _readiness;
    private readonly IDistributedLockProvider? _distributedLocks;

    public WorkflowSeeder(
        IServiceScopeFactory scopeFactory,
        IConfiguration config,
        ILogger<WorkflowSeeder> logger,
        BrainCellOptions? brainCell = null,
        WorkflowSeedReadiness? readiness = null,
        IDistributedLockProvider? distributedLocks = null)
    {
        _scopeFactory = scopeFactory;
        _config = config;
        _logger = logger;
        _brainCell = brainCell;
        _readiness = readiness;
        _distributedLocks = distributedLocks;
    }

    /// <summary>Code-first workflows materialized into the DB so they are editable in Elsa Studio.</summary>
    public static IReadOnlyList<IWorkflow> CodeSeededWorkflows() => new IWorkflow[]
    {
        new DesktopIssueCycleWorkflow(),
        new DesktopSubtaskWorkflow(),
        new DesktopTriageWorkflow(),
        // A child of desktop-issue-cycle in any pool; a root only in the Desktop pool (the bridge checks).
        new DesktopCodingWorkflow(),
    };

    /// <summary>Code-first workflows seeded only into Desktop-pool cells (no other host registers them).</summary>
    public static IReadOnlyList<IWorkflow> DesktopOnlySeededWorkflows() => new IWorkflow[]
    {
        new DesktopRequirementsWorkflow(),
        new DesktopDebugWorkflow(),
    };

    /// <summary>The code-first workflows a host seeds: Desktop cells also get the Desktop-only ones.</summary>
    public static IReadOnlyList<IWorkflow> SeededWorkflowsFor(bool desktopCell)
        => desktopCell ? CodeSeededWorkflows().Concat(DesktopOnlySeededWorkflows()).ToList() : CodeSeededWorkflows();

    /// <summary>Workflow types owned by <see cref="WorkflowSeeder"/> (excluded from read-only CLR registration).</summary>
    public static IReadOnlySet<Type> CodeSeededWorkflowTypes { get; } = new HashSet<Type>
    {
        typeof(DesktopIssueCycleWorkflow),
        typeof(DesktopSubtaskWorkflow),
        typeof(DesktopTriageWorkflow),
        typeof(DesktopRequirementsWorkflow),
        typeof(DesktopCodingWorkflow),
        typeof(DesktopDebugWorkflow),
    };

    protected override Task ExecuteAsync(CancellationToken ct)
        => RunSeedLoopAsync(maxAttempts: 15, retryDelay: TimeSpan.FromSeconds(2), ct);

    internal async Task RunSeedLoopAsync(int maxAttempts, TimeSpan retryDelay, CancellationToken ct)
    {
        var force = string.Equals(
            Environment.GetEnvironmentVariable("ELSA_SEED_FORCE") ?? _config["Elsa:Seed:Force"],
            "true",
            StringComparison.OrdinalIgnoreCase);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await SeedAllAsync(force, ct).ConfigureAwait(false);
                _readiness?.MarkReady();
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex,
                    "Workflow seeding attempt {Attempt}/{Max} failed; retrying in {DelayMs}ms",
                    attempt, maxAttempts, (int)retryDelay.TotalMilliseconds);
                await Task.Delay(retryDelay, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Workflow seeding failed after {Max} attempts; cell will remain not-ready (503)", maxAttempts);
                _readiness?.MarkFailed();
                return;
            }
        }
    }

    /// <summary>Seeds all code-defined Desktop workflows (and JSON workflows on non-Desktop hosts).</summary>
    public async Task SeedAllAsync(bool force = false, CancellationToken ct = default)
    {
        // Serialize seeding across multiple cells sharing one pool Postgres database
        // (e.g. desktop-cell-1 + desktop-cell-2 booting simultaneously).
        IAsyncDisposable? seedLock = null;
        if (_distributedLocks is not null)
        {
            seedLock = await _distributedLocks
                .AcquireLockAsync(SeedDistributedLockName, TimeSpan.FromSeconds(60), ct)
                .ConfigureAwait(false);
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var builderFactory = scope.ServiceProvider.GetRequiredService<IWorkflowBuilderFactory>();
            var activitySerializer = scope.ServiceProvider.GetRequiredService<IActivitySerializer>();
            var definitionStore = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var publisher = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
            var importer = scope.ServiceProvider.GetService<IWorkflowDefinitionImporter>();
            var apiSerializer = scope.ServiceProvider.GetService<IApiSerializer>();

            // Desktop cells host Desktop workflows only; SaaS/standalone also seed JSON files from disk.
            var isDesktopCell = _brainCell is { Enabled: true, Pool: CellPool.Desktop };
            foreach (var codeWorkflow in SeededWorkflowsFor(isDesktopCell))
            {
                await SeedCodeWorkflowAsync(
                    codeWorkflow, builderFactory, activitySerializer, definitionStore, publisher, force, ct)
                    .ConfigureAwait(false);
            }
            if (!isDesktopCell && importer is not null && apiSerializer is not null)
            {
                await SeedJsonDirectoryAsync(definitionStore, importer, apiSerializer, force, ct)
                    .ConfigureAwait(false);
            }

            _logger.LogInformation("Workflow seeding complete (force={Force}, desktopCell={Desktop})", force, isDesktopCell);
        }
        finally
        {
            if (seedLock is not null)
                await seedLock.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<WorkflowDefinition?> SeedCodeWorkflowAsync(
        IWorkflow codeWorkflow,
        IWorkflowBuilderFactory builderFactory,
        IActivitySerializer activitySerializer,
        IWorkflowDefinitionStore definitionStore,
        IWorkflowDefinitionPublisher publisher,
        bool force,
        CancellationToken ct)
    {
        var workflowBuilder = builderFactory.CreateBuilder();
        var workflow = await workflowBuilder.BuildWorkflowAsync(codeWorkflow, ct).ConfigureAwait(false);
        var definitionId = workflow.Identity.DefinitionId;
        var name = workflow.WorkflowMetadata.Name ?? definitionId;
        var stringData = activitySerializer.Serialize(workflow.Root);
        var seedHash = ComputeSha256(stringData);

        var existing = await definitionStore.FindLastVersionAsync(
            new WorkflowDefinitionFilter { DefinitionId = definitionId }, ct).ConfigureAwait(false);

        if (existing is not null && !force)
        {
            var isJsonMaterialized = string.Equals(
                existing.MaterializerName,
                JsonWorkflowMaterializer.MaterializerName,
                StringComparison.OrdinalIgnoreCase);

            // Rows written by code-first CLR registration (e.g. #587's AddWorkflow<T>() with
            // MaterializerName == "CLR" or a CLR provider name) came from code, NOT Elsa Studio.
            // Supersede them with an editable, SeedHash-tracked JSON v+1 definition.
            if (isJsonMaterialized)
            {
                var storedSeedHash = ReadCustomString(existing.CustomProperties, SeedHashPropertyKey);
                var actualDataHash = ComputeSha256(existing.StringData ?? string.Empty);

                if (string.Equals(storedSeedHash, seedHash, StringComparison.Ordinal)
                    && string.Equals(actualDataHash, seedHash, StringComparison.Ordinal))
                {
                    _logger.LogInformation(
                        "Workflow '{Name}' ({Id}) v{Version} already matches seed hash — skipping",
                        name, definitionId, existing.Version);
                    return existing;
                }

                // If an operator edited this JSON definition in Elsa Studio, its stored StringData
                // hash diverges from Tamma:SeedHash (or was authored directly in Studio without a
                // seed hash). Preserve Studio edits across restarts.
                var editedInStudio = storedSeedHash is null
                    || !string.Equals(storedSeedHash, actualDataHash, StringComparison.Ordinal);
                if (editedInStudio)
                {
                    _logger.LogInformation(
                        "Workflow '{Name}' ({Id}) v{Version} has Studio edits — preserving across restart (set ELSA_SEED_FORCE=true to supersede)",
                        name, definitionId, existing.Version);
                    return existing;
                }
            }
            else
            {
                _logger.LogInformation(
                    "Workflow '{Name}' ({Id}) v{Version} uses non-JSON materializer '{Materializer}' — taking over with editable JSON definition",
                    name, definitionId, existing.Version, existing.MaterializerName ?? "(null)");
            }
        }

        WorkflowDefinition draft;
        if (existing is null)
        {
            draft = await publisher.NewAsync(workflow.Root, ct).ConfigureAwait(false);
        }
        else
        {
            // GetDraftAsync clones the latest published version into a brand-new draft version (v+1),
            // leaving prior version rows intact in Postgres so in-flight instances keep their pinned version.
            draft = await publisher.GetDraftAsync(definitionId, VersionOptions.Latest, ct).ConfigureAwait(false)
                    ?? await publisher.NewAsync(workflow.Root, ct).ConfigureAwait(false);
        }

        draft.DefinitionId = definitionId;
        draft.Name = name;
        draft.Description = workflow.WorkflowMetadata.Description;
        draft.Variables = workflow.Variables;
        draft.Inputs = workflow.Inputs;
        draft.Outputs = workflow.Outputs;
        draft.Outcomes = workflow.Outcomes;
        draft.Options = workflow.Options;
        draft.MaterializerName = JsonWorkflowMaterializer.MaterializerName;
        draft.ProviderName = null;
        draft.IsReadonly = false;
        draft.IsSystem = false;
        draft.StringData = stringData;
        draft.CustomProperties[SeedHashPropertyKey] = seedHash;

        var publishResult = await publisher.PublishAsync(draft, ct).ConfigureAwait(false);
        if (!publishResult.Succeeded)
        {
            var errors = string.Join("; ", publishResult.ValidationErrors.Select(e => e.Message));
            throw new InvalidOperationException(
                $"Failed to publish seeded workflow '{definitionId}': {errors}");
        }

        _logger.LogInformation(
            "Seeded workflow '{Name}' ({Id}) as published v{Version} (editable in Studio)",
            name, definitionId, draft.Version);
        return draft;
    }

    private async Task SeedJsonDirectoryAsync(
        IWorkflowDefinitionStore definitionStore,
        IWorkflowDefinitionImporter importer,
        IApiSerializer apiSerializer,
        bool force,
        CancellationToken ct)
    {
        var workflowsDir = Environment.GetEnvironmentVariable("ELSA_WORKFLOWS_DIR")
                           ?? "/app/workflows";

        if (!Directory.Exists(workflowsDir))
        {
            _logger.LogInformation("No workflows directory at {Dir}, skipping JSON seed", workflowsDir);
            return;
        }

        var files = Directory.GetFiles(workflowsDir, "*.json");
        if (files.Length == 0)
        {
            _logger.LogInformation("No workflow JSON files in {Dir}", workflowsDir);
            return;
        }

        foreach (var file in files)
        {
            var fileName = Path.GetFileName(file);
            try
            {
                var json = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
                var model = apiSerializer.Deserialize<WorkflowDefinitionModel>(json);
                if (model is null || string.IsNullOrWhiteSpace(model.DefinitionId))
                {
                    _logger.LogWarning("Skipping {File}: invalid or missing definitionId", fileName);
                    continue;
                }

                var existing = await definitionStore.FindLastVersionAsync(
                    new WorkflowDefinitionFilter { DefinitionId = model.DefinitionId }, ct).ConfigureAwait(false);
                if (existing is not null && !force)
                {
                    _logger.LogInformation(
                        "JSON workflow '{Name}' ({Id}) v{Version} exists — skipping (set ELSA_SEED_FORCE=true to supersede)",
                        model.Name ?? fileName, model.DefinitionId, existing.Version);
                    continue;
                }

                await importer.ImportAsync(new SaveWorkflowDefinitionRequest
                {
                    Model = model,
                    Publish = true,
                }, ct).ConfigureAwait(false);

                _logger.LogInformation(
                    "Seeded JSON workflow '{Name}' ({Id}) from {File}",
                    model.Name ?? fileName, model.DefinitionId, fileName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to seed JSON workflow from {File}", fileName);
            }
        }
    }

    public static string ComputeSha256(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string? ReadCustomString(IDictionary<string, object>? props, string key)
    {
        if (props is null || !props.TryGetValue(key, out var val) || val is null) return null;
        return DesktopStepMailbox.ExtractString(val);
    }
}
