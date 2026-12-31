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
using Tamma.ElsaServer.BrainCell.Blocks;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Elsa.Workflows.Activities;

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
    private volatile string? _failureReason;
    public bool IsReady => _ready;
    public bool HasFailed => _failed;
    public string? FailureReason => _failureReason;
    public void MarkReady()
    {
        _failed = false;
        _failureReason = null;
        _ready = true;
    }
    public void MarkFailed(string? reason = null)
    {
        _ready = false;
        _failed = true;
        _failureReason = reason;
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
    private readonly IRunClaimFence? _claimFence;
    private volatile bool _permanentFailure;

    public WorkflowSeeder(
        IServiceScopeFactory scopeFactory,
        IConfiguration config,
        ILogger<WorkflowSeeder> logger,
        BrainCellOptions? brainCell = null,
        WorkflowSeedReadiness? readiness = null,
        IDistributedLockProvider? distributedLocks = null,
        BrainFlowStoreReader? flowStore = null,
        TimeProvider? time = null,
        IRunClaimFence? claimFence = null)
    {
        _flowStore = flowStore;
        _time = time ?? TimeProvider.System;
        _claimFence = claimFence;
        _scopeFactory = scopeFactory;
        _config = config;
        _logger = logger;
        _brainCell = brainCell;
        _readiness = readiness;
        _distributedLocks = distributedLocks;
    }

    /// <summary>Stamped on each seeded row: the Brain flow file version it came from (<see cref="BrainFlowKeys.FlowVersion"/>).</summary>
    public const string FlowVersionPropertyKey = BrainFlowKeys.FlowVersion;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await RunSeedLoopAsync(maxAttempts: 15, retryDelay: TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            var hasFlowStore = _flowStore is { Missing.Count: 0 };
            var retryStartup = _readiness is { HasFailed: true } && !_permanentFailure;
            if (!hasFlowStore && !retryStartup)
                return;

            var delay = hasFlowStore && _flowStore!.State.Last is not null
                ? _flowStore.Refresh
                : hasFlowStore ? TimeSpan.Zero : TimeSpan.FromSeconds(30);
            if (delay > TimeSpan.Zero)
            {
                try { await Task.Delay(delay, _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }

            if (hasFlowStore)
                await CheckFlowStoreAsync(ct).ConfigureAwait(false);
            // Retry transient startup failures (e.g. DB momentarily unavailable) even without a flow store.
            if (_readiness is { HasFailed: true } && !_permanentFailure
                && (!hasFlowStore || _flowStore!.State.Active is not null || _claimFence is { IsReady: false }))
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
        string? failure = null, flow = null;
        try
        {
            if (await _flowStore.FetchAsync(ct).ConfigureAwait(false) is { } set)
                await SeedFlowSetAsync(set, state, keep: true, ct).ConfigureAwait(false);
            // Nothing new there, but the tables may have lost something or be new, or another cell knows more.
            else if (state.Active is { } active) await LookAtBlocksAsync(active, state, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (BrainFlowRefusedException ex)
        {
            failure = ex.Reason;
            // The index names a file that isn't there or is another one. Nobody can start this version until that is put right, so it is seen each time.
            var isFile = ex.Reason is BrainFlowReasons.MissingDefinition or BrainFlowReasons.WrongHash;
            if (isFile) flow = ex.What;
            _logger.Log(isFile ? LogLevel.Error : LogLevel.Warning, "Brain flow store check failed: {Reason} {What}; keeping index {Seq}",
                ex.Reason, ex.What ?? string.Empty, state.Active?.Index.Seq.ToString() ?? "(none: flows are unavailable)");
        }
        catch (Exception ex)
        {
            // Type only: a message from the database or Elsa can quote a definition.
            failure = BrainFlowReasons.CellError;
            _logger.LogError("Brain flow store check failed: {Reason} {What}; keeping index {Seq}",
                failure, ex.GetType().Name, state.Active?.Index.Seq.ToString() ?? "(none: flows are unavailable)");
        }
        state.Record(_time.GetUtcNow(), failure, flow);
    }

    /// <summary>Seeds definition files that did not come from the store (the runner, tests) as the set new runs start on.</summary>
    internal async Task SeedLocalFlowsAsync(IReadOnlyList<BrainFlowFile> files, BrainFlowStoreState state, CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? prompts = null)
    {
        if (BrainFlowSubflows.Check(files.Where(f => f.BlocksJson is null).ToList(), _brainCell?.Pool).Refused.FirstOrDefault() is { } wrong)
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
        var (blocks, runnable) = await PublishBlocksAsync(set, state, ct).ConfigureAwait(false) ?? default;
        if (usable.Count + blocks == 0 && (set.NeedNewerEngine.Count == 0 || state.Active is not null))
            throw new BrainFlowRefusedException(BrainFlowReasons.NoValidVersion, $"index {set.Index.Seq}");
        if (keep) await _flowStore!.KeepAsync(set, ct).ConfigureAwait(false);
        await OpenBlocksAsync(set, ct).ConfigureAwait(false);
        state.Activate(set with { Files = usable, RunnableBlocks = runnable });
        _logger.LogInformation("Brain flows: index {Seq} in use, {Count} versions", set.Index.Seq, usable.Count + blocks);
    }

    /// <summary>The tables once more for the set in use. How many of its versions can run stays as it was if that can't be found out now.</summary>
    internal async Task LookAtBlocksAsync(BrainFlowSet active, BrainFlowStoreState state, CancellationToken ct)
    {
        if (await PublishBlocksAsync(active, state, ct).ConfigureAwait(false) is { } now && now.Runnable != active.RunnableBlocks) state.Activate(active with { RunnableBlocks = now.Runnable });
        await OpenBlocksAsync(active, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings the tables for runs in the form <c>blocks.v1</c> up to a verified set: every version that a run may begin on here, with its
    /// mark, and what the index says is withdrawn. The signed store says what is published and the tables follow it; what they refuse is
    /// left as it is, logged and shown in the cell's health, and that flow has no new run until it is put right. Whatever goes wrong here,
    /// the other flows go on.
    /// </summary>
    /// <returns>How many versions a run may begin on as far as the tables go, and how many of them aren't withdrawn. Null: the tables couldn't be asked.</returns>
    internal async Task<(int There, int Runnable)?> PublishBlocksAsync(BrainFlowSet set, BrainFlowStoreState state, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetService<IBlockTables>() is not { } tables) return null;
        var troubles = new SortedSet<string>(StringComparer.Ordinal);
        var tooMany = new SortedSet<string>(StringComparer.Ordinal);
        var (there, runnable, done) = (new List<BrainFlowFile>(), 0, false);
        try
        {
            await tables.EnsureAsync(ct).ConfigureAwait(false);
            if (tables.State != BlockTablesState.Ready) return null;
            var (shop, alone) = (BlockReads.Flows, BlockReads.FlowsAlone);
            // One that needs a later piece or is written in another version of the form isn't stored. It stays known, so a start says no and never takes an older one.
            var fit = set.Blocks.Where(b => BlockDefinition.Read(b.BlocksJson!).Flow is { } flow && flow.Unfit(_brainCell?.BlocksPiece ?? 0) is null).OrderBy(b => b.Version).ToList();
            var stored = await tables.LookAsync(shop, t => fit.Where(f => BlockServer.Publish(t, f.FlowId, f.Version.ToString(), f.BlocksJson!) is (null, null)).ToHashSet(), ct).ConfigureAwait(false);
            foreach (var file in fit)
            {
                var refused = stored.Contains(file) ? null
                    : await tables.WorkAsync(alone, t => BlockServer.Publish(t, file.FlowId, file.Version.ToString(), file.BlocksJson!), ct).ConfigureAwait(false);
                if (refused is null) there.Add(file);
                else (refused == BrainFlowReasons.TooManyVersions ? tooMany : troubles).Add(file.Key);
            }
            // With the form switched off nothing is written; what the index withdraws counts here all the same.
            var off = _brainCell is not { BlocksPiece: > 0 } ? [] : await tables.LookAsync(shop, t => set.Index.Withdrawn.Where(w => BlockServer.Withdraw(t, w.FlowId, w.Version.ToString()).Change is not null).ToList(), ct).ConfigureAwait(false);
            foreach (var (flow, version) in off)
                await tables.WorkAsync(alone, t => BlockServer.Withdraw(t, flow, version.ToString()), ct).ConfigureAwait(false);
            // What either place or the index calls withdrawn is no version to run; a newer index may have been read by another cell.
            bool Runs(BlockStore t, BrainFlowFile f) => new BlockKey(f.FlowId, f.Version.ToString()) is var key && !set.Index.IsWithdrawn(f.FlowId, f.Version) && !t.Withdrawn.Contains(key)
                && !(t.Marks.TryGetValue(key, out var mark) && mark.Withdrawn);
            (var damaged, runnable) = await tables.LookAsync(shop, t => (BlockServer.Damaged(t).Versions.Select(k => $"{k.Flow}@{k.Version}").ToList(), there.Count(f => Runs(t, f))), ct).ConfigureAwait(false);
            troubles.UnionWith(damaged);
            done = true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Brain flows in blocks could not be brought up to index {Seq}: {Kind}", set.Index.Seq, ex.GetType().Name);
        }
        state.UnclearBlocks = troubles.Union(tooMany).Order(StringComparer.Ordinal).ToList();
        if (tooMany.Count > 0)
            _logger.LogError("Brain flows in blocks that are not published: {Flows}. At most {Most} versions of flows in this form may be stored, all flows together, and so many are there already",
                string.Join(", ", tooMany), BlockServer.MostVersions);
        if (troubles.Count > 0) _logger.LogError("Brain flows in blocks that no new run can take, because what is kept of them contradicts itself or the store: {Flows}", string.Join(", ", troubles));
        return done ? (there.Count, runnable) : null;
    }

    /// <summary>
    /// Tells the shared tables which flows a start takes from now on and which not. If that can't be written, no new run begins until the next
    /// look has written it; the other flows go on. With the form switched off a cell says nothing.
    /// </summary>
    internal async Task OpenBlocksAsync(BrainFlowSet set, CancellationToken ct)
    {
        if (_brainCell is not { BlocksPiece: > 0 }) return;
        using var scope = _scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetService<IBlockTables>() is not { State: BlockTablesState.Ready } tables) return;
        // A flow that also has a version for a newer engine may be startable there.
        (string, bool?) Says(string id) => ElsaBrainCellBridgeService.PublishedIn(set, id, _brainCell?.BlocksPiece ?? 0) switch
        {
            { Version: not null } => (id, true),
            { Refused: BlockRefusals.NoBlockVersion } when set.NeedNewerEngine.All(e => e.FlowId != id) => (id, false),
            _ => (id, null),
        };
        BlockChange? Change(BlockStore t) => BlockServer.Open(t, set.Index.Seq, set.Blocks.Select(b => b.FlowId).Union(t.Openings.Keys, StringComparer.Ordinal).Select(Says).ToList());
        try
        {
            if (await tables.LookAsync(BlockReads.Flows, Change, ct).ConfigureAwait(false) is null) return;
            var change = await tables.WorkAsync(BlockReads.FlowsAlone, t => Change(t) is var c ? (c, c) : default, ct).ConfigureAwait(false);
            foreach (var (flow, open, _, now) in change?.Openings ?? [])
                if (now) _logger.LogInformation("Brain flow {Flow} in blocks is {State} since index {Seq}", flow, open ? "startable" : "not startable", set.Index.Seq);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Brain flows in blocks: which can be started could not be written for index {Seq}: {Kind}", set.Index.Seq, ex.GetType().Name);
        }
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
                           && BrainFlowCatalog.StampsFor(file).Where(s => s.Key != BrainFlowKeys.FileSha256)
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
            catch (Npgsql.PostgresException ex) when (ex.SqlState == "42501" && _claimFence is { IsReady: false })
            {
                _permanentFailure = true;
                _logger.LogError(ex,
                    "Brain cell claim-fence schema initialization failed in schema \"Elsa\" (permission denied, SQLSTATE 42501); cell will remain unhealthy (503) so rollout stops");
                _readiness?.MarkFailed("claim_fence_failed");
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex,
                    "Workflow seeding attempt {Attempt}/{Max} failed; retrying in {DelayMs}ms",
                    attempt, maxAttempts, (int)retryDelay.TotalMilliseconds);
                await Task.Delay(retryDelay, _time, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var reason = _claimFence is { IsReady: false } ? (_claimFence.FailureReason ?? "claim_fence_failed") : null;
                _logger.LogError(ex,
                    "Workflow seeding failed after {Max} attempts (reason={Reason}); cell will remain not-ready (503)",
                    maxAttempts, reason ?? "seeding_failed");
                _readiness?.MarkFailed(reason);
                return;
            }
        }
    }

    /// <summary>Seeds the cell's first flow set, and the JSON workflows on hosts other than Desktop cells.</summary>
    public async Task SeedAllAsync(bool force = false, CancellationToken ct = default)
    {
        if (_claimFence is not null)
            await _claimFence.EnsureSchemaAsync(ct).ConfigureAwait(false);
        using (var scope = _scopeFactory.CreateScope())
            if (scope.ServiceProvider.GetService<IBlockTables>() is { } tables) await tables.EnsureAsync(ct).ConfigureAwait(false);

        if (_flowStore is not null)
            await SeedFirstFlowSetAsync(ct).ConfigureAwait(false);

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
        var seedHash = ComputeSha256(stringData);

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
        draft.CustomProperties[SeedHashPropertyKey] = seedHash;
        draft.CustomProperties.Remove(BrainFlowKeys.Subflows); // Only stamped when the file has some.
        draft.CustomProperties.Remove(BrainFlowKeys.CatalogSpec); // Only stamped when the file declares one.
        foreach (var (key, value) in BrainFlowCatalog.StampsFor(file))
            draft.CustomProperties[key] = value;
        draft.CustomProperties[BrainFlowKeys.SeededRowId] = draft.Id;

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

    internal static string? ReadCustomString(IDictionary<string, object>? props, string key)
    {
        if (props is null || !props.TryGetValue(key, out var val) || val is null) return null;
        return DesktopStepMailbox.ExtractString(val);
    }
}
