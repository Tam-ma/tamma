using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.KeyValues.Contracts;
using Elsa.KeyValues.Entities;
using Elsa.KeyValues.Models;
using Medallion.Threading;

namespace Tamma.Activities.Documents;

/// <summary>
/// Review of #758 (rounds 2 and 3) — the first answer to a document-decision gate is saved before
/// anything resumes the gate, and only that saved answer is ever delivered.
///
/// <para><b>Why.</b> The lifecycle publishes its acceptance request, then the wait stores its gate
/// (bookmark) when the workflow commits. An answer can arrive in between (a rule-only answer is
/// instant), and two answers can arrive at once (two deciders, or a retry). Without a saved first
/// answer the early one was dropped as "already answered", and two concurrent ones could both be
/// acknowledged while only one decided the gate.</para>
///
/// <para><b>What is kept</b>, in Elsa's key-value store (the <c>KeyValuePairs</c> table of the runtime
/// database in production, so it survives a restart and every engine process sees it):</para>
/// <list type="bullet">
///   <item><description><b>Expected</b> — written by the publish step just before it sends a request:
///   "an answer may arrive for this gate before the gate is stored". Writing it again (the same request
///   sent again) changes nothing else.</description></item>
///   <item><description><b>Answer</b> — the first answer the resume endpoint received for the round
///   the gate is waiting on (the answer records that round, and is never offered to another).
///   A later answer that is the same is acknowledged again; a different one is refused. The answer is
///   not removed when it is delivered, only when the gate itself is answered, expires or escalates
///   (<see cref="ForgetAsync"/>), so a crash between saving and resuming cannot lose it: the
///   reconciler delivers it again (a second delivery finds the gate gone and does nothing).</description></item>
/// </list>
/// <para>Every read-then-write runs under a lock per gate: the engine's distributed lock
/// (PostgreSQL advisory locks in production) when one is registered, otherwise a lock in this
/// process.</para>
///
/// <para><b>Rounds.</b> Every revision round waits on the same gate name (the decision session stays
/// the same, because parent workflows answer by it). The expected entry records the round being
/// asked about, and an answer that says which round it is for is refused when the gate is waiting on
/// a different round, so a repeat of an earlier round's answer cannot decide a later round. An answer
/// that does not say its round is not checked.</para>
/// </summary>
public sealed class EarlyDocumentDecisions(IKeyValueStore store, IDistributedLockProvider? locks = null)
{
    /// <summary>Prefix of the "an answer may arrive for this gate" entry.</summary>
    public const string ExpectedPrefix = "tamma:document-decision:expected:";

    /// <summary>Prefix of the saved first answer for a gate.</summary>
    public const string AnswerPrefix = "tamma:document-decision:answer:";

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> LocalLocks = new(StringComparer.Ordinal);

    /// <summary>How a newly received answer compares with the one already saved for its gate.</summary>
    public enum AnswerCheck
    {
        /// <summary>No answer was saved yet; this one is now saved.</summary>
        First,
        /// <summary>The same answer was saved already.</summary>
        Same,
        /// <summary>A different answer was saved already; this one is refused.</summary>
        Different,
    }

    /// <summary>Hold the lock for <paramref name="bookmarkName"/> while checking and saving its entries.</summary>
    public async Task<IAsyncDisposable> LockAsync(string bookmarkName, CancellationToken ct)
    {
        var key = LockName(bookmarkName);
        if (locks is not null and not Elsa.Common.DistributedHosting.DistributedLocks.NoopDistributedSynchronizationProvider)
            return await locks.AcquireLockAsync(key, LockWait, ct).ConfigureAwait(false);
        var local = LocalLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        if (!await local.WaitAsync(LockWait, ct).ConfigureAwait(false))
            throw new TimeoutException($"The document-decision lock {key} was not free within {LockWait.TotalSeconds:0}s.");
        return new Release(local);
    }

    /// <summary>A lock name safe for any lock provider: a hash of the gate name.</summary>
    internal static string LockName(string bookmarkName)
        => "tamma-document-decision-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bookmarkName)), 0, 16).ToLowerInvariant();

