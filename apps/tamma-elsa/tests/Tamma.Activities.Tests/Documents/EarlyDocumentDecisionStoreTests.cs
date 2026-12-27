using Elsa.Common.Services;
using Elsa.EntityFrameworkCore.Extensions;
using Elsa.EntityFrameworkCore.Modules.Runtime;
using Elsa.Extensions;
using Elsa.KeyValues.Contracts;
using Elsa.KeyValues.Entities;
using Elsa.KeyValues.Stores;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.Documents;

namespace Tamma.Activities.Tests.Documents;

/// <summary>
/// Review of #758 (rounds 2 and 3). The first answer to a gate is saved in Elsa's key-value store
/// before anything resumes the gate. These tests pin where that store lives in production (the
/// runtime database, so the answer survives a restart and every engine process sees it) and the
/// store's rules: the first answer is kept, a repeat is recognised, a different one is refused even
/// when they arrive together, a repeat publish keeps the answer, and answering the gate clears it.
/// </summary>
[TestFixture]
public class EarlyDocumentDecisionStoreTests
{
    [Test]
    public void TheProductionRuntime_KeepsEarlyAnswers_InTheRuntimeDatabase()
    {
        // The same runtime persistence call Tamma.ElsaServer's Program.cs makes. Nothing connects:
        // the store is only resolved, never used.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.UseWorkflowRuntime(runtime =>
            runtime.UseEntityFrameworkCore(ef => ef.UsePostgreSql("Host=unused;Database=unused"))));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IKeyValueStore>().Should().BeOfType<EFCoreKeyValueStore>();
    }

    private const string Gate = "document-decision-t-s";

    private static Dictionary<string, string> Answer(string decisionJson, string feedback = "")
        => new() { ["DecisionJson"] = decisionJson, ["Feedback"] = feedback, ["DeciderId"] = "someone", ["Channel"] = "orchestrator" };

    [Test]
    public async Task TheFirstAnswer_IsKept_ARepeatIsTheSame_ADifferentOneIsRefused()
    {
        var early = new EarlyDocumentDecisions(Store());

        (await early.SaveFirstAnswerAsync(Gate, Answer("{\"kind\":\"accept\"}"), CancellationToken.None))
            .Should().Be(EarlyDocumentDecisions.AnswerCheck.First);
        (await early.SaveFirstAnswerAsync(Gate, Answer("{ \"kind\": \"accept\" }"), CancellationToken.None))
            .Should().Be(EarlyDocumentDecisions.AnswerCheck.Same, "the same decision, spelled differently, is a repeat");
        (await early.SaveFirstAnswerAsync(Gate, Answer("{\"kind\":\"accept\"}", "but fix the typo"), CancellationToken.None))
            .Should().Be(EarlyDocumentDecisions.AnswerCheck.Different);
        (await early.SaveFirstAnswerAsync(Gate, Answer("{\"kind\":\"reject\",\"reason\":\"no\"}"), CancellationToken.None))
            .Should().Be(EarlyDocumentDecisions.AnswerCheck.Different);

        (await early.FindAnswerAsync(Gate, CancellationToken.None))!["DecisionJson"].Should().Be("{\"kind\":\"accept\"}");
    }

    [Test]
    public async Task SendingTheSameRequestAgain_KeepsTheSavedAnswer()
    {
        // Review of #758 round 3 (finding 2): a repeat publish must not drop an acknowledged answer.
        var early = new EarlyDocumentDecisions(Store());
        await early.ExpectAsync(Gate, 0, CancellationToken.None);
        await early.SaveFirstAnswerAsync(Gate, Answer("{}"), CancellationToken.None);

        await early.ExpectAsync(Gate, 0, CancellationToken.None);

        (await early.FindAnswerAsync(Gate, CancellationToken.None)).Should().NotBeNull();
        (await early.FindAnswerAsync(Gate, CancellationToken.None)).Should().NotBeNull("reading does not remove it");
    }

    [Test]
    public async Task AnAnswerLeftFromAnEarlierRound_IsNeverDelivered_ToTheNextRound()
    {
        // Security review of #758 round 3: if clearing round 0's answer failed after the gate was
        // answered, round 1 (same gate name) must not be decided by it. It is not offered for
        // delivery once round 1 is asked, and round 1's own first answer is saved in its place.
        var early = new EarlyDocumentDecisions(Store());
        await early.ExpectAsync(Gate, 0, CancellationToken.None);
        await early.SaveFirstAnswerAsync(Gate, Answer("{\"kind\":\"request-revision\",\"notes\":\"r0\"}"), CancellationToken.None);
        // (round 0 is answered; clearing its entries fails, so nothing is removed)

        await early.ExpectAsync(Gate, 1, CancellationToken.None);

        (await early.FindAnswerAsync(Gate, CancellationToken.None)).Should().BeNull("round 0's answer is not round 1's");
        (await early.SaveFirstAnswerAsync(Gate, Answer("{\"kind\":\"accept\"}"), CancellationToken.None))
            .Should().Be(EarlyDocumentDecisions.AnswerCheck.First);
        (await early.FindAnswerAsync(Gate, CancellationToken.None))!["DecisionJson"].Should().Be("{\"kind\":\"accept\"}");
    }

    [Test]
    public async Task TheRoundBeingAskedAbout_IsRecorded()
    {
        var early = new EarlyDocumentDecisions(Store());
        (await early.ExpectedRoundAsync(Gate, CancellationToken.None)).Should().BeNull();

        await early.ExpectAsync(Gate, 0, CancellationToken.None);
        (await early.ExpectedRoundAsync(Gate, CancellationToken.None)).Should().Be(0);

        await early.ExpectAsync(Gate, 2, CancellationToken.None);
        (await early.ExpectedRoundAsync(Gate, CancellationToken.None)).Should().Be(2);
    }

    [Test]
    public async Task ConcurrentDifferentAnswers_OnlyOneIsSaved_AndEveryOtherIsRefused()
    {
        // Review of #758 round 3 (finding 3): two answers at once must not both be acknowledged as
        // first. The store is slowed between its read and its write so an unlocked check would let
        // several through.
        var early = new EarlyDocumentDecisions(new SlowStore(Store()));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            await Task.Yield();
            await using var held = await early.LockAsync(Gate, CancellationToken.None);
            return (i, await early.SaveFirstAnswerAsync(Gate, Answer($"{{\"n\":{i}}}"), CancellationToken.None));
        }));

        var first = results.Where(r => r.Item2 == EarlyDocumentDecisions.AnswerCheck.First).ToList();
        first.Should().ContainSingle();
        results.Count(r => r.Item2 == EarlyDocumentDecisions.AnswerCheck.Different).Should().Be(7);
        (await early.FindAnswerAsync(Gate, CancellationToken.None))!["DecisionJson"].Should().Be($"{{\"n\":{first[0].i}}}");
    }

    [Test]
    public async Task AnAnsweredGate_IsNoLongerExpected_AndItsAnswerIsCleared()
    {
        var early = new EarlyDocumentDecisions(Store());
        await early.ExpectAsync(Gate, 0, CancellationToken.None);
        await early.SaveFirstAnswerAsync(Gate, Answer("{}"), CancellationToken.None);

        await early.ForgetAsync(Gate, CancellationToken.None);

        (await early.IsExpectedAsync(Gate, CancellationToken.None)).Should().BeFalse();
        (await early.FindAnswerAsync(Gate, CancellationToken.None)).Should().BeNull();
        (await early.ListAnsweredAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Test]
    public async Task LockAsync_IgnoresElsaNoopDistributedSynchronizationProvider_AndFallsBackToLocalLock()
    {
        var noop = new Elsa.Common.DistributedHosting.DistributedLocks.NoopDistributedSynchronizationProvider();
        var early = new EarlyDocumentDecisions(new SlowStore(Store()), noop);
        var gate = "document-decision-noop-" + Guid.NewGuid().ToString("N");
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (await early.LockAsync(gate, CancellationToken.None))
        {
            var second = Task.Run(async () =>
            {
                await using (await early.LockAsync(gate, CancellationToken.None))
                    secondEntered.TrySetResult();
            });
            await Task.Delay(120);
            secondEntered.Task.IsCompleted.Should().BeFalse(
                "EarlyDocumentDecisions uses the local lock fallback for NoopDistributedSynchronizationProvider");
            _ = second;
        }

        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static IKeyValueStore Store() => new MemoryKeyValueStore(new MemoryStore<SerializedKeyValuePair>());

    /// <summary>Waits a little on every read, so a read-then-write that is not locked is easy to interleave.</summary>
    private sealed class SlowStore(IKeyValueStore inner) : IKeyValueStore
    {
        public Task SaveAsync(SerializedKeyValuePair keyValuePair, CancellationToken cancellationToken) => inner.SaveAsync(keyValuePair, cancellationToken);

        public async Task<SerializedKeyValuePair?> FindAsync(Elsa.KeyValues.Models.KeyValueFilter filter, CancellationToken cancellationToken)
        {
            var found = await inner.FindAsync(filter, cancellationToken);
            await Task.Delay(20, cancellationToken);
            return found;
        }

        public Task<IEnumerable<SerializedKeyValuePair>> FindManyAsync(Elsa.KeyValues.Models.KeyValueFilter filter, CancellationToken cancellationToken) => inner.FindManyAsync(filter, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
    }
}
