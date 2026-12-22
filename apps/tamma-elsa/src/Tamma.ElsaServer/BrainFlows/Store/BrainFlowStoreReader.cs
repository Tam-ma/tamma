using System.Text;
using System.Text.Json;
using Elsa.KeyValues.Contracts;
using Elsa.KeyValues.Entities;
using Elsa.KeyValues.Models;
using Medallion.Threading;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows.Store;

/// <summary>
/// Reads the Brain flow store the way <c>docs/STORE.md</c> in the flows repo says: verify the index,
/// never go back to a lower number, check each file's hash, and leave out versions this cell cannot
/// run. The last good set lives in the cell's own database (Elsa's key-value table).
/// </summary>
public sealed class BrainFlowStoreReader
{
    private const int MaxIndexBytes = 1024 * 1024;
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const string LockName = "tamma:brain-flow-store";

    private readonly BrainFlowStoreOptions _options;
    private readonly IBrainFlowObjectStore? _store;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<BrainFlowStoreReader> _logger;
    private readonly CellPool _pool;
    private readonly IDistributedLockProvider? _locks;

    public BrainFlowStoreReader(
        BrainFlowStoreOptions options, BrainFlowStoreState state, IServiceScopeFactory scopes, ILogger<BrainFlowStoreReader> logger,
        IBrainFlowObjectStore? store = null, BrainCellOptions? cell = null, IDistributedLockProvider? locks = null)
    {
        _options = options;
        _store = store;
        State = state;
        _scopes = scopes;
        _logger = logger;
        _pool = cell is { Enabled: true, Pool: CellPool.Desktop } ? CellPool.Desktop : CellPool.Saas;
        _locks = locks;
    }

    public BrainFlowStoreState State { get; }
    public TimeSpan Refresh => _options.Refresh;
    /// <summary>The unset settings that keep the store from being read; empty when it can be.</summary>
    public IReadOnlyList<string> Missing => _options.Missing;

    private sealed record Trusted(long Seq, string PayloadSha256);

    /// <summary>A kept copy is not verified again, so a test build keeps its own apart from the real store's.</summary>
    private string Key(string name) => $"tamma:brain-flows:{(_options.PublicKeys.ContainsKey(BrainFlowStoreOptions.TestKeyId) ? "test-store:" : "")}{_options.Channel}:{name}";
    private string FileKey(string sha256) => Key($"file:{sha256}");

    /// <summary>
    /// Checks the store. Returns a new set to seed, or null when there is nothing new. Throws
    /// <see cref="BrainFlowRefusedException"/> when the store's content is refused.
    /// </summary>
    public async Task<BrainFlowSet?> FetchAsync(CancellationToken ct)
    {
        var bytes = await _store!.GetAsync($"{_options.Channel}/index.json", MaxIndexBytes, ct).ConfigureAwait(false)
                    ?? throw new BrainFlowRefusedException(BrainFlowReasons.NoIndex);
        var index = BrainFlowIndex.Open(bytes, _options.Channel, _options.PublicKeys);
        await TrustAsync(index, ct).ConfigureAwait(false);
        if (State.Active is { Complete: true } active && active.Index.PayloadSha256 == index.PayloadSha256) return null;
        return await BuildAsync(index, fetch: true, ct).ConfigureAwait(false);
    }

