using System.Globalization;
using System.Text.Json;
using Elsa.KeyValues.Contracts;
using Elsa.KeyValues.Entities;
using Elsa.KeyValues.Models;

namespace Tamma.Activities.Documents;

/// <summary>
/// Review of #758 round 2 (finding 1) — a decision that arrives before its gate is stored is kept,
/// never lost.
///
/// <para><b>The race.</b> The lifecycle publishes the acceptance request, then the wait stores its
/// bookmark when the workflow commits. The Orchestrator can answer in between (a rule-only answer is
/// instant, and a retried publish widens the gap). The resume endpoint waits a few seconds for the
/// gate and then answered 404, which the caller reads as "already answered": the decision was dropped
/// and the run waited for ever.</para>
///
/// <para><b>The fix.</b> Two durable entries per gate, in Elsa's key-value store (the
/// <c>KeyValuePairs</c> table of the runtime database in production, so they survive a restart and
/// are shared by every engine process):</para>
/// <list type="bullet">
///   <item><description><b>Expected</b> — written by the publish step just before it sends a request.
///   It means "a decision may arrive for this gate before the gate is stored". Writing it also clears
///   any early decision left from an earlier round, so an answer to round N never decides round N+1.
///   </description></item>
///   <item><description><b>Early</b> — written by the resume endpoint when no gate is stored yet but one
///   is expected. Taken (read and deleted) by whichever comes first: the endpoint itself, if the gate
///   appeared meanwhile, or the bookmarks-persisted handler once the gate is stored.</description></item>
/// </list>
/// <para>Both are cleared when the gate is answered, expires or escalates, so a gate that was really
/// answered still gets a 404.</para>
/// </summary>
public sealed class EarlyDocumentDecisions(IKeyValueStore store)
{
    /// <summary>Prefix of the "a decision is expected for this gate" entry.</summary>
    public const string ExpectedPrefix = "tamma:document-decision:expected:";

    /// <summary>Prefix of the "a decision arrived before its gate was stored" entry.</summary>
    public const string EarlyPrefix = "tamma:document-decision:early:";

    /// <summary>Mark <paramref name="bookmarkName"/> as about to wait; drop an earlier round's early decision.</summary>
    public async Task ExpectAsync(string bookmarkName, CancellationToken ct)
    {
        await store.DeleteAsync(EarlyPrefix + bookmarkName, ct).ConfigureAwait(false);
        await store.SaveAsync(new SerializedKeyValuePair
        {
            Key = ExpectedPrefix + bookmarkName,
            SerializedValue = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        }, ct).ConfigureAwait(false);
    }

    /// <summary>True while a decision is expected for <paramref name="bookmarkName"/> and not yet answered.</summary>
    public async Task<bool> IsExpectedAsync(string bookmarkName, CancellationToken ct)
        => await store.FindAsync(new KeyValueFilter { Key = ExpectedPrefix + bookmarkName }, ct).ConfigureAwait(false) is not null;

    /// <summary>Keep a decision that found no stored gate. The latest answer wins.</summary>
    public Task RecordAsync(string bookmarkName, IReadOnlyDictionary<string, string> input, CancellationToken ct)
        => store.SaveAsync(new SerializedKeyValuePair
        {
            Key = EarlyPrefix + bookmarkName,
            SerializedValue = JsonSerializer.Serialize(input),
        }, ct);

    /// <summary>Read and delete the early decision for <paramref name="bookmarkName"/>; null when there is none.</summary>
    public async Task<Dictionary<string, object>?> TakeAsync(string bookmarkName, CancellationToken ct)
    {
        var row = await store.FindAsync(new KeyValueFilter { Key = EarlyPrefix + bookmarkName }, ct).ConfigureAwait(false);
        if (row is null) return null;
        await store.DeleteAsync(EarlyPrefix + bookmarkName, ct).ConfigureAwait(false);
        var values = JsonSerializer.Deserialize<Dictionary<string, string>>(row.SerializedValue) ?? new();
        return values.ToDictionary(kv => kv.Key, kv => (object)kv.Value, StringComparer.Ordinal);
    }

    /// <summary>The gate was answered (or will never wait): clear both entries.</summary>
    public async Task ForgetAsync(string bookmarkName, CancellationToken ct)
    {
        await store.DeleteAsync(ExpectedPrefix + bookmarkName, ct).ConfigureAwait(false);
        await store.DeleteAsync(EarlyPrefix + bookmarkName, ct).ConfigureAwait(false);
    }
}
