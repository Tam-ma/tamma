using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Workflows;
using P = Tamma.ElsaServer.BrainCell.DesktopRequirementsPolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Which version of <c>desktop-requirements</c> a client gets once there is one with <c>untilAnswered</c>, and a run of each,
/// on the real Elsa runtime.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopRequirementsVersionBridgeTests
{
    private const string Settles = BrainCellCapabilities.RequirementsSettledBy;
    private const string Parent = "desktop-issue-cycle";
    private ServiceProvider _provider = null!;

    [SetUp]
    public async Task SetUp()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public void The_new_version_is_valid_and_the_setting_must_be_written_out()
    {
        Problems(Version("1.1.0")).Should().Equal(Problems(SampleFlowCell.Flow(P.WorkflowId)));
        Problems(Version("1.1.0", engine: 24)).Should().Contain(BrainFlowValidator.EngineTooLow);
        Problems(Version("1.1.0", type: "JavaScript")).Should().Contain(BrainFlowValidator.InvalidUntilAnswered);
        Problems(Version("1.1.0", value: "true")).Should().Contain(BrainFlowValidator.InvalidUntilAnswered);
        Problems(Version("1.1.0", input: "UntilAnswered")).Should().Contain(BrainFlowValidator.InvalidUntilAnswered);
        BrainFlowValidator.AsksUntilAnswered(Version("1.1.0")).Should().BeTrue();
        BrainFlowValidator.AsksUntilAnswered(Version("1.1.0", value: false)).Should().BeFalse();
        BrainFlowValidator.AsksUntilAnswered(SampleFlowCell.Flow(P.WorkflowId)).Should().BeFalse();
    }

    [Test]
    public async Task A_client_without_the_capability_keeps_the_older_version()
    {
        await SeedAsync(Version("1.1.0"), Version("1.2.0"));
        (await VersionOfAsync(Value(await StartAsync()))).Should().Be(("1.0.0", false));
        (await VersionOfAsync(Value(await StartAsync("optional_max_turns", "marked_answers")))).Should().Be(("1.0.0", false));
        (await VersionOfAsync(Value(await StartAsync(Settles)))).Should().Be(("1.2.0", true));
        (await ListedAsync()).Should().Be("1");
        (await ListedAsync(Settles)).Should().Be("3");
    }

    [Test]
    public async Task A_newer_version_without_the_setting_is_everyones()
    {
        await SeedAsync(Version("1.1.0"), Version("1.2.0", value: false));
        (await VersionOfAsync(Value(await StartAsync()))).Should().Be(("1.2.0", false));
        (await ListedAsync()).Should().Be("3");
    }

    [Test]
    public async Task With_no_older_version_the_start_is_refused_and_the_catalog_leaves_the_flow_out()
    {
        await SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Where(f => f.FlowId != P.WorkflowId).Append(Version("1.1.0")).ToArray());
        var refused = await StartAsync();
        (refused.StatusCode, refused.Error).Should().Be((422, "client_update_required"));
        (await ListedAsync()).Should().BeNull();
        (await ListedAsync(Settles)).Should().Be("1");
    }

    [Test]
    public async Task A_run_of_the_new_version_is_not_handed_to_a_client_without_the_capability()
    {
        await SeedAsync(Version("1.1.0"));
        var request = Request(Settles);
        var started = Value(await Bridge(b => b.StartAsync(request, default)));
        var without = await Bridge(b => b.StartAsync(Again(request), default));
        (without.StatusCode, without.Error).Should().Be((422, "client_update_required"));
        Value(await Bridge(b => b.StartAsync(Again(request, Settles), default))).ElsaInstanceId.Should().Be(started.ElsaInstanceId);

        // A run of the older version is any client's, as before.
        var old = Request();
        started = Value(await Bridge(b => b.StartAsync(old, default)));
        Value(await Bridge(b => b.StartAsync(Again(old, Settles), default))).ElsaInstanceId.Should().Be(started.ElsaInstanceId);
        Value(await Bridge(b => b.StartAsync(Again(old), default))).ElsaInstanceId.Should().Be(started.ElsaInstanceId);
    }

    /// <summary>A flow that starts requirements by a range keeps working for the older client, on the version it had.</summary>
    [TestCase(false, "1.0.0")]
    [TestCase(true, "1.1.0")]
    public async Task A_flow_that_takes_it_by_a_range_gets_the_version_the_client_can_run(bool settles, string version)
    {
        var parent = Rewrite(SampleFlowCell.Flow(Parent), "1.0.0", root =>
        {
            root["requires"]!["engine"] = ">=25";
            root["requires"]!["flows"]!.AsObject()[P.WorkflowId] = "^1.0.0";
        });
        await SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Where(f => f.FlowId != Parent).Append(parent).Append(Version("1.1.0")).ToArray());
        var request = Request(settles ? new[] { Settles } : Array.Empty<string>());
        var r = Value(await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = request.RunId, Caller = request.Caller, WorkflowId = Parent, Issue = request.Issue, ProtocolVersion = "v2",
            RunContext = request.RunContext, Capabilities = request.Capabilities,
        }, default)));
        var properties = await PropertiesAsync(r);
        JsonNode.Parse(properties[ElsaBrainCellBridgeService.PropSubflows].ToString()!)![P.WorkflowId]!["version"]!.GetValue<string>().Should().Be(version);
        properties.ContainsKey(ElsaBrainCellBridgeService.PropRequirementsSettledBy).Should().Be(settles);
    }

    /// <summary>The whole way: more rounds than the old limit, an empty <c>ask</c>, the second one, the general question, and a change.</summary>
    [Test]
    public async Task A_run_asks_until_it_is_answered()
    {
        await SeedAsync(Version("1.1.0", changes: 1));
        var r = Value(await StartAsync(Settles, BrainCellCapabilities.MarkedAnswers));
        for (var round = 1; round <= 5; round++)
        {
            r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
            r = await NextAsync(r, P.Ask, Ask($"Question {round}?"));
            (WaitOf(r).ReasonCode, WaitOf(r).Purpose).Should().Be(("clarifying_questions", "question"));
            r = Value(await AnswerAsync(r, P.ChoiceAnswer));
            r = await NextAsync(r, P.Incorporate, new() { NewQuestions = false });
        }

        // Nothing asked, and not a word about why: ask once more, as a step of its own.
        r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
        var first = r.BookmarkToken;
        r = await NextAsync(r, P.Ask, new() { Questions = new(), SettledBy = "something_new" });
        r.BookmarkToken.Should().NotBe(first);
        r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.Brief.Should().Contain("Something is still open");
        r = await NextAsync(r, P.Ask, Ask());
        var wait = WaitOf(r);
        (wait.ReasonCode, wait.Questions!.Single().Id, wait.Questions!.Single().Text).Should().Be(("questions_unsettled", "r6q1", P.GeneralQuestion));
        wait.Options.Where(o => o.Orchestrator).Select(o => o.Id).Should().Equal(P.ChoiceEscalate);

        // Nobody but the person answers it, and the same wait stays open.
        (await AnswerAsync(r, P.ChoiceAnswer, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        r = Value(await AnswerAsync(r, P.ChoiceEscalate, AnsweredBy.Auto));
        (WaitOf(r).WaitId, WaitOf(r).Questions!.Single().Text).Should().Be((wait.WaitId, P.GeneralQuestion));

        // The person's answers cover it now: written, and not on assumptions.
        r = Value(await AnswerAsync(r, P.ChoiceAnswer));
        r = await NextAsync(r, P.Incorporate, new() { NewQuestions = true });
        r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
        r = await NextAsync(r, P.Ask, new() { SettledBy = "answers" });
        r = await NextAsync(r, P.Write, null, document: true);
        (WaitOf(r).ReasonCode, WaitOf(r).Assumed, WaitOf(r).Purpose).Should().Be(("requirements_review", null, "approval"));
        WaitOf(r).Options.Where(o => o.Orchestrator).Select(o => o.Id).Should().Equal(P.ChoiceApprove, P.ChoiceChange);

        // One automatic change, as this version says, and then the person's.
        r = Value(await AnswerAsync(r, P.ChoiceChange, AnsweredBy.Auto));
        r = await NextAsync(r, P.Incorporate, new() { NewQuestions = false });
        r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictProceed });
        r = await NextAsync(r, P.Write, null, document: true);
        WaitOf(r).Options.Where(o => o.Orchestrator).Select(o => o.Id).Should().Equal(P.ChoiceApprove);
        Value(await AnswerAsync(r, P.ChoiceApprove)).Decision.Should().BeOfType<InternalCellDecision.Complete>().Which.Body!.Assumed.Should().BeFalse();
    }

    /// <summary>Without <c>marked_answers</c> an answer that does not say whose it is would open the same wait for ever, so it is refused.</summary>
    [Test]
    public async Task An_answer_that_does_not_say_whose_it_is_is_refused_where_that_decides()
    {
        await SeedAsync(Version("1.1.0"));
        var r = Value(await StartAsync(Settles));
        r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
        r = await NextAsync(r, P.Ask, new());
        r = await NextAsync(r, P.Ask, new());
        foreach (var choice in new[] { P.ChoiceAnswer, P.ChoiceProceed, P.ChoiceEscalate })
        {
            var refused = await AnswerAsync(r, choice, null);
            (refused.StatusCode, refused.Error).Should().Be((400, "approval_requires_user"));
        }
        r = Value(await AnswerAsync(r, P.ChoiceProceed));
        r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(P.Write);
    }

    /// <summary>An automatic answer that changes nothing opens the same wait again, and does not move its deadline.</summary>
    [Test]
    public async Task A_wait_that_opens_again_keeps_its_deadline()
    {
        await SeedAsync(Version("1.1.0", timeout: 3600));
        var r = Value(await StartAsync(Settles));
        r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
        r = await NextAsync(r, P.Ask, new());
        r = await NextAsync(r, P.Ask, new());
        var (id, expires) = (WaitOf(r).WaitId, WaitOf(r).ExpiresAtMs);
        expires.Should().BePositive();
        foreach (var choice in new[] { P.ChoiceAnswer, P.ChoiceEscalate })
        {
            await Task.Delay(20);
            r = Value(await AnswerAsync(r, choice, AnsweredBy.Auto));
            (WaitOf(r).WaitId, WaitOf(r).ExpiresAtMs).Should().Be((id, expires));
        }
        Value(await AnswerAsync(r, P.ChoiceAnswer)).Decision.Should().BeOfType<InternalCellDecision.Execute>();
    }

    /// <summary>
    /// "Hand it to a person" by the Orchestrator does so at once: it cannot answer that question any more, whether or not
    /// the client reads the marks. The question itself, its id and its deadline stay when it was the person's already.
    /// </summary>
    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task A_question_the_orchestrator_hands_over_is_the_persons(bool marked, bool general)
    {
        await SeedAsync(Version("1.1.0"));
        var r = Value(await StartAsync(marked ? new[] { Settles, BrainCellCapabilities.MarkedAnswers } : new[] { Settles }));
        r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
        if (general) r = await NextAsync(r, P.Ask, new());
        else
        {
            r = Value(await AnswerAsync(await NextAsync(r, P.Ask, Ask("A?", "B?")), P.ChoiceAnswer, AnsweredBy.Auto));
            r = await NextAsync(r, P.Incorporate, new() { NewQuestions = false });
            r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
        }
        r = await NextAsync(r, P.Ask, general ? new() : Ask("B?"));
        var asked = WaitOf(r);
        asked.ReasonCode.Should().Be("questions_unsettled");

        r = Value(await AnswerAsync(r, P.ChoiceEscalate, AnsweredBy.Auto));
        var wait = WaitOf(r);
        (wait.ReasonCode, wait.WaitId == asked.WaitId).Should().Be(("questions_unsettled", general));
        wait.Questions!.Select(q => q.Text).Should().Equal(asked.Questions!.Select(q => q.Text));
        wait.Options.Should().NotContain(o => o.Orchestrator);
        foreach (var choice in new[] { P.ChoiceAnswer, P.ChoiceProceed, P.ChoiceEscalate })
        foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
            (await AnswerAsync(r, choice, by)).Error.Should().Be("approval_requires_user", $"{choice} by {by}");

        r = Value(await AnswerAsync(r, P.ChoiceAnswer));
        r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(P.Incorporate);
    }

    /// <summary>1.0.0 has its limit of three rounds, and does not read what settled a question, whatever the client declares.</summary>
    [Test]
    public async Task A_run_of_the_older_version_is_as_it_was()
    {
        await SampleFlowCell.SeedAsync(_provider);
        var r = Value(await StartAsync(Settles));
        r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
        r = await NextAsync(r, P.Ask, Ask("Which users?"));
        r = Value(await AnswerAsync(r, P.ChoiceAnswer));
        r = await NextAsync(r, P.Incorporate, new() { NewQuestions = true });
        r = await NextAsync(r, P.Assess, new() { Verdict = P.VerdictClarify });
        r = await NextAsync(r, P.Ask, new() { SettledBy = "answers" });
        r = await NextAsync(r, P.Write, null, document: true);
        (WaitOf(r).Assumed, WaitOf(r).AssumptionReason).Should().Be((true, "no_new_questions"));
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private Task SeedAsync(params BrainFlowFile[] versions) => SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Concat(versions).ToArray());

    private static BrainFlowFile Version(string version, int engine = 25, object? value = null, string type = "Literal", string input = "untilAnswered", int changes = 0, int timeout = 0)
        => Rewrite(SampleFlowCell.Flow(P.WorkflowId), version, root =>
        {
            root["requires"]!["engine"] = $">={engine}";
            var init = root["root"]!["activities"]!.AsArray().Single(a => a!["type"]!.GetValue<string>() == BrainEngine.RequirementsInitTypeName)!.AsObject();
            init[input] = Input("Boolean", type, value is string text ? JsonValue.Create(text) : JsonValue.Create(value as bool? ?? true));
            if (timeout > 0) init["waitTimeoutSeconds"] = Input("Int32", "Literal", JsonValue.Create(timeout));
            if (changes > 0) init["maxChangeRounds"] = Input("Int32", "Literal", JsonValue.Create(changes));
        });

    private static JsonObject Input(string typeName, string type, JsonNode value)
        => new() { ["typeName"] = typeName, ["expression"] = new JsonObject { ["type"] = type, ["value"] = value } };

    private static BrainFlowFile Rewrite(BrainFlowFile flow, string version, Action<JsonNode> change)
    {
        var root = JsonNode.Parse(flow.Json)!;
        root["customProperties"]!["tamma:flowVersion"] = version;
        change(root);
        return BrainFlowCatalog.Parse(root.ToJsonString(), Path.Combine(Path.GetDirectoryName(flow.Path)!, version + ".json"));
    }

    private static IEnumerable<string> Problems(BrainFlowFile file) => BrainFlowValidator.Validate(file, BrainFlowLoader.PrivateServices()).Select(p => p.Rule);

    private static InternalCellStartRequest Request(params string[] capabilities) => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = P.WorkflowId,
        Issue = new IssueContext { Title = "Add CSV export" },
        ProtocolVersion = "v2",
        RunContext = new() { DeviceId = "dev-1", ThreadId = "thread-1", Origin = RunOrigin.Chat },
        Capabilities = capabilities.Length == 0 ? null : capabilities.ToList(),
    };

    private static InternalCellStartRequest Again(InternalCellStartRequest r, params string[] capabilities) => new()
    {
        RunId = r.RunId, Caller = r.Caller, WorkflowId = r.WorkflowId, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion, RunContext = r.RunContext,
        Capabilities = capabilities.ToList(),
    };

    private static InternalCaller Caller() => new() { TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(params string[] capabilities)
        => Bridge(b => b.StartAsync(Request(capabilities), default));

    /// <summary>The version the catalog lists for this client, as the number of its row (the oldest is 1); null when it leaves the flow out.</summary>
    private async Task<string?> ListedAsync(params string[] capabilities)
        => Value(await Bridge(b => b.CatalogAsync(new InternalCellCatalogRequest
        {
            Caller = Caller(), ProtocolVersion = "v2", Capabilities = capabilities.ToList(),
        }, default))).Workflows.SingleOrDefault(w => w.Id == P.WorkflowId)?.WorkflowVersion.Split('@').Last();

    private async Task<IDictionary<string, object>> PropertiesAsync(InternalCellDirectiveResponse r)
    {
        using var scope = _provider.CreateScope();
        return (await (await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(r.ElsaInstanceId)).ExportStateAsync()).Properties;
    }

    private async Task<(string Version, bool Needs)> VersionOfAsync(InternalCellDirectiveResponse r)
    {
        var properties = await PropertiesAsync(r);
        return (properties[DesktopStepMailbox.FlowVersionProperty].ToString()!, properties.ContainsKey(ElsaBrainCellBridgeService.PropRequirementsSettledBy));
    }

    private static RequirementsReceipt Ask(params string[] texts) => new() { Questions = texts.Select(t => new WaitQuestion { Text = t }).ToList() };

    private async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse r, string stage, RequirementsReceipt? requirements, bool document = false)
        => Value(await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken, StepSeq = 1, StageId = stage,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, Requirements = requirements,
                Documents = document ? new() { new DocumentSummary { Kind = DocumentKind.Plan, Sha256 = new string('c', 64), ByteLen = 99 } } : new(),
            },
        }, default)));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> AnswerAsync(InternalCellDirectiveResponse r, string choice, AnsweredBy? by = AnsweredBy.User)
        => Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken, WaitId = WaitOf(r).WaitId, Choice = choice, AnsweredBy = by,
        }, default));

    private static InternalAwaitHuman WaitOf(InternalCellDirectiveResponse r) => r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    private static T Value<T>(BrainCellResult<T> result)
    {
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }
}
