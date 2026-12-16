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
/// Review of #758 round 2 (finding 1). An answer that arrives before its gate is stored is kept in
/// Elsa's key-value store. These tests pin where that store lives in production (the runtime
/// database, so the answer survives a restart and every engine process sees it) and the store's
/// rules: an answer is kept only for a gate that is expected, taken once, and cleared by the next
/// round's request or by the gate's answer.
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

    [Test]
    public async Task AnAnswer_IsTakenOnce()
    {
        var early = new EarlyDocumentDecisions(Store());
        await early.ExpectAsync("document-decision-t-s", CancellationToken.None);
        await early.RecordAsync("document-decision-t-s", new Dictionary<string, string> { ["DecisionJson"] = "{}" }, CancellationToken.None);

        (await early.TakeAsync("document-decision-t-s", CancellationToken.None))!["DecisionJson"].Should().Be("{}");
        (await early.TakeAsync("document-decision-t-s", CancellationToken.None)).Should().BeNull();
    }

    [Test]
    public async Task TheNextRoundsRequest_ClearsAnAnswerKeptForTheLastRound()
    {
        var early = new EarlyDocumentDecisions(Store());
        await early.ExpectAsync("document-decision-t-s", CancellationToken.None);
        await early.RecordAsync("document-decision-t-s", new Dictionary<string, string> { ["DecisionJson"] = "{}" }, CancellationToken.None);

        await early.ExpectAsync("document-decision-t-s", CancellationToken.None);

        (await early.TakeAsync("document-decision-t-s", CancellationToken.None)).Should().BeNull();
    }

    [Test]
    public async Task AnAnsweredGate_IsNoLongerExpected()
    {
        var early = new EarlyDocumentDecisions(Store());
        await early.ExpectAsync("document-decision-t-s", CancellationToken.None);

        await early.ForgetAsync("document-decision-t-s", CancellationToken.None);

        (await early.IsExpectedAsync("document-decision-t-s", CancellationToken.None)).Should().BeFalse();
    }

    private static IKeyValueStore Store() => new MemoryKeyValueStore(new MemoryStore<SerializedKeyValuePair>());
}
