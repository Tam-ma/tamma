using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Medallion.Threading;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;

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
    public void MarkReady()
    {
        _failed = false;
        _ready = true;
    }
    public void MarkFailed()
    {
        _ready = false;
        _failed = true;
    }
}

/// <summary>
/// Seeds workflow definitions into Elsa's persistent <see cref="IWorkflowDefinitionStore"/>
/// (Postgres in production, in-memory store in tests) as versioned JSON definitions.
///
/// <para><b>Brain cells:</b> it seeds the last good flow set the cell has kept, then checks the signed
/// store (<see cref="BrainFlowStoreOptions"/>) at startup and on an interval and seeds what is new. A new
/// version is a new row; older rows stay, so a run stays on the version it started on. The store's
/// versions win over Studio edits. A cell with no flows still starts: it is not ready, says why, and
/// refuses every run.</para>
/// <para><b>Hosts other than Desktop cells:</b> it also seeds the JSON workflows in
/// <c>ELSA_WORKFLOWS_DIR</c>, skipping those already there unless <c>ELSA_SEED_FORCE=true</c>.</para>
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

    /// <summary>
    /// Runs a single synchronous offline seeding pass for <c>TAMMA_MIGRATE_ONLY=true</c> without
    /// contacting the remote flow relay or entering the background refresh loop.
    /// </summary>
    internal Task RunMigrateOnlySeedAsync(CancellationToken ct)
        => RunSeedLoopAsync(maxAttempts: 5, retryDelay: TimeSpan.FromSeconds(1), ct, allowRemoteFlowFetch: false);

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
            // Seeding gave up at startup, and the cell has flows now: finish it.
            if (_readiness is { HasFailed: true } && _flowStore.State.Active is not null)
                await RunSeedLoopAsync(maxAttempts: 1, retryDelay: TimeSpan.Zero, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Checks the flow store once and seeds what is new. Whatever goes wrong, the cell keeps the set
    /// it has; the reason is logged and shown in the cell's <c>/manifest</c> and <c>/health</c>.
    /// </summary>
    internal async Task CheckFlowStoreAsync(CancellationToken ct)
    {
        var state = _flowStore!.State;
        string? failure = null;
        try
        {
            if (await _flowStore.FetchAsync(ct).ConfigureAwait(false) is { } set)
                await SeedFlowSetAsync(set, state, keep: true, ct).ConfigureAwait(false);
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

    /// <summary>Seeds definition files that did not come from the store (the runner, tests) as the set new runs start on.</summary>
    internal async Task SeedLocalFlowsAsync(IReadOnlyList<BrainFlowFile> files, BrainFlowStoreState state, CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? prompts = null)
    {
        if (BrainFlowSubflows.Check(files, _brainCell?.Pool).Refused.FirstOrDefault() is { } wrong)
            throw new InvalidOperationException($"{wrong.File.Key} cannot be used with these flows: {wrong.Problems[0].Detail}");
        var set = await WithPromptsAsync(BrainFlowSet.Local(files), prompts ?? new Dictionary<string, string>(), ct).ConfigureAwait(false);
        await SeedFlowSetAsync(set, state, keep: false, ct).ConfigureAwait(false);
        if (set.Files.Except(state.Active!.Files).FirstOrDefault() is { } refused)
            throw new InvalidOperationException($"Elsa does not publish {refused.Key}");
    }

    /// <param name="prompts">Prompt files by name.</param>
    private async Task<BrainFlowSet> WithPromptsAsync(BrainFlowSet set, IReadOnlyDictionary<string, string> prompts, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<BrainPrompts>();
        var entries = new Dictionary<string, BrainPromptIndexEntry>(StringComparer.Ordinal);
        foreach (var (name, text) in prompts)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            var sha256 = BrainFlowCatalog.Sha256Of(bytes);
            entries[name] = new BrainPromptIndexEntry(BrainPromptIndexEntry.PathOf(name, sha256), sha256, bytes.Length);
            await store.KeepAsync(sha256, text, ct).ConfigureAwait(false);
        }
        var index = set.Index with { Prompts = entries };
        var resolved = await store.ResolveAsync(index, set.Files, fetch: null, ct).ConfigureAwait(false);
        return set.Files.Except(resolved.Files).FirstOrDefault() is { } without
            ? throw new InvalidOperationException($"{without.Key} names a prompt that is not here")
            : set with { Index = index, Prompts = resolved.Hashes };
    }

    /// <summary>Seeds a verified set (its versions oldest first) and makes it what new runs start on.</summary>
    private async Task SeedFlowSetAsync(BrainFlowSet set, BrainFlowStoreState state, bool keep, CancellationToken ct)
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
            var rawStringData = serializer.Serialize(workflow.Root);
            var legacyRawHash = ComputeSha256(rawStringData);
            var canonicalStringDataHash = ComputeCanonicalJsonSha256(rawStringData);
            var expectedMetadataHash = ComputeMetadataHash(workflow);
            if (SameRowWithLegacyHash(rows, file, legacyRawHash, canonicalStringDataHash, expectedMetadataHash) is { } legacy)
            {
                // Seeded before PostgreSQL StringData became jsonb: origin proof (file hash, row id, legacy hash),
                // canonical StringData, variables/metadata and file stamps all match, so upgrade the stored hash in place.
                legacy.CustomProperties = new Dictionary<string, object>(legacy.CustomProperties)
                {
                    [SeedHashPropertyKey] = ComputeRowSeedHash(legacy),
                };
                await definitions.SaveAsync(legacy, ct).ConfigureAwait(false);
                usable.Add(file);
                continue;
            }
            if (SameFlowWithoutHash(rows, file, canonicalStringDataHash, expectedMetadataHash) is { } same)
            {
                // Seeded from the same file before rows carried its hash: the same flow, so its runs carry on.
                var updatedProps = new Dictionary<string, object>(same.CustomProperties)
                {
                    [BrainFlowKeys.FileSha256] = file.Sha256,
                    [BrainFlowKeys.SeededRowId] = same.Id,
                };
                same.CustomProperties = updatedProps;
                updatedProps[SeedHashPropertyKey] = ComputeRowSeedHash(same);
                await definitions.SaveAsync(same, ct).ConfigureAwait(false);
                usable.Add(file);
                continue;
            }
            try
            {
                await SeedWorkflowAsync(workflow, file, serializer, definitions, publisher, ct).ConfigureAwait(false);
                usable.Add(file);
            }
            catch (PublishRefusedException)
            {
                // Elsa will not publish this version: skip it, like any other version the cell cannot load.
                _logger.LogWarning("Brain flow {Flow} ({Sha256}) skipped: {Problems}", file.Key, file.Sha256, BrainFlowValidator.DoesNotLoad);
            }
        }
        // Nothing in the set runs here: the set in use stays. A cell without one takes a set that only
        // needs a newer engine, so a start can say so; it is still not ready.
        if (usable.Count == 0 && (set.NeedNewerEngine.Count == 0 || state.Active is not null))
            throw new BrainFlowRefusedException(BrainFlowReasons.NoValidVersion, $"index {set.Index.Seq}");
        if (keep) await _flowStore!.KeepAsync(set, ct).ConfigureAwait(false);
        state.Activate(set with { Files = usable });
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
                           && ReadCustomString(r.CustomProperties, BrainFlowKeys.FlowchartExecutionMode) == file.FlowchartExecutionMode
                           && ReadCustomString(r.CustomProperties, SeedHashPropertyKey) == ComputeRowSeedHash(r))
            .MaxBy(r => r.Version);

    internal static bool MatchesFileStamps(WorkflowDefinition row, BrainFlowFile file, bool requireFileSha256 = true)
    {
        var expected = BrainFlowCatalog.StampsFor(file);
        foreach (var (key, value) in expected)
        {
            if (!requireFileSha256 && key == BrainFlowKeys.FileSha256) continue;
            if (ReadCustomString(row.CustomProperties, key) != value.ToString())
                return false;
        }
        if (!expected.ContainsKey(BrainFlowKeys.Subflows) && ReadCustomString(row.CustomProperties, BrainFlowKeys.Subflows) is not null)
            return false;
        if (!expected.ContainsKey(BrainFlowKeys.CatalogSpec) && ReadCustomString(row.CustomProperties, BrainFlowKeys.CatalogSpec) is not null)
            return false;
        if (!expected.ContainsKey(BrainFlowKeys.FlowchartExecutionMode) && ReadCustomString(row.CustomProperties, BrainFlowKeys.FlowchartExecutionMode) is not null)
            return false;
        return true;
    }

    /// <summary>
    /// A row already seeded from <paramref name="file"/> on Elsa 3.5.3 (whose <see cref="SeedHashPropertyKey"/>
    /// hashed raw pre-jsonb <c>StringData</c>). Accepted only with full proof of origin: stored file hash,
    /// row identity, exact legacy hash (not missing or wrong), matching file stamps, canonical <c>StringData</c>,
    /// and matching variables/inputs/outputs/outcomes/options/name/description.
    /// </summary>
    internal static WorkflowDefinition? SameRowWithLegacyHash(
        IEnumerable<WorkflowDefinition> rows, BrainFlowFile file,
        string legacyRawStringDataHash, string canonicalStringDataHash, string expectedMetadataHash)
        => rows.Where(r => (r.IsPublished || !r.IsLatest)
                           && FlowVersionOf(r) == file.Version.ToString()
                           && ReadCustomString(r.CustomProperties, BrainFlowKeys.FileSha256) == file.Sha256
                           && ReadCustomString(r.CustomProperties, BrainFlowKeys.SeededRowId) == r.Id
                           && MatchesFileStamps(r, file)
                           && ReadCustomString(r.CustomProperties, SeedHashPropertyKey) == legacyRawStringDataHash
                           && ComputeCanonicalJsonSha256(r.StringData ?? string.Empty) == canonicalStringDataHash
                           && ComputeMetadataHash(r) == expectedMetadataHash)
            .MaxBy(r => r.Version);

    private static WorkflowDefinition? SameFlowWithoutHash(
        IEnumerable<WorkflowDefinition> rows, BrainFlowFile file,
        string canonicalStringDataHash, string expectedMetadataHash)
        => rows.Where(r => (r.IsPublished || !r.IsLatest)
                           && ReadCustomString(r.CustomProperties, BrainFlowKeys.FileSha256) is null
                           && ReadCustomString(r.CustomProperties, SeedHashPropertyKey) is not null
                           && MatchesFileStamps(r, file, requireFileSha256: false)
                           && ComputeCanonicalJsonSha256(r.StringData ?? string.Empty) == canonicalStringDataHash
                           && ComputeMetadataHash(r) == expectedMetadataHash)
            .MinBy(r => r.Version); // The seeded row comes before any Studio copy of it.

    // Serializes seeding across the cells sharing one pool database (desktop-cell-1 and -2 booting together).
    private async Task<IAsyncDisposable?> AcquireSeedLockAsync(CancellationToken ct)
        => _distributedLocks is null
            ? null
            : await _distributedLocks.AcquireLockAsync(SeedDistributedLockName, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

    internal async Task RunSeedLoopAsync(int maxAttempts, TimeSpan retryDelay, CancellationToken ct, bool allowRemoteFlowFetch = true)
    {
        var force = string.Equals(
            Environment.GetEnvironmentVariable("ELSA_SEED_FORCE") ?? _config["Elsa:Seed:Force"],
            "true",
            StringComparison.OrdinalIgnoreCase);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await SeedAllAsync(force, ct, allowRemoteFlowFetch).ConfigureAwait(false);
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

    /// <summary>Seeds the cell's first flow set, and the JSON workflows on hosts other than Desktop cells.</summary>
    public async Task SeedAllAsync(bool force = false, CancellationToken ct = default, bool allowRemoteFlowFetch = true)
    {
        if (_flowStore is not null)
            await SeedFirstFlowSetAsync(ct, allowRemoteFlowFetch).ConfigureAwait(false);

        var seedLock = await AcquireSeedLockAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var definitionStore = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var importer = scope.ServiceProvider.GetService<IWorkflowDefinitionImporter>();
            var apiSerializer = scope.ServiceProvider.GetService<IApiSerializer>();

            var isDesktopCell = _brainCell is { Enabled: true, Pool: CellPool.Desktop };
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
    private async Task SeedFirstFlowSetAsync(CancellationToken ct, bool allowRemoteFlowFetch = true)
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
        if (!allowRemoteFlowFetch)
        {
            if (kept is null)
            {
                _flowStore.State.Record(_time.GetUtcNow(), BrainFlowReasons.NotConfigured);
                throw new InvalidOperationException("Brain flows: remote flow fetching is disabled in migrate-only mode and no kept flow set exists in the database.");
            }
            await SeedFlowSetAsync(kept, _flowStore.State, keep: false, ct).ConfigureAwait(false);
            return;
        }
        if (_flowStore.Missing.Count > 0)
        {
            _flowStore.State.Record(_time.GetUtcNow(), BrainFlowReasons.NotConfigured);
            _logger.LogWarning("Brain flows: {Missing} is not set, so the store is not read; the cell {Flows}",
                string.Join(", ", _flowStore.Missing),
                kept is null ? "has no flows, is not ready and refuses every run" : $"runs on its last good flows, index {kept.Index.Seq}");
        }
        if (kept is not null)
        {
            try
            {
                await SeedFlowSetAsync(kept, _flowStore.State, keep: false, ct).ConfigureAwait(false);
            }
            catch (BrainFlowRefusedException ex)
            {
                _flowStore.State.Record(_time.GetUtcNow(), ex.Reason);
                _logger.LogWarning("Brain flows: the kept copy is unusable: {Reason}", ex.Reason);
                if (_flowStore.Missing.Count == 0) await CheckFlowStoreAsync(ct).ConfigureAwait(false);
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

    /// <summary>The Brain flow version a definition row was seeded from; null for a row without one.</summary>
    public static string? FlowVersionOf(WorkflowDefinition row) => ReadCustomString(row.CustomProperties, FlowVersionPropertyKey);

    /// <summary>
    /// Publishes <paramref name="workflow"/> as the next version of its definition: editable JSON, with
    /// <see cref="SeedHashPropertyKey"/> and the file's version metadata.
    /// </summary>
    private async Task SeedWorkflowAsync(
        Workflow workflow,
        BrainFlowFile file,
        IActivitySerializer activitySerializer,
        IWorkflowDefinitionStore definitionStore,
        IWorkflowDefinitionPublisher publisher,
        CancellationToken ct)
    {
        var definitionId = workflow.Identity.DefinitionId;
        var name = workflow.WorkflowMetadata.Name ?? definitionId;
        var stringData = activitySerializer.Serialize(workflow.Root);

        var existing = await definitionStore.FindLastVersionAsync(
            new WorkflowDefinitionFilter { DefinitionId = definitionId }, ct).ConfigureAwait(false);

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
        draft.CustomProperties.Remove(BrainFlowKeys.Subflows); // Only stamped when the file has some.
        draft.CustomProperties.Remove(BrainFlowKeys.CatalogSpec); // Only stamped when the file declares one.
        draft.CustomProperties.Remove(BrainFlowKeys.FlowchartExecutionMode); // Explicitly set or cleared from the verified file.
        foreach (var (key, value) in BrainFlowCatalog.StampsFor(file))
            draft.CustomProperties[key] = value;
        draft.CustomProperties[BrainFlowKeys.SeededRowId] = draft.Id;
        draft.CustomProperties[SeedHashPropertyKey] = ComputeRowSeedHash(draft);

        var publishResult = await publisher.PublishAsync(draft, ct).ConfigureAwait(false);
        if (!publishResult.Succeeded)
        {
            var errors = string.Join("; ", publishResult.ValidationErrors.Select(e => e.Message));
            throw new PublishRefusedException(
                $"Failed to publish seeded workflow '{definitionId}': {errors}");
        }

        _logger.LogInformation(
            "Seeded workflow {Id} {Flow} as published v{Version} (editable in Studio)",
            definitionId, file.Key, draft.Version);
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

    /// <summary>
    /// SHA-256 of a seeded <see cref="WorkflowDefinition"/>'s canonical <c>StringData</c> together with
    /// its persisted variables, definition metadata, and custom properties (excluding <see cref="SeedHashPropertyKey"/>).
    /// </summary>
    public static string ComputeRowSeedHash(WorkflowDefinition row)
        => ComputeSha256($"{ComputeCanonicalJsonSha256(row.StringData ?? string.Empty)}:{ComputeMetadataHash(row)}:{ComputeCustomPropertiesHash(row.CustomProperties)}");

    private static string ComputeCustomPropertiesHash(IDictionary<string, object>? props)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (props is not null)
            {
                foreach (var (key, value) in props
                    .Where(kv => !string.Equals(kv.Key, SeedHashPropertyKey, StringComparison.Ordinal))
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    WriteCanonicalValue(writer, value);
                }
            }
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
    }

    /// <summary>Canonical SHA-256 of a <see cref="WorkflowDefinition"/>'s variables and metadata.</summary>
    internal static string ComputeMetadataHash(WorkflowDefinition row)
        => ComputeMetadataHash(row.Name, row.Description, row.Variables, row.Inputs, row.Outputs, row.Outcomes, row.Options);

    /// <summary>Canonical SHA-256 of a loaded <see cref="Workflow"/>'s variables and metadata.</summary>
    internal static string ComputeMetadataHash(Workflow workflow)
        => ComputeMetadataHash(
            workflow.WorkflowMetadata.Name ?? workflow.Identity.DefinitionId,
            workflow.WorkflowMetadata.Description,
            workflow.Variables,
            workflow.Inputs,
            workflow.Outputs,
            workflow.Outcomes,
            workflow.Options);

    private static string ComputeMetadataHash(
        string? name,
        string? description,
        IEnumerable<Variable>? variables,
        IEnumerable<InputDefinition>? inputs,
        IEnumerable<OutputDefinition>? outputs,
        IEnumerable<string>? outcomes,
        WorkflowOptions? options)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("description", description);

            writer.WritePropertyName("variables");
            writer.WriteStartArray();
            foreach (var v in (variables ?? Array.Empty<Variable>())
                .OrderBy(v => v.Name, StringComparer.Ordinal)
                .ThenBy(v => v.Id, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", v.Id);
                writer.WriteString("name", v.Name);
                writer.WriteString("type", v.GetType().FullName);
                writer.WriteString("storageDriverType", v.StorageDriverType?.FullName);
                writer.WritePropertyName("value");
                WriteCanonicalValue(writer, v.Value);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("inputs");
            writer.WriteStartArray();
            foreach (var i in (inputs ?? Array.Empty<InputDefinition>()).OrderBy(i => i.Name, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("name", i.Name);
                writer.WriteString("displayName", i.DisplayName);
                writer.WriteString("description", i.Description);
                writer.WriteString("category", i.Category);
                writer.WriteString("type", i.Type?.FullName);
                writer.WriteString("uiHint", i.UIHint);
                writer.WriteString("storageDriverType", i.StorageDriverType?.FullName);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("outputs");
            writer.WriteStartArray();
            foreach (var o in (outputs ?? Array.Empty<OutputDefinition>()).OrderBy(o => o.Name, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("name", o.Name);
                writer.WriteString("displayName", o.DisplayName);
                writer.WriteString("description", o.Description);
                writer.WriteString("category", o.Category);
                writer.WriteString("type", o.Type?.FullName);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("outcomes");
            writer.WriteStartArray();
            foreach (var oc in outcomes ?? Array.Empty<string>())
                writer.WriteStringValue(oc);
            writer.WriteEndArray();

            var opt = options ?? new WorkflowOptions();
            writer.WritePropertyName("options");
            writer.WriteStartObject();
            writer.WriteString("activationStrategyType", opt.ActivationStrategyType?.FullName);
            writer.WriteString("incidentStrategyType", opt.IncidentStrategyType?.FullName);
            writer.WriteString("commitStrategyName", opt.CommitStrategyName);
            if (opt.UsableAsActivity is { } usable) writer.WriteBoolean("usableAsActivity", usable);
            else writer.WriteNull("usableAsActivity");
            writer.WriteBoolean("autoUpdateConsumingWorkflows", opt.AutoUpdateConsumingWorkflows);
            writer.WriteString("activityCategory", opt.ActivityCategory);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
    }

    private static void WriteCanonicalValue(Utf8JsonWriter writer, object? value)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        if (value is JsonElement el)
        {
            WriteCanonicalJson(writer, el);
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value));
            WriteCanonicalJson(writer, doc.RootElement);
        }
        catch (NotSupportedException)
        {
            writer.WriteStringValue(value.ToString());
        }
    }

    /// <summary>
    /// SHA-256 of <paramref name="input"/> in a canonical JSON form (compact, object keys sorted by
    /// <see cref="StringComparer.Ordinal"/>, numbers normalized so exponents and trailing zeros match
    /// PostgreSQL <c>jsonb</c> numeric formatting). Falls back to <see cref="ComputeSha256"/> for non-JSON input.
    /// </summary>
    public static string ComputeCanonicalJsonSha256(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return ComputeSha256(input);
        try
        {
            using var doc = JsonDocument.Parse(input);
            using var buffer = new MemoryStream(input.Length);
            using (var writer = new Utf8JsonWriter(buffer))
                WriteCanonicalJson(writer, doc.RootElement);
            return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
        }
        catch (JsonException)
        {
            return ComputeSha256(input);
        }
    }

    private static void WriteCanonicalJson(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalJson(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonicalJson(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(NormalizeJsonNumber(element.GetRawText()), skipInputValidation: true);
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// Normalizes any RFC 8259 JSON number into a unique exact decimal form so mathematically equal
    /// numbers (e.g. <c>1e2</c>, <c>1E+2</c>, <c>100</c>, <c>100.00</c>; <c>1.5e-2</c>, <c>0.015</c>;
    /// <c>-0.0</c>, <c>0</c>; <c>1e30</c>, <c>1000000000000000000000000000000</c>) produce identical bytes
    /// before and after PostgreSQL <c>jsonb</c> conversion.
    /// </summary>
    internal static string NormalizeJsonNumber(string raw)
    {
        var span = raw.AsSpan().Trim();
        var negative = false;
        if (span.Length > 0 && span[0] == '-')
        {
            negative = true;
            span = span[1..];
        }

        long exp = 0;
        var eIdx = span.IndexOfAny('e', 'E');
        if (eIdx >= 0)
        {
            if (!long.TryParse(span[(eIdx + 1)..], System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out exp))
                return raw;
            span = span[..eIdx];
        }

        var dotIdx = span.IndexOf('.');
        string digits;
        if (dotIdx >= 0)
        {
            var fracLen = span.Length - dotIdx - 1;
            exp -= fracLen;
            digits = string.Concat(span[..dotIdx], span[(dotIdx + 1)..]);
        }
        else
        {
            digits = span.ToString();
        }

        var start = 0;
        while (start < digits.Length && digits[start] == '0') start++;
        if (start == digits.Length) return "0";

        var end = digits.Length - 1;
        while (end > start && digits[end] == '0')
        {
            end--;
            exp++;
        }

        var sig = digits[start..(end + 1)];
        var sign = negative ? "-" : string.Empty;
        return exp == 0 ? $"{sign}{sig}" : $"{sign}{sig}e{exp}";
    }

    internal static string? ReadCustomString(IDictionary<string, object>? props, string key)
    {
        if (props is null || !props.TryGetValue(key, out var val) || val is null) return null;
        return DesktopStepMailbox.ExtractString(val);
    }
}