    /// <summary>The last good set, from the cell's own database; null when there is none.</summary>
    public async Task<BrainFlowSet?> LoadKeptAsync(CancellationToken ct)
    {
        var envelope = await ReadAsync(Key("index"), ct).ConfigureAwait(false);
        if (envelope is null) return null;
        var index = BrainFlowIndex.Open(Encoding.UTF8.GetBytes(envelope), _options.Channel, keys: null);
        return await BuildAsync(index, fetch: false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Keeps <paramref name="set"/> as the last good one: its files first, the index last. Call it once
    /// every version is seeded, so a restart never starts from a set that could not be. Leaves the kept
    /// copy alone when another cell on this database has kept a higher number.
    /// </summary>
    public Task KeepAsync(BrainFlowSet set, CancellationToken ct) => LockedAsync(async () =>
    {
        if (await ReadAsync(Key("index"), ct).ConfigureAwait(false) is { } kept && SeqOf(kept) > set.Index.Seq) return false;
        foreach (var file in set.Files)
            if (await ReadAsync(FileKey(file.Sha256), ct).ConfigureAwait(false) != file.Json)
                await WriteAsync(FileKey(file.Sha256), file.Json, ct).ConfigureAwait(false);
        await WriteAsync(Key("index"), set.Index.Envelope, ct).ConfigureAwait(false);
        return true;
    }, ct);

    private long SeqOf(string envelope)
    {
        try { return BrainFlowIndex.Open(Encoding.UTF8.GetBytes(envelope), _options.Channel, keys: null).Seq; }
        catch (BrainFlowRefusedException) { return 0; } // A damaged copy is replaced.
    }

    /// <summary>Refuses a number lower than the highest trusted; remembers a higher one.</summary>
    private Task<bool> TrustAsync(BrainFlowIndex index, CancellationToken ct) => LockedAsync(async () =>
    {
        var trusted = await ReadTrustedAsync(ct).ConfigureAwait(false);
        if (trusted is not null && index.Seq < trusted.Seq)
            throw new BrainFlowRefusedException(BrainFlowReasons.IndexWentBack, $"{index.Seq} after {trusted.Seq}");
        if (trusted is not null && index.Seq == trusted.Seq)
            return index.PayloadSha256 == trusted.PayloadSha256
                ? true
                : throw new BrainFlowRefusedException(BrainFlowReasons.IndexChanged, index.Seq.ToString());
        await WriteAsync(Key("trusted"), JsonSerializer.Serialize(new Trusted(index.Seq, index.PayloadSha256)), ct).ConfigureAwait(false);
        return true;
    }, ct);

    private async Task<Trusted?> ReadTrustedAsync(CancellationToken ct)
        => await ReadAsync(Key("trusted"), ct).ConfigureAwait(false) is { } json ? JsonSerializer.Deserialize<Trusted>(json) : null;

    private async Task<BrainFlowSet> BuildAsync(BrainFlowIndex index, bool fetch, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var files = new List<BrainFlowFile>();
        var needNewer = new List<BrainFlowIndexEntry>();
        var closed = new HashSet<string>(StringComparer.Ordinal);
        var complete = true;
        foreach (var entry in index.Versions)
        {
            if (entry.RequiresEngine is not { } engine)
            {
                _logger.LogWarning("Brain flow {Flow} skipped: it needs something this cell does not know", entry.Key);
                continue;
            }
            if (engine > BrainEngine.ApiVersion)
            {
                needNewer.Add(entry);
                _logger.LogInformation("Brain flow {Flow} skipped: it needs cell engine {Required}; this cell runs engine {Engine}",
                    entry.Key, engine, BrainEngine.ApiVersion);
                continue;
            }
            var text = await KeptFileAsync(entry, ct).ConfigureAwait(false)
                       ?? (fetch ? await FetchFileAsync(entry, ct).ConfigureAwait(false) : null);
            if (text is null)
            {
                complete = false;
                continue;
            }
            var (file, problems) = BrainFlowValidator.Read(text, $"{entry.FlowId}/{entry.Version}.json", scope.ServiceProvider);
            if (problems.Count == 0 && file!.RequiresEngine != engine)
                problems = new[] { new BrainFlowProblem(BrainFlowValidator.EngineMismatch, "the file and the index disagree on requires.engine") };
            if (problems.Count > 0)
            {
                // The rule only: a problem's detail quotes the definition.
                _logger.LogWarning("Brain flow {Flow} ({Sha256}) skipped: {Problems}",
                    entry.Key, entry.Sha256, string.Join(", ", problems.Select(p => p.Rule).Distinct()));
                continue;
            }
            // Oldest first, so the newest version of a flow decides.
            if (!file!.RunsIn(_pool))
            {
                closed.Add(entry.FlowId);
                continue;
            }
            closed.Remove(entry.FlowId);
            // Keep the exact signed bytes: Parse normalizes line endings, which would change the hash.
            files.Add(file with { Json = text, Sha256 = entry.Sha256, Calls = entry.Calls });
        }
        // First: a flow that starts one without its prompts cannot start either.
        var prompts = await scope.ServiceProvider.GetRequiredService<BrainPrompts>().ResolveAsync(index, files, fetch ? FetchPromptAsync : null, ct).ConfigureAwait(false);
        var (usable, refused) = BrainFlowSubflows.Check(prompts.Files);
        foreach (var caller in refused)
            _logger.LogWarning("Brain flow {Flow} ({Sha256}) skipped: {Problems}", caller.File.Key, caller.File.Sha256, BrainFlowValidator.InvalidSubFlow);
        return new BrainFlowSet(index, usable, needNewer, complete && prompts.Complete) { Prompts = prompts.Hashes, ClosedHere = closed };

        async Task<byte[]?> FetchPromptAsync(BrainPromptIndexEntry entry)
        {
            try { return await _store!.GetAsync($"{_options.Channel}/{entry.Path}", entry.Size, ct).ConfigureAwait(false); }
            // Larger than listed, or than the relay passes on: a bad prompt, not a bad store.
            catch (BrainFlowRefusedException ex) when (ex.Reason == BrainFlowReasons.WrongHash) { return null; }
        }
    }

    private async Task<string?> KeptFileAsync(BrainFlowIndexEntry entry, CancellationToken ct)
    {
        var text = await ReadAsync(FileKey(entry.Sha256), ct).ConfigureAwait(false);
        return text is not null && BrainFlowCatalog.Sha256Of(Encoding.UTF8.GetBytes(text)) == entry.Sha256 ? text : null;
    }

    private async Task<string> FetchFileAsync(BrainFlowIndexEntry entry, CancellationToken ct)
    {
        if (entry.Size is < 1 or > MaxFileBytes) throw new BrainFlowRefusedException(BrainFlowReasons.BadIndex, $"{entry.Key} size");
        var bytes = await _store!.GetAsync($"{_options.Channel}/{entry.Path}", entry.Size, ct).ConfigureAwait(false)
                    ?? throw new BrainFlowRefusedException(BrainFlowReasons.MissingDefinition, entry.Key);
        if (bytes.Length != entry.Size || BrainFlowCatalog.Sha256Of(bytes) != entry.Sha256)
            throw new BrainFlowRefusedException(BrainFlowReasons.WrongHash, entry.Key);
        try
        {
            return BrainFlowCatalog.DecodeUtf8(bytes);
        }
        catch (ArgumentException)
        {
            return string.Empty; // Signed but not text: the validator refuses this version as unreadable.
        }
    }

    private async Task<T> LockedAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (_locks is null) return await action().ConfigureAwait(false);
        await using (await _locks.AcquireLockAsync(LockName, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false))
            return await action().ConfigureAwait(false);
    }

    private async Task<string?> ReadAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var pair = await scope.ServiceProvider.GetRequiredService<IKeyValueStore>()
            .FindAsync(new KeyValueFilter { Key = key }, ct).ConfigureAwait(false);
        return pair?.SerializedValue;
    }

    private async Task WriteAsync(string key, string value, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IKeyValueStore>()
            .SaveAsync(new SerializedKeyValuePair { Key = key, SerializedValue = value }, ct).ConfigureAwait(false);
    }
}
