using System.Text;
using Tamma.FlowStore;

namespace Tamma.Api.Services.PromptStore.Published;

/// <summary>
/// Reads the prompts of the signed flow store the engine's cells read: checks the index's signature, never goes back to a
/// lower number, and checks each file's path, size and hash. A missing or bad file makes only that prompt unavailable.
/// </summary>
public sealed class PublishedPromptReader(
    BrainFlowStoreOptions options, PublishedPromptState state, IKeptPrompts kept, ILogger<PublishedPromptReader> logger, IBrainFlowObjectStore? store = null)
{
    private const int MaxIndexBytes = 1024 * 1024;

    /// <summary>A kept copy is used without its key once that key is retired, so a test build keeps its own apart from the real store's.</summary>
    private readonly string _name = (options.PublicKeys.ContainsKey(BrainFlowStoreOptions.TestKeyId) ? "test-store:" : "") + options.Channel;

    public PublishedPromptState State { get; } = state;
    public TimeSpan Refresh => options.Refresh;
    /// <summary>The unset settings that keep the store from being read; empty when it can be.</summary>
    public IReadOnlyList<string> Missing => options.Missing;

    /// <summary>
    /// Puts the kept copy in use, when there is one. Throws <see cref="BrainFlowRefusedException"/> when its envelope is not
    /// the one of the kept number and hash, or its signature is wrong while the key is still trusted.
    /// </summary>
    public async Task LoadKeptAsync(CancellationToken ct)
    {
        if (await kept.FindSetAsync(_name, ct).ConfigureAwait(false) is not { } set) return;
        var index = BrainFlowIndex.Open(Encoding.UTF8.GetBytes(set.Envelope), options.Channel, keys: null);
        if (!index.IsKept(set.Seq, set.PayloadSha256)) throw new BrainFlowRefusedException(BrainFlowReasons.IndexChanged, $"kept {set.Seq}");
        if (index.NamesKeyOf(options.PublicKeys)) BrainFlowIndex.Open(Encoding.UTF8.GetBytes(set.Envelope), options.Channel, options.PublicKeys);
        Use((await BuildAsync(index, fetch: false, ct).ConfigureAwait(false)).Set);
    }

    /// <summary>
    /// Checks the store, and keeps and uses its prompts when they changed. Throws <see cref="BrainFlowRefusedException"/>
    /// when the store cannot be read or its index is refused; the prompts in use then stay.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        var bytes = await store!.GetAsync($"{options.Channel}/index.json", MaxIndexBytes, ct).ConfigureAwait(false)
                    ?? throw new BrainFlowRefusedException(BrainFlowReasons.NoIndex);
        var index = BrainFlowIndex.Open(bytes, options.Channel, options.PublicKeys);
        if (State.Active is { } active && index.IsKept(active.Seq, active.PayloadSha256) && active.Unavailable.Count == 0) return;
        if (await kept.FindSetAsync(_name, ct).ConfigureAwait(false) is { } last) index.IsKept(last.Seq, last.PayloadSha256);

        var (set, texts) = await BuildAsync(index, fetch: true, ct).ConfigureAwait(false);
        // Not kept: another API process has a newer one, or another one with this number. The next check reads it.
        if (await kept.KeepAsync(_name, new KeptPromptSet(index.Seq, index.PayloadSha256, index.Envelope), texts, set.SystemPrompts(), ct).ConfigureAwait(false)) Use(set);
    }

    private void Use(PublishedPromptSet set)
    {
        var before = State.Active;
        State.Active = set;
        if (before?.PayloadSha256 != set.PayloadSha256)
            logger.LogInformation("Prompts of index {Seq} in use: {Count}", set.Seq, set.Prompts.Count);
        if (set.Unavailable.Count > 0 && !(before?.Unavailable ?? []).SequenceEqual(set.Unavailable))
            logger.LogWarning("Prompts missing or bad in index {Seq}: {Prompts}", set.Seq, string.Join(", ", set.Unavailable));
    }

    /// <summary>The set of an index, and the files read from the store for it.</summary>
    private async Task<(PublishedPromptSet Set, IReadOnlyDictionary<string, byte[]> Fetched)> BuildAsync(BrainFlowIndex index, bool fetch, CancellationToken ct)
    {
        var have = await kept.FindTextsAsync(index.Prompts.Values.Select(p => p.Sha256).Distinct().ToList(), ct).ConfigureAwait(false);
        var fetched = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var prompts = new List<PublishedPrompt>();
        var unavailable = new List<string>(index.UnreadablePrompts);
        foreach (var (name, entry) in index.Prompts)
        {
            byte[]? bytes = null;
            if (PublishedPrompt.IsName(name) && entry.IsFor(name))
            {
                bytes = have.GetValueOrDefault(entry.Sha256);
                if ((bytes is null || !entry.Lists(bytes)) && fetch)
                {
                    bytes = await entry.ReadAsync(store!, options.Channel, ct).ConfigureAwait(false);
                    if (bytes is not null && entry.Lists(bytes)) fetched[entry.Sha256] = bytes;
                }
            }
            if (bytes is not null && entry.Lists(bytes) && PublishedPrompt.Read(name, entry.Sha256, bytes) is { } prompt) prompts.Add(prompt);
            else unavailable.Add(name);
        }
        return (new PublishedPromptSet(index.Seq, index.PayloadSha256, prompts, unavailable) { Store = _name }, fetched);
    }
}