    /// <summary>
    /// Mark <paramref name="bookmarkName"/> as about to wait for the answer to revision round
    /// <paramref name="round"/>. An answer saved for this round is kept (the same request sent again);
    /// one saved for another round is removed, because it can never decide this round.
    /// </summary>
    public async Task ExpectAsync(string bookmarkName, int? round, CancellationToken ct)
    {
        await using var held = await LockAsync(bookmarkName, ct).ConfigureAwait(false);
        var saved = await ReadSavedAsync(bookmarkName, ct).ConfigureAwait(false);
        if (saved is not null && saved.Round != round)
            await store.DeleteAsync(AnswerPrefix + bookmarkName, ct).ConfigureAwait(false);
        await store.SaveAsync(new SerializedKeyValuePair
        {
            Key = ExpectedPrefix + bookmarkName,
            SerializedValue = JsonSerializer.Serialize(new Expected(
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), round)),
        }, ct).ConfigureAwait(false);
    }

    /// <summary>True while an answer is expected for <paramref name="bookmarkName"/> and the gate is not yet answered.</summary>
    public async Task<bool> IsExpectedAsync(string bookmarkName, CancellationToken ct)
        => await store.FindAsync(new KeyValueFilter { Key = ExpectedPrefix + bookmarkName }, ct).ConfigureAwait(false) is not null;

    /// <summary>
    /// The revision round the gate is waiting on, or null when nothing is expected or the round is
    /// not known.
    /// </summary>
    public async Task<int?> ExpectedRoundAsync(string bookmarkName, CancellationToken ct)
    {
        var row = await store.FindAsync(new KeyValueFilter { Key = ExpectedPrefix + bookmarkName }, ct).ConfigureAwait(false);
        if (row is null) return null;
        try
        {
            return JsonSerializer.Deserialize<Expected>(row.SerializedValue)?.Round;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Expected(
        [property: System.Text.Json.Serialization.JsonPropertyName("at")] string At,
        [property: System.Text.Json.Serialization.JsonPropertyName("round")] int? Round);

    /// <summary>
    /// Save <paramref name="input"/> as the gate's answer unless one is saved already for the round the
    /// gate is waiting on. The caller holds <see cref="LockAsync"/> for the gate.
    /// </summary>
    public async Task<AnswerCheck> SaveFirstAnswerAsync(
        string bookmarkName, IReadOnlyDictionary<string, string> input, CancellationToken ct)
    {
        var round = await ExpectedRoundAsync(bookmarkName, ct).ConfigureAwait(false);
        var saved = await ReadSavedAsync(bookmarkName, ct).ConfigureAwait(false);
        if (saved is not null && saved.Round == round)
            return SameAnswer(saved.Input, input) ? AnswerCheck.Same : AnswerCheck.Different;
        await store.SaveAsync(new SerializedKeyValuePair
        {
            Key = AnswerPrefix + bookmarkName,
            SerializedValue = JsonSerializer.Serialize(new Saved(round, new Dictionary<string, string>(input))),
        }, ct).ConfigureAwait(false);
        return AnswerCheck.First;
    }

    /// <summary>
    /// The saved answer for <paramref name="bookmarkName"/>, or null. It is always the answer for the
    /// round the gate is waiting on: <see cref="ExpectAsync"/> removes an answer saved for another round
    /// before it records the new round, so one left from an earlier round is never delivered to a later
    /// one. Reading does not remove it.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> FindAnswerAsync(string bookmarkName, CancellationToken ct)
        => (await ReadSavedAsync(bookmarkName, ct).ConfigureAwait(false))?.Input;

    private async Task<Saved?> ReadSavedAsync(string bookmarkName, CancellationToken ct)
    {
        var row = await store.FindAsync(new KeyValueFilter { Key = AnswerPrefix + bookmarkName }, ct).ConfigureAwait(false);
        if (row is null) return null;
        try
        {
            return JsonSerializer.Deserialize<Saved>(row.SerializedValue);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Saved(
        [property: System.Text.Json.Serialization.JsonPropertyName("round")] int? Round,
        [property: System.Text.Json.Serialization.JsonPropertyName("input")] Dictionary<string, string> Input);

    /// <summary>The gate names that have a saved answer (for the reconciler).</summary>
    public async Task<IReadOnlyList<string>> ListAnsweredAsync(CancellationToken ct)
    {
        var rows = await store.FindManyAsync(new KeyValueFilter { StartsWith = true, Key = AnswerPrefix }, ct).ConfigureAwait(false);
        return rows
            .Where(r => r.Key.StartsWith(AnswerPrefix, StringComparison.Ordinal))
            .Select(r => r.Key[AnswerPrefix.Length..])
            .ToList();
    }

    /// <summary>The gate was answered (or will never wait): clear both entries.</summary>
    public async Task ForgetAsync(string bookmarkName, CancellationToken ct)
    {
        await using var held = await LockAsync(bookmarkName, ct).ConfigureAwait(false);
        await store.DeleteAsync(AnswerPrefix + bookmarkName, ct).ConfigureAwait(false);
        await store.DeleteAsync(ExpectedPrefix + bookmarkName, ct).ConfigureAwait(false);
    }

    /// <summary>The workflow input a saved answer resumes the gate with.</summary>
    public static Dictionary<string, object> AsInput(IReadOnlyDictionary<string, string> answer)
        => answer.ToDictionary(kv => kv.Key, kv => (object)kv.Value, StringComparer.Ordinal);

    /// <summary>
    /// Two answers are the same when they make the same decision with the same feedback. Who sent it
    /// and on which channel does not matter: the same decision from a retry or a second channel is a
    /// repeat, not a new answer.
    /// </summary>
    public static bool SameAnswer(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        => SameJson(Value(a, "DecisionJson"), Value(b, "DecisionJson"))
           && string.Equals(Value(a, "Feedback"), Value(b, "Feedback"), StringComparison.Ordinal);

    private static string Value(IReadOnlyDictionary<string, string> d, string key)
        => d.TryGetValue(key, out var v) ? v ?? string.Empty : string.Empty;

    private static bool SameJson(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(a), JsonNode.Parse(b));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class Release(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }
}
