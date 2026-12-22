using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Elsa.KeyValues.Contracts;
using Elsa.KeyValues.Entities;
using Elsa.KeyValues.Models;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows.Store;

/// <summary>One prompt the index lists, under <c>&lt;role&gt;/&lt;action&gt;</c> or <c>&lt;role&gt;/_system</c>.</summary>
public sealed record BrainPromptIndexEntry(string Path, string Sha256, int Size);

/// <summary>
/// The prompt texts of the flow store. The store never changes or deletes one, so each is kept in the cell's
/// database under its hash: a run that names a hash finds its text after a restart, a new index, or on another
/// cell. A text is never logged.
/// </summary>
public sealed partial class BrainPrompts(IServiceScopeFactory scopes, ILogger<BrainPrompts> logger)
{
    public const int MaxTextBytes = 64 * 1024;
    /// <summary>The most a step's prompt may have, all parts together.</summary>
    public const int MaxStepBytes = 128 * 1024;
    private const string FrontMatter = "---\n";

    private readonly ConcurrentDictionary<string, string> _read = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^## Standalone input and reply$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex StandalonePart();

    public static string SystemOf(CatalogStagePrompt prompt) => $"{prompt.Role}/_system";
    public static string ActionOf(CatalogStagePrompt prompt) => $"{prompt.Role}/{prompt.Action}";

    /// <summary>The prompts a flow names, each once.</summary>
    public static IEnumerable<string> NamesIn(CatalogFlowSpec? spec)
        => (spec?.Stages ?? new()).Select(s => s.Prompt).OfType<CatalogStagePrompt>().SelectMany(p => new[] { SystemOf(p), ActionOf(p) }).Distinct(StringComparer.Ordinal);

    /// <summary>What a step sends of a prompt file: no front matter, and nothing from the part for use without a flow on. Null when nothing is left.</summary>
    internal static string? BodyOf(string file)
    {
        if (!file.StartsWith(FrontMatter, StringComparison.Ordinal)) return null;
        var end = file.IndexOf("\n" + FrontMatter, FrontMatter.Length - 1, StringComparison.Ordinal);
        if (end < 0) return null;
        var body = file[(end + 1 + FrontMatter.Length)..];
        if (StandalonePart().Match(body) is { Success: true } standalone) body = body[..standalone.Index].TrimEnd();
        return string.IsNullOrWhiteSpace(body) ? null : body;
    }

    /// <summary>The text a run pinned by its hash.</summary>
    public async Task<string> TextOfAsync(string sha256, CancellationToken ct)
        => await FindAsync(sha256, ct).ConfigureAwait(false) is { } file && BodyOf(file) is { } text ? text
            : throw new InvalidOperationException($"prompt {sha256} is not in the cell's database");

    /// <param name="Files">The versions whose prompts are all here.</param>
    /// <param name="Hashes">The hash of each prompt they name.</param>
    /// <param name="Complete">False when a prompt the index lists could not be read as listed: the next check tries again.</param>
    internal sealed record Resolved(IReadOnlyList<BrainFlowFile> Files, IReadOnlyDictionary<string, string> Hashes, bool Complete);

    /// <summary>
    /// Reads the prompts that <paramref name="files"/> name, and leaves out each version with one that is missing or bad.
    /// <paramref name="fetch"/> is null to use only what is in the database.
    /// </summary>
    internal async Task<Resolved> ResolveAsync(
        BrainFlowIndex index, IReadOnlyList<BrainFlowFile> files, Func<BrainPromptIndexEntry, Task<byte[]?>>? fetch, CancellationToken ct)
    {
        var sizes = new Dictionary<string, int?>(StringComparer.Ordinal);
        var usable = new List<BrainFlowFile>();
        var complete = true;
        foreach (var file in files)
        {
            var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
            foreach (var name in NamesIn(spec))
                if (!sizes.ContainsKey(name)) sizes[name] = await SizeOfAsync(name).ConfigureAwait(false);
            if (NamesIn(spec).FirstOrDefault(n => sizes[n] is null) is { } missing)
                logger.LogWarning("Brain flow {Flow} skipped: prompt {Prompt} is not available", file.Key, missing);
            else if (spec?.Stages.FirstOrDefault(TooLarge) is { } stage)
                logger.LogWarning("Brain flow {Flow} skipped: the prompt of stage {Stage} is too large", file.Key, stage.StageId);
            else usable.Add(file);
        }
        return new Resolved(usable, sizes.Where(s => s.Value is not null).ToDictionary(s => s.Key, s => index.Prompts[s.Key].Sha256, StringComparer.Ordinal), complete);

        bool TooLarge(CatalogStageSpec stage)
        {
            if (stage.Prompt is not { } prompt) return false;
            // A revise round adds a few words to the brief.
            var brief = Encoding.UTF8.GetByteCount(stage.Brief?.Plain ?? stage.Title) + 64;
            return brief > MaxTextBytes || brief + sizes[SystemOf(prompt)] + sizes[ActionOf(prompt)] > MaxStepBytes;
        }

        async Task<int?> SizeOfAsync(string name)
        {
            if (!index.Prompts.TryGetValue(name, out var entry) || entry.Size is < 1 or > MaxTextBytes) return null;
            var text = await FindAsync(entry.Sha256, ct).ConfigureAwait(false);
            if (text is null)
            {
                var bytes = fetch is null ? null : await fetch(entry).ConfigureAwait(false);
                if (bytes is null || bytes.Length != entry.Size || BrainFlowCatalog.Sha256Of(bytes) != entry.Sha256)
                {
                    complete = false;
                    return null;
                }
                try { text = BrainFlowCatalog.DecodeUtf8(bytes); }
                catch (ArgumentException) { return null; }
                await KeepAsync(entry.Sha256, text, ct).ConfigureAwait(false);
            }
            return BodyOf(text) is { } body ? Encoding.UTF8.GetByteCount(body) : null;
        }
    }

    private static string Key(string sha256) => $"tamma:brain-prompts:{sha256}";

    private async Task<string?> FindAsync(string sha256, CancellationToken ct)
    {
        if (_read.TryGetValue(sha256, out var read)) return read;
        using var scope = scopes.CreateScope();
        var kept = (await scope.ServiceProvider.GetRequiredService<IKeyValueStore>().FindAsync(new KeyValueFilter { Key = Key(sha256) }, ct).ConfigureAwait(false))?.SerializedValue;
        if (kept is null || BrainFlowCatalog.Sha256Of(Encoding.UTF8.GetBytes(kept)) != sha256) return null;
        return _read[sha256] = kept;
    }

    internal async Task KeepAsync(string sha256, string text, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IKeyValueStore>()
            .SaveAsync(new SerializedKeyValuePair { Key = Key(sha256), SerializedValue = text }, ct).ConfigureAwait(false);
    }
}
