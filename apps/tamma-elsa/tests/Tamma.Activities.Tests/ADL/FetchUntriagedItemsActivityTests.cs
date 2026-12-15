using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Options;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.TechDebt;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// Story 44-7 AC1 (Test 2) — verifies <see cref="FetchUntriagedItemsActivity"/>
/// deserializes the real <c>{ issues, total }</c> envelope, maps string/int
/// platform numbers &amp; <c>html_url</c>, and filters already-triaged issues.
/// </summary>
[TestFixture]
public class FetchUntriagedItemsActivityTests
{
    private const string DebtIssues = """
        {
          "issues": [
            { "number": 201, "title": "Raw issue", "labels": [] },
            { "number": 202, "title": "Deferred finding", "labels": [{ "name": "tech-debt" }, { "name": "tamma:p2" }] },
            { "number": 203, "title": "Known issue", "labels": ["Known-Issue"] }
          ],
          "total": 3
        }
        """;

    [Test]
    public async Task Debt_issues_are_left_to_the_tech_debt_sweep_when_one_is_scheduled_for_the_repository()
    {
        var lookup = new FakeScheduleLookup(answer: true);

        var items = await RunAsync(DebtIssues, lookup, tenantId: "0192a8b0-0000-7000-8000-000000000042");

        items.Select(i => i.Number).Should().Equal(new[] { 201 }, "the scheduled sweep owns them, so they are never triaged twice");
        lookup.Asked.Should().Equal(("0192a8b0-0000-7000-8000-000000000042", "Tam-ma/tamma"));
    }

    [Test]
    public async Task Debt_issues_are_triaged_here_when_no_sweep_is_scheduled()
    {
        var items = await RunAsync(DebtIssues, new FakeScheduleLookup(answer: false), tenantId: "0192a8b0-0000-7000-8000-000000000042");

        items.Select(i => i.Number).Should().Equal(new[] { 201, 202, 203 },
            "nothing else would triage them, and a hand-added tech-debt label must not hide an issue");
    }

    [Test]
    public async Task Debt_issues_are_triaged_here_when_the_schedule_cannot_be_read_or_there_is_no_lookup()
    {
        (await RunAsync(DebtIssues, new FakeScheduleLookup(answer: true) { Throws = true }, tenantId: "0192a8b0-0000-7000-8000-000000000042"))
            .Select(i => i.Number).Should().Equal(201, 202, 203);
        (await RunAsync(DebtIssues, lookup: null, tenantId: "0192a8b0-0000-7000-8000-000000000042"))
            .Select(i => i.Number).Should().Equal(201, 202, 203);
    }

    private sealed class FakeScheduleLookup(bool answer) : IDebtSweepScheduleLookup
    {
        public bool Throws { get; init; }
        public List<(string Tenant, string Repository)> Asked { get; } = new();

        public Task<bool> HasActiveSweepAsync(string tenantId, string repository, CancellationToken ct)
        {
            Asked.Add((tenantId, repository));
            if (Throws) throw new InvalidOperationException("database unavailable");
            return Task.FromResult(answer);
        }
    }

    private static async Task<List<TriageItem>> RunAsync(string issuesJson, IDebtSweepScheduleLookup? lookup, string? tenantId)
    {
        var handler = new SelectWorkItemActivityTests.StubHttpMessageHandler(req =>
            req.RequestUri!.AbsolutePath.EndsWith("/api/engine/issues")
                ? SelectWorkItemActivityTests.JsonResponse(issuesJson)
                : SelectWorkItemActivityTests.JsonResponse("[]"));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Anthropic:UseMock"] = "false",
                ["Engine:CallbackUrl"] = "http://engine-callback.test",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.AddActivity<FetchUntriagedItemsActivity>());
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHttpClientFactory>(new SelectWorkItemActivityTests.SingleHandlerHttpClientFactory(handler));
        if (lookup is not null) services.AddSingleton(lookup);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(
            new FetchUntriagedProbeWorkflow("Tam-ma/tamma", tenantId), new RunWorkflowOptions(), CancellationToken.None);
        result.WorkflowState.Status.Should().Be(WorkflowStatus.Finished);
        return JsonSerializer.Deserialize<List<TriageItem>>((string)result.WorkflowState.Output["itemsJson"])!
            .Where(i => i.Type == "issue").ToList();
    }

    [Test]
    public async Task Parses_the_real_envelope_shape()
    {
        var handler = new SelectWorkItemActivityTests.StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/engine/issues"))
            {
                return SelectWorkItemActivityTests.JsonResponse("""
                    {
                      "issues": [
                        {
                          "number": "101",
                          "title": "Untriaged raw issue",
                          "body": "Needs triage",
                          "html_url": "https://github.com/Tam-ma/tamma/issues/101",
                          "labels": []
                        },
                        {
                          "number": 102,
                          "title": "Already triaged bug",
                          "html_url": "https://github.com/Tam-ma/tamma/issues/102",
                          "labels": [{ "name": "bug" }, { "name": "tamma:backend-bug" }, { "name": "tamma:auto" }]
                        }
                      ],
                      "total": 2
                    }
                    """);
            }
            return SelectWorkItemActivityTests.JsonResponse("[]");
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Anthropic:UseMock"] = "false",
                ["Engine:CallbackUrl"] = "http://engine-callback.test",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.AddActivity<FetchUntriagedItemsActivity>());
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHttpClientFactory>(
            new SelectWorkItemActivityTests.SingleHandlerHttpClientFactory(handler));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IWorkflowRunner>();

        var result = await runner.RunAsync(
            new FetchUntriagedProbeWorkflow("Tam-ma/tamma"),
            new RunWorkflowOptions(),
            CancellationToken.None);

        result.WorkflowState.Status.Should().Be(WorkflowStatus.Finished);
        result.WorkflowState.Output["totalCount"].Should().Be(1);

        var itemsJson = (string)result.WorkflowState.Output["itemsJson"];
        var items = JsonSerializer.Deserialize<List<TriageItem>>(itemsJson)!;
        items.Should().ContainSingle();
        items[0].Number.Should().Be(101);
        items[0].Title.Should().Be("Untriaged raw issue");
        items[0].Url.Should().Be("https://github.com/Tam-ma/tamma/issues/101");
    }

    private sealed class FetchUntriagedProbeWorkflow(string repo, string? tenantId = null) : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            var itemsVar = builder.WithVariable<string>("ItemsJson", "[]");
            var totalVar = builder.WithVariable<int>("TotalCount", 0);

            builder.Root = new Sequence
            {
                Activities =
                {
                    new FetchUntriagedItemsActivity
                    {
                        Id = "FetchUntriaged",
                        Repository = new Input<string>(repo),
                        TenantId = new Input<string?>(tenantId),
                        ItemsJson = new Output<string>(itemsVar),
                        TotalCount = new Output<int>(totalVar),
                    },
                    new SetOutput { Id = "OutItems", OutputName = new("itemsJson"), OutputValue = new(ctx => (object)itemsVar.Get(ctx)) },
                    new SetOutput { Id = "OutTotal", OutputName = new("totalCount"), OutputValue = new(ctx => (object)totalVar.Get(ctx)) },
                }
            };
        }
    }
}
