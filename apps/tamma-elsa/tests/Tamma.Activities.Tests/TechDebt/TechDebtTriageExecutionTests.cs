using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.TechDebt;
using Tamma.Activities.Tests.Workflows;
using Tamma.Core.TechDebt;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.TechDebt;

/// <summary>
/// Story 41-11 — the tech-debt sweep run end to end on the Elsa runtime, with the item triage
/// and the label writer stubbed: which issues it triages, in what order, what labels it writes,
/// and that one item's failure never stops the sweep.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class TechDebtTriageExecutionTests
{
    private const string Repo = "acme/app";
    private const string Tenant = "0192a8b0-0000-7000-8000-000000000042";

    [SetUp]
    public void Reset() => Script.Reset();

    private static DebtIssue Issue(int number, params string[] labels)
        => new(number, $"Debt {number}", "details", labels, $"https://example.test/{number}");

    private static string Decision(string kind, string priority, string automation)
        => $"{{\"kind\":\"{kind}\",\"priority\":\"{priority}\",\"complexity\":\"medium\",\"automation\":\"{automation}\",\"reasoning\":\"r\"}}";

    [Test]
    public async Task The_sweep_triages_open_items_labels_them_and_keeps_going_past_failures()
    {
        var source = new FakeSource(
            techDebt: new[] { Issue(1, "tech-debt"), Issue(4, "tech-debt") },
            knownIssues: new[]
            {
                Issue(2, "known-issue", "tamma:chore", "tamma:assist"), // already triaged
                Issue(3, "known-issue", "tamma:p2"),
            });
        Script.Accepted[1] = Decision("backend-bug", "p1", "assist");
        Script.Accepted[4] = Decision("chore", "p3", "auto");
        // #3 is not accepted, though its run still returns the rejected draft; #4's labels cannot be written.
        Script.Drafts[3] = Decision("chore", "p1", "auto");
        Script.LabelWriteFails.Add(4);

        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, source);

        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "outcome").Should().Be("completed");
        Output(state, "triaged").Should().Be("1");
        Output(state, "failed").Should().Be("2");

        Script.TriagedNumbers.Should().Equal(new[] { 3, 1, 4 }, "the filed p2 runs first, then oldest first; #2 is skipped");
        Script.Labels[1].Add.Should().BeEquivalentTo("tamma:backend-bug", "tamma:p1", "tamma:assist");
        Script.Labels[3].Add.Should().Equal(new[] { "tamma:needs-human" }, "a draft that was not accepted never becomes labels");
        Script.Labels[3].Remove.Should().BeEmpty();
        Script.Labels.Should().ContainKey(4, "the write was attempted");

        var events = Events(capture);
        events.Should().ContainInOrder(TechDebtTriage.Events.Started, TechDebtTriage.Events.Completed);
        events.Count(e => e == TechDebtTriage.Events.Item).Should().Be(1);
        events.Count(e => e == TechDebtTriage.Events.ItemFailed).Should().Be(2);
        events.Should().NotContain(TechDebtTriage.Events.SweepFailed);
    }

    [Test]
    public async Task An_accepted_decision_replaces_the_filed_priority()
    {
        var source = new FakeSource(techDebt: new[] { Issue(7, "tech-debt", "tamma:p3") }, knownIssues: Array.Empty<DebtIssue>());
        Script.Accepted[7] = Decision("backend-bug", "p0", "needs-human");

        await using var provider = BuildProvider(new CapturingHandler(), source);
        await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Script.Labels[7].Add.Should().BeEquivalentTo("tamma:backend-bug", "tamma:p0", "tamma:needs-human");
        Script.Labels[7].Remove.Should().Equal("tamma:p3");
    }

    [Test]
    public async Task The_item_limit_leaves_the_rest_for_the_next_sweep()
    {
        var source = new FakeSource(
            techDebt: new[] { Issue(1, "tech-debt"), Issue(2, "tech-debt"), Issue(3, "tech-debt") },
            knownIssues: Array.Empty<DebtIssue>());
        foreach (var n in new[] { 1, 2, 3 }) Script.Accepted[n] = Decision("chore", "p2", "auto");

        await using var provider = BuildProvider(new CapturingHandler(), source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant, ["maxItems"] = 2 });

        Script.TriagedNumbers.Should().Equal(1, 2);
        Output(state, "leftForNextRun").Should().Be("1");
    }

    [Test]
    public async Task A_failed_read_fails_the_sweep_and_triages_nothing()
    {
        var source = new FakeSource(techDebt: Array.Empty<DebtIssue>(), knownIssues: Array.Empty<DebtIssue>())
        { FailWith = "Listing 'tech-debt' issues failed with status 502." };

        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "outcome").Should().Be("failed");
        Output(state, "failureReason").Should().Contain("502");
        Script.TriagedNumbers.Should().BeEmpty();
        Events(capture).Should().Contain(TechDebtTriage.Events.SweepFailed).And.NotContain(TechDebtTriage.Events.Completed);
    }

    [Test]
    public async Task No_repository_fails_without_reading_anything()
    {
        var source = new FakeSource(techDebt: new[] { Issue(1, "tech-debt") }, knownIssues: Array.Empty<DebtIssue>());

        await using var provider = BuildProvider(new CapturingHandler(), source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["tenantId"] = Tenant });

        Output(state, "outcome").Should().Be("failed");
        source.Calls.Should().Be(0);
        Script.TriagedNumbers.Should().BeEmpty();
    }

    // ── harness ──────────────────────────────────────────────────────────

    private static string? Output(WorkflowState state, string key)
        => state.Output.TryGetValue(key, out var v) ? v?.ToString() : null;

    private static List<string?> Events(CapturingHandler capture)
        => ElsaRuntimeHarness.EventsIn(capture.Bodies).Select(e => e.GetProperty("eventType").GetString()).ToList();

    private static ServiceProvider BuildProvider(CapturingHandler capture, FakeSource source)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDebtIssueSource>(source);
        services.AddSingleton<ILifecycleReEntryService, NullLifecycleReEntryService>();
        services.AddElsa(elsa =>
        {
            elsa.AddActivitiesFrom<EmitTechDebtEventActivity>();
            elsa.AddWorkflow<TechDebtTriageWorkflow>();
            elsa.AddWorkflow<StubItemTriageWorkflow>();
            elsa.AddWorkflow<StubUpdateIssueStatusWorkflow>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(capture), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));
        return ElsaRuntimeHarness.Start(services.BuildServiceProvider());
    }

    private sealed class FakeSource(DebtIssue[] techDebt, DebtIssue[] knownIssues) : IDebtIssueSource
    {
        public string? FailWith { get; init; }
        public int Calls;

        public Task<IReadOnlyList<DebtIssue>> ListOpenAsync(string repository, string? tenantId, string label, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (FailWith is not null) throw new DebtIssueSourceException(FailWith);
            repository.Should().Be(Repo);
            tenantId.Should().Be(Tenant);
            return Task.FromResult<IReadOnlyList<DebtIssue>>(label == TechDebtTriage.TechDebtLabel ? techDebt : knownIssues);
        }
    }

    private static class Script
    {
        public static readonly ConcurrentDictionary<int, string> Accepted = new();
        /// <summary>A draft a run returns although it was not accepted (an escalated run can).</summary>
        public static readonly ConcurrentDictionary<int, string> Drafts = new();
        public static readonly ConcurrentBag<int> LabelWriteFails = new();
        public static readonly List<int> TriagedNumbers = new();
        public static readonly ConcurrentDictionary<int, (string[] Add, string[] Remove)> Labels = new();

        public static void Reset()
        {
            Accepted.Clear();
            Drafts.Clear();
            LabelWriteFails.Clear();
            lock (TriagedNumbers) TriagedNumbers.Clear();
            Labels.Clear();
        }

        public static int NumberOf(string? itemJson)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(itemJson) ? "{}" : itemJson);
            return doc.RootElement.TryGetProperty("number", out var n) ? n.GetInt32() : 0;
        }

        public static string[] Strings(object? raw)
        {
            if (raw is null) return Array.Empty<string>();
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(raw));
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? "").ToArray()
                : Array.Empty<string>();
        }
    }

    /// <summary>Stub <c>tech-debt-item-triage</c>: accepted when the script has a decision for the issue.</summary>
    public class StubItemTriageWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = TechDebtItemTriageWorkflow.WorkflowDefinitionId;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutAccepted", OutputName = new("accepted"), OutputValue = new(ctx =>
                    {
                        var number = Script.NumberOf(ctx.GetInput<string>("debtItemJson"));
                        lock (Script.TriagedNumbers) Script.TriagedNumbers.Add(number);
                        return (object)Script.Accepted.ContainsKey(number);
                    }) },
                    new SetOutput { Id = "OutDocument", OutputName = new("documentJson"), OutputValue = new(ctx =>
                    {
                        var number = Script.NumberOf(ctx.GetInput<string>("debtItemJson"));
                        return (object)(Script.Accepted.TryGetValue(number, out var d) ? d
                            : Script.Drafts.TryGetValue(number, out var draft) ? draft : "");
                    }) },
                    new SetOutput { Id = "OutDocumentId", OutputName = new("documentId"), OutputValue = new(_ => (object)"doc-1") },
                    new SetOutput { Id = "OutFailure", OutputName = new("failureDetail"), OutputValue = new(_ => (object)"status=escalated outcome=panel-rejected") },
                },
            };
        }
    }

    /// <summary>Stub <c>update-issue-status</c>: records the label change; fails for scripted issues.</summary>
    public class StubUpdateIssueStatusWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "update-issue-status";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(ctx =>
                    {
                        var number = Convert.ToInt32(ctx.GetInput<object>("issueNumber")?.ToString());
                        Script.Labels[number] = (Script.Strings(ctx.GetInput<object>("addLabels")),
                                                 Script.Strings(ctx.GetInput<object>("removeLabels")));
                        return (object)!Script.LabelWriteFails.Contains(number);
                    }) },
                    new SetOutput { Id = "OutReason", OutputName = new("exitReason"), OutputValue = new(_ => (object)"issue-update-failed") },
                },
            };
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                lock (Bodies) Bodies.Add(body);
            }
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true,\"persisted\":1}") };
        }
    }
}
