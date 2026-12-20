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
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Elsa.Workflows.Activities;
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
/// <para>With Brain flows from the store (<see cref="BrainFlowStoreOptions"/>), it seeds the last good
/// set, then checks the store at startup and on an interval and seeds what is new. The store's
/// versions win over Studio edits there.</para>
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
    private readonly BrainFlowStoreReader? _flowStore;
    private readonly TimeProvider _time;

    public WorkflowSeeder(
        IServiceScopeFactory scopeFactory,
        IConfiguration config,
        ILogger<WorkflowSeeder> logger,
        BrainCellOptions? brainCell = null,
        WorkflowSeedReadiness? readiness = null,
        IDistributedLockProvider? distributedLocks = null,
        BrainFlowStoreReader? flowStore = null,
        TimeProvider? time = null)
    {
        _flowStore = flowStore;
        _time = time ?? TimeProvider.System;
        _scopeFactory = scopeFactory;
        _config = config;
        _logger = logger;
        _brainCell = brainCell;
        _readiness = readiness;
        _distributedLocks = distributedLocks;
    }

    /// <summary>Stamped on each seeded row: the Brain flow file version it came from (<see cref="BrainFlowKeys.FlowVersion"/>).</summary>
    public const string FlowVersionPropertyKey = BrainFlowKeys.FlowVersion;

    /// <summary>The Brain flows a host seeds, as their code handles: every flow whose file lists the host's pool.</summary>
    public static IReadOnlyList<IWorkflow> SeededWorkflowsFor(bool desktopCell)
        => BrainFlowCatalog.FlowIdsFor(desktopCell ? CellPool.Desktop : CellPool.Saas)
            .Select(id => BrainFlowWorkflow.Handles[id]())
            .ToList();

    /// <summary>Workflow types owned by <see cref="WorkflowSeeder"/> (excluded from read-only CLR registration).</summary>
    public static IReadOnlySet<Type> CodeSeededWorkflowTypes { get; } =
        BrainFlowWorkflow.Handles.Values.Select(make => make().GetType()).ToHashSet();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await RunSeedLoopAsync(maxAttempts: 15, retryDelay: TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        while (_flowStore is { Missing.Count: 0 } && !ct.IsCancellationRequested)
        {
            // Seeding may just have checked (no kept set); otherwise check now, the cell is already ready.
            if (_flowStore.State.Last is not null)
            {
                try { await Task.Delay(_flowStore.Refresh, _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            await CheckFlowStoreAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks the flow store once and seeds what is new. Whatever goes wrong, the cell keeps the set
    /// it has; the reason is logged and shown in <c>GET /internal/brain/v1/manifest</c>.
    /// </summary>
    internal async Task CheckFlowStoreAsync(CancellationToken ct)
    {
        var state = _flowStore!.State;
        string? failure = null;
        try
        {
            if (await _flowStore.FetchAsync(ct).ConfigureAwait(false) is { } set)
                await SeedFlowSetAsync(set, keep: true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (BrainFlowRefusedException ex)
        {
            failure = ex.Reason;
            _logger.LogWarning("Brain flow store check failed: {Reason} {What}; keeping index {Seq}",
                ex.Reason, ex.What ?? string.Empty, state.Active?.Index.Seq.ToString() ?? "(none: flows are unavailable)");
        }
        catch (Exception ex)
        {
            // Type only: a message from the database or Elsa can quote a definition.
            failure = BrainFlowReasons.CellError;
            _logger.LogError("Brain flow store check failed: {Reason} {What}; keeping index {Seq}",
                failure, ex.GetType().Name, state.Active?.Index.Seq.ToString() ?? "(none: flows are unavailable)");
        }
        state.Record(_time.GetUtcNow(), failure);
    }

    /// <summary>Seeds a verified set (its versions oldest first) and makes it what new runs start on.</summary>
    private async Task SeedFlowSetAsync(BrainFlowSet set, bool keep, CancellationToken ct)
    {
        await using var seedLock = await AcquireSeedLockAsync(ct).ConfigureAwait(false);
        using var scope = _scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var serializer = services.GetRequiredService<IActivitySerializer>();
        var definitions = services.GetRequiredService<IWorkflowDefinitionStore>();
        var publisher = services.GetRequiredService<IWorkflowDefinitionPublisher>();
        var usable = new List<BrainFlowFile>();
        foreach (var file in set.Files)
        {
            var rows = (await definitions.FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = file.FlowId }, ct)
                .ConfigureAwait(false)).ToList();
            if (RowSeededFrom(rows, file) is not null)
            {
                usable.Add(file);
                continue;
            }
            var workflow = BrainFlowLoader.Load(file, services);
            if (SameFlowWithoutHash(rows, file, ComputeSha256(serializer.Serialize(workflow.Root))) is { } same)
            {
                // Seeded from the same file before rows carried its hash: the same flow, so its runs carry on.
                same.CustomProperties = new Dictionary<string, object>(same.CustomProperties) 
                {
                    [BrainFlowKeys.FileSha256] = file.Sha256,
                    [BrainFlowKeys.SeededRowId] = same.Id,
                };
                await definitions.SaveAsync(same, ct).ConfigureAwait(false);
                usable.Add(file);
                continue;
            }
            try
            {
                await SeedWorkflowAsync(workflow, file, serializer, definitions, publisher, force: true, ct).ConfigureAwait(false);
                usable.Add(file);
            }
            catch (PublishRefusedException)
            {
                // Elsa will not publish this version: skip it, like any other version the cell cannot load.
                _logger.LogWarning("Brain flow {Flow} ({Sha256}) skipped: {Problems}", file.Key, file.Sha256, BrainFlowValidator.DoesNotLoad);
            }
        }
        if (keep) await _flowStore!.KeepAsync(set, ct).ConfigureAwait(false);
        _flowStore!.State.Activate(set with { Files = usable });
        _logger.LogInformation("Brain flows: index {Seq} in use, {Count} versions", set.Index.Seq, usable.Count);
    }

    /// <summary>Elsa's publisher refused a definition. The message can quote it.</summary>
    private sealed class PublishRefusedException(string message) : InvalidOperationException(message);

    /// <summary>The row the seeder wrote from exactly this file, not a Studio copy of it; null when there is none.</summary>
    internal static WorkflowDefinition? RowSeededFrom(IEnumerable<WorkflowDefinition> rows, BrainFlowFile file)
        => rows.Where(r => (r.IsPublished || !r.IsLatest)
                           && FlowVersionOf(r) == file.Version.ToString()
                           && ReadCustomString(r.CustomProperties, BrainFlowKeys.FileSha256) == file.Sha256
                           && ReadCustomString(r.CustomProperties, BrainFlowKeys.SeededRowId) == r.Id
                           && ReadCustomString(r.CustomProperties, SeedHashPropertyKey) == ComputeSha256(r.StringData ?? string.Empty))
            .MaxBy(r => r.Version);

    private static WorkflowDefinition? SameFlowWithoutHash(IEnumerable<WorkflowDefinition> rows, BrainFlowFile file, string seedHash)
        => rows.Where(r => (r.IsPublished || !r.IsLatest)
                           && ReadCustomString(r.CustomProperties, BrainFlowKeys.FileSha256) is null
                           && ReadCustomString(r.CustomProperties, SeedHashPropertyKey) == seedHash
                           && ComputeSha256(r.StringData ?? string.Empty) == seedHash
                           && BrainFlowWorkflow.StampsFor(file).Where(s => s.Key != BrainFlowKeys.FileSha256)
                               .All(s => ReadCustomString(r.CustomProperties, s.Key) == s.Value.ToString()))
            .MinBy(r => r.Version); // The seeded row comes before any Studio copy of it.

    // Serializes seeding across the cells sharing one pool database (desktop-cell-1 and -2 booting together).
    private async Task<IAsyncDisposable?> AcquireSeedLockAsync(CancellationToken ct)
        => _distributedLocks is null
            ? null
            : await _distributedLocks.AcquireLockAsync(SeedDistributedLockName, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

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
        if (_flowStore is not null)
            await SeedFirstFlowSetAsync(ct).ConfigureAwait(false);

        var seedLock = await AcquireSeedLockAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var builderFactory = scope.ServiceProvider.GetRequiredService<IWorkflowBuilderFactory>();
            var activitySerializer = scope.ServiceProvider.GetRequiredService<IActivitySerializer>();
            var definitionStore = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var publisher = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
            var importer = scope.ServiceProvider.GetService<IWorkflowDefinitionImporter>();
            var apiSerializer = scope.ServiceProvider.GetService<IApiSerializer>();

            // Every host seeds the Brain flow files listed for its pool; SaaS/standalone also seed JSON files from disk.
            var isDesktopCell = _brainCell is { Enabled: true, Pool: CellPool.Desktop };
            var pool = isDesktopCell ? CellPool.Desktop : CellPool.Saas;
            foreach (var flowId in _flowStore is { State.UseStore: true } ? Array.Empty<string>() : BrainFlowCatalog.FlowIdsFor(pool))
            {
                // Pools are per version: a later version can leave a pool the flow was in.
                await SeedFlowVersionsAsync(
                    VersionsToSeed(BrainFlowCatalog.VersionsOf(flowId), pool), scope.ServiceProvider, activitySerializer, definitionStore, publisher, force, ct)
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

    /// <summary>
    /// The last good set, so a cell that has one is ready without the network. Without one, the store
    /// is asked once; the cell starts whatever the answer, and refuses the flows it does not have.
    /// </summary>
    private async Task SeedFirstFlowSetAsync(CancellationToken ct)
    {
        if (_flowStore!.State.Active is not null) return;
        using (var scope = _scopeFactory.CreateScope())
        {
            // Before Elsa has filled its registry every activity looks unknown: let the seed loop retry.
            if (scope.ServiceProvider.GetRequiredService<IActivityRegistry>().Find("Tamma.BrainCell.WaitForDesktopStepActivity") is null)
                throw new InvalidOperationException("Elsa's activity registry is not ready yet");
        }
        BrainFlowSet? kept = null;
        try
        {
            kept = await _flowStore.LoadKeptAsync(ct).ConfigureAwait(false);
        }
        catch (BrainFlowRefusedException ex)
        {
            _logger.LogWarning("Brain flows: the kept copy is unusable: {Reason}", ex.Reason);
        }
        if (_flowStore.Missing.Count > 0)
        {
            if (kept is null) _flowStore.State.FallBackToEmbedded();
            _flowStore.State.Record(_time.GetUtcNow(), BrainFlowReasons.NotConfigured);
            _logger.LogWarning("Brain flows: the store is chosen but {Missing} is not set; the cell runs on {Flows}",
                string.Join(", ", _flowStore.Missing), kept is null ? "the flows built into it" : $"its last good flows, index {kept.Index.Seq}");
        }
        if (kept is not null)
        {
            try
            {
                await SeedFlowSetAsync(kept, keep: false, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Type only: the seed loop logs this, and the original message can quote a definition.
                throw new InvalidOperationException($"the cell could not seed its Brain flows ({ex.GetType().Name})");
            }
        }
        else if (_flowStore.Missing.Count > 0) return;
        else
        {
            await CheckFlowStoreAsync(ct).ConfigureAwait(false);
            if (_flowStore.State.Last?.Failure == BrainFlowReasons.CellError)
                throw new InvalidOperationException("the cell could not seed its Brain flows"); // Its own database: retry.
        }
    }

    /// <summary>The versions of one flow a cell of <paramref name="pool"/> seeds: those that list the pool.</summary>
    public static IReadOnlyList<BrainFlowFile> VersionsToSeed(IEnumerable<BrainFlowFile> versions, CellPool pool)
        => versions.Where(v => v.RunsIn(pool)).ToList();

    /// <summary>
    /// Seeds one flow's file versions, oldest first. A version already in the store (a row stamped
    /// with its <see cref="FlowVersionPropertyKey"/>) is immutable and skipped, so an older cell
    /// never republishes an older version over a newer one. A version this cell's engine cannot
    /// run is skipped, and so is a version older than one already in the store (even with
    /// <paramref name="force"/>). A Studio edit on the latest row is kept unless <paramref name="force"/>.
    /// </summary>
    public async Task SeedFlowVersionsAsync(
        IReadOnlyList<BrainFlowFile> versions,
        IServiceProvider services,
        IActivitySerializer activitySerializer,
        IWorkflowDefinitionStore definitionStore,
        IWorkflowDefinitionPublisher publisher,
        bool force,
        CancellationToken ct)
    {
        for (var i = 0; i < versions.Count; i++)
        {
            var file = versions[i];
            if (file.RequiresEngine > BrainEngine.ApiVersion)
            {
                _logger.LogWarning(
                    "Brain flow {Flow} needs cell engine {Required}; this cell runs engine {Engine} — not seeded",
                    file.Key, file.RequiresEngine, BrainEngine.ApiVersion);
                continue;
            }

            var rows = (await definitionStore.FindManyAsync(
                new WorkflowDefinitionFilter { DefinitionId = file.FlowId }, ct).ConfigureAwait(false)).ToList();
            // Never publish below a newer version a newer cell already published: Elsa's latest
            // row is what new runs start on, so that would downgrade them (even with force).
            if (rows.Select(FlowVersionOf).Any(v => FlowSemVer.TryParse(v, out var stored) && stored > file.Version))
            {
                _logger.LogInformation(
                    "Brain flow {Flow}: the store already has a newer version; this cell leaves it as is", file.Key);
                continue;
            }

            var isNewest = i == versions.Count - 1;
            if (rows.Any(r => FlowVersionOf(r) == file.Version.ToString()) && !(force && isNewest && !IsExactly(rows, file, services, activitySerializer)))
                continue;

            var workflow = BrainFlowLoader.Load(file, services);
            var seeded = await SeedWorkflowAsync(workflow, file, activitySerializer, definitionStore, publisher, force, ct)
                .ConfigureAwait(false);
            if (seeded is null)
                return; // Studio edits on the latest row are kept: later versions wait for ELSA_SEED_FORCE.
        }
    }

    private static bool IsExactly(IReadOnlyList<WorkflowDefinition> rows, BrainFlowFile file, IServiceProvider services, IActivitySerializer serializer)
    {
        var latest = rows.MaxBy(r => r.Version);
        if (latest is null || FlowVersionOf(latest) != file.Version.ToString()) return false;
        var seedHash = ComputeSha256(serializer.Serialize(BrainFlowLoader.Load(file, services).Root));
        return ReadCustomString(latest.CustomProperties, SeedHashPropertyKey) == seedHash
               && ComputeSha256(latest.StringData ?? string.Empty) == seedHash;
    }

    /// <summary>The Brain flow version a definition row was seeded from; null for rows from code or Studio-only flows.</summary>
    public static string? FlowVersionOf(WorkflowDefinition row) => ReadCustomString(row.CustomProperties, FlowVersionPropertyKey);

    /// <summary>
    /// Publishes <paramref name="workflow"/> as the next version of its definition (editable JSON,
    /// <see cref="SeedHashPropertyKey"/> and, for a Brain flow file, its version metadata).
    /// Returns null when the latest row carries Studio edits and <paramref name="force"/> is off.
    /// </summary>
    public async Task<WorkflowDefinition?> SeedWorkflowAsync(
        Workflow workflow,
        BrainFlowFile? file,
        IActivitySerializer activitySerializer,
        IWorkflowDefinitionStore definitionStore,
        IWorkflowDefinitionPublisher publisher,
        bool force,
        CancellationToken ct)
    {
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

            // Rows written by code-first CLR registration (MaterializerName == "CLR" or a CLR provider
            // name) came from code, NOT Elsa Studio: supersede them with an editable JSON v+1.
            if (isJsonMaterialized)
            {
                var storedSeedHash = ReadCustomString(existing.CustomProperties, SeedHashPropertyKey);
                var actualDataHash = ComputeSha256(existing.StringData ?? string.Empty);

                // If an operator edited this JSON definition in Elsa Studio, its stored StringData hash
                // diverges from Tamma:SeedHash (or it was authored in Studio without one): keep it.
                var editedInStudio = storedSeedHash is null
                    || !string.Equals(storedSeedHash, actualDataHash, StringComparison.Ordinal);
                if (editedInStudio)
                {
                    _logger.LogInformation(
                        "Workflow {Id} v{Version} has Studio edits — preserving across restart (set ELSA_SEED_FORCE=true to supersede)",
                        definitionId, existing.Version);
                    return null;
                }
            }
            else
            {
                _logger.LogInformation(
                    "Workflow {Id} v{Version} uses non-JSON materializer '{Materializer}' — taking over with editable JSON definition",
                    definitionId, existing.Version, existing.MaterializerName ?? "(null)");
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
        // Each version owns its properties: a new draft can share the previous row's dictionary
        // (in-memory stores), and the older version must keep its own flow version stamp.
        draft.CustomProperties = new Dictionary<string, object>(draft.CustomProperties);
        draft.CustomProperties[SeedHashPropertyKey] = seedHash;
        draft.CustomProperties.Remove(FlowVersionPropertyKey);
        draft.CustomProperties.Remove(BrainFlowKeys.FileSha256);
        draft.CustomProperties.Remove(BrainFlowKeys.SeededRowId);
        draft.CustomProperties.Remove(BrainFlowKeys.RequiresEngine);
        draft.CustomProperties.Remove(BrainFlowKeys.Subflows);
        if (file is not null)
        {
            foreach (var (key, value) in BrainFlowWorkflow.StampsFor(file))
                draft.CustomProperties[key] = value;
            draft.CustomProperties[BrainFlowKeys.SeededRowId] = draft.Id;
        }

        var publishResult = await publisher.PublishAsync(draft, ct).ConfigureAwait(false);
        if (!publishResult.Succeeded)
        {
            var errors = string.Join("; ", publishResult.ValidationErrors.Select(e => e.Message));
            throw new PublishRefusedException(
                $"Failed to publish seeded workflow '{definitionId}': {errors}");
        }

        _logger.LogInformation(
            "Seeded workflow {Id} {Flow} as published v{Version} (editable in Studio)",
            definitionId, file?.Key ?? "(code)", draft.Version);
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

    internal static string? ReadCustomString(IDictionary<string, object>? props, string key)
    {
        if (props is null || !props.TryGetValue(key, out var val) || val is null) return null;
        return DesktopStepMailbox.ExtractString(val);
    }
}
