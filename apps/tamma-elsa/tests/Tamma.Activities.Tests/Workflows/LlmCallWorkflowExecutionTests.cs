using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Options;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Context;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.Security;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Runs the REAL <see cref="LlmCallWorkflow"/> (<c>llm-call</c>) — the one path every
/// model call in the engine takes — through a real <see cref="IWorkflowRunner"/>. Only
/// the HTTP layer is faked: <c>POST /api/v1/llm/call</c> answers from a per-provider
/// script, everything else 404s (so prompt/convention/agent resolution take their
/// documented fallbacks).
///
/// <para>Before this fixture no test executed the workflow (0 of its 160 branches were
/// covered); its tests were all structural. These pin the retry / provider-failover /
/// fail-closed behaviour the workflow's own docs promise.</para>
/// </summary>
[TestFixture]
public class LlmCallWorkflowExecutionTests
{
    private const int MaxRetries = 3; // LlmCallWorkflow's MaxRetries variable default

    [Test]
    public async Task FirstProviderSucceeds_ReturnsItsResponse_AndCallsNothingElse()
    {
        var api = new FakeLlmApi().Script("anthropic", Ok("hello"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        output["success"].Should().Be(true);
        output["llmResponse"].Should().Be("hello");
        output["providerUsed"].Should().Be("anthropic");
        output["tokensUsed"].Should().Be(15);
        api.CallsTo("anthropic").Should().Be(1);
        api.CallsTo("openai").Should().Be(0);
        api.Event(ReviewerProviderEvents.Recorded).Should().BeNull("only a reviewer call, which names the author's provider, is recorded");
    }

    [TestCase(429)]
    [TestCase(502)]
    [TestCase(503)]
    [TestCase(504)]
    public async Task TransientFailure_IsRetriedOnTheSameProvider(int status)
    {
        var api = new FakeLlmApi().Script("anthropic", Fail(status), Ok("second time lucky"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        output["success"].Should().Be(true);
        output["llmResponse"].Should().Be("second time lucky");
        api.CallsTo("anthropic").Should().Be(2);
        api.CallsTo("openai").Should().Be(0);
    }

    [Test]
    public async Task TransportFailure_IsTreatedAsTransient_AndRetried()
    {
        // A raw 5xx from the API itself nulls the response; the shim maps that to
        // httpStatusCode 0, which RetryCheck treats as transient.
        var api = new FakeLlmApi().Script("anthropic", Raw(HttpStatusCode.InternalServerError), Ok("recovered"));

        var output = await RunAsync(api, chain: ["anthropic"]);

        output["success"].Should().Be(true);
        api.CallsTo("anthropic").Should().Be(2);
    }

    [Test]
    public async Task PersistentTransientFailure_StopsAtMaxRetries_ThenFailsOver()
    {
        var api = new FakeLlmApi()
            .Script("anthropic", Enumerable.Repeat(Fail(503), 10).ToArray())
            .Script("openai", Ok("from openai"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        output["success"].Should().Be(true);
        output["providerUsed"].Should().Be("openai");
        output["llmResponse"].Should().Be("from openai");
        api.CallsTo("anthropic").Should().Be(MaxRetries, "retries are bounded per provider");
    }

    [TestCase(400)]
    [TestCase(401)]
    [TestCase(422)]
    public async Task NonTransientFailure_IsNotRetried_AndFailsOverImmediately(int status)
    {
        var api = new FakeLlmApi()
            .Script("anthropic", Fail(status), Ok("must not be reached"))
            .Script("openai", Ok("from openai"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        output["providerUsed"].Should().Be("openai");
        api.CallsTo("anthropic").Should().Be(1, "retrying a bad request burns budget for nothing");
    }

    [Test]
    public async Task EveryProviderFails_ReportsFailure_WithDiagnosticsForEachAttempt()
    {
        var api = new FakeLlmApi()
            .Script("anthropic", Fail(400))
            .Script("openai", Enumerable.Repeat(Fail(503), 10).ToArray());

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        output["success"].Should().Be(false);
        output["llmResponse"].Should().Be("", "a failed call must never look like an empty answer with success");
        output["providerUsed"].Should().Be("");

        var workflowOutput = JsonSerializer.Deserialize<LlmCallWorkflowOutput>((string)output["workflowOutput"])!;
        workflowOutput.Success.Should().BeFalse();
        workflowOutput.ErrorMessage.Should().Be("All providers in the chain failed");
        workflowOutput.Diagnostics.Should().HaveCount(1 + MaxRetries);
        workflowOutput.Diagnostics.Should().OnlyContain(d => !d.Succeeded);
        api.CallsTo("openai").Should().Be(MaxRetries);
    }

    [Test]
    public async Task EveryProviderFails_AndOneRefusedItsModel_TheFailureSaysWhyAndHowToUseIt()
    {
        // Port of Desktop #540 (review of #675): callers that read only the top-level message
        // still see the refusal and how to name the model.
        var api = new FakeLlmApi()
            .Script("ollama", Fail(422, failureCode: "WEAKER_MODEL_ONLY", reason: "name it in the provider settings"))
            .Script("openai", Fail(400));

        var output = await RunAsync(api, chain: ["ollama", "openai"]);

        var workflowOutput = JsonSerializer.Deserialize<LlmCallWorkflowOutput>((string)output["workflowOutput"])!;
        workflowOutput.ErrorMessage.Should().StartWith("All providers in the chain failed. ")
            .And.Contain("name it in the provider settings");
        workflowOutput.Diagnostics.Should().Contain(d => d.FailureCode == DiagnosticFailureCodes.ModelRefused);
        api.CallsTo("ollama").Should().Be(1, "a refusal is not retried");
    }

    // Port of tamma-desktop #598 (rounds 2-3): a call whose tool loop ran a tool that may
    // change something, then failed, is not retried and not run on another provider.
    [Test]
    public async Task AFailureAfterAChange_IsNotRetried_AndNoOtherProviderRuns()
    {
        var api = new FakeLlmApi()
            .Script("anthropic", Fail(503, noFailover: true, changedTools: ["file_write"]), Ok("must not be reached"))
            .Script("openai", Ok("must not be reached"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        output["success"].Should().Be(false);
        api.CallsTo("anthropic").Should().Be(1, "a retry would run the changes again");
        api.CallsTo("openai").Should().Be(0, "another provider would start the work over on a changed workspace");
        var workflowOutput = JsonSerializer.Deserialize<LlmCallWorkflowOutput>((string)output["workflowOutput"])!;
        workflowOutput.ErrorMessage.Should().Contain("file_write").And.Contain("not run again");
        workflowOutput.Diagnostics.Should().ContainSingle(d => d.NoFailover && d.ChangedTools!.SequenceEqual(new[] { "file_write" }));
    }

    // Port of tamma-desktop #621: an attempt that changed only the workspace and ran out of
    // quota is handed over. The next provider gets the person's words unchanged, then the
    // record of what was done, and carries on.
    [Test]
    public async Task AWorkspaceOnlyAttemptThatRanOut_IsHandedOver_WithItsRecord()
    {
        const string record = "## This continues an earlier attempt\n\nFiles it changed: `src/sort.js`";
        var api = new FakeLlmApi()
            .Script("anthropic", Fail(402, failureCode: "QUOTA_EXHAUSTED", changedTools: ["file_write"], handover: record), Ok("must not be reached"))
            .Script("openai", Ok("carried on"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        output["success"].Should().Be(true);
        api.CallsTo("anthropic").Should().Be(1, "a used-up limit is not retried on the same provider");
        api.CallsTo("openai").Should().Be(1);
        api.Prompts["anthropic"].Should().NotContain("earlier attempt");
        api.Prompts["openai"].Should().StartWith("say hi").And.Contain(record);
        var workflowOutput = JsonSerializer.Deserialize<LlmCallWorkflowOutput>((string)output["workflowOutput"])!;
        workflowOutput.Diagnostics.Should().Contain(d => d.ProviderName == "anthropic" && !d.NoFailover && d.Handover == record);
    }

    [Test]
    public async Task ARefusalThenAFailureAfterAChange_SaysCheckTheResult_AndKeepsBothAttempts()
    {
        var api = new FakeLlmApi()
            .Script("ollama", Fail(422, failureCode: "WEAKER_MODEL_ONLY", reason: "name it in the provider settings"))
            .Script("anthropic", Fail(503, noFailover: true, changedTools: ["shell_execute"]))
            .Script("openai", Ok("must not be reached"));

        var output = await RunAsync(api, chain: ["ollama", "anthropic", "openai"]);

        output["success"].Should().Be(false);
        api.CallsTo("openai").Should().Be(0);
        var workflowOutput = JsonSerializer.Deserialize<LlmCallWorkflowOutput>((string)output["workflowOutput"])!;
        workflowOutput.ErrorMessage.Should().Contain("shell_execute").And.Contain("check its result");
        workflowOutput.Diagnostics.Select(d => d.ProviderName).Should().Equal("ollama", "anthropic");
    }

    [Test]
    public async Task AFailureAfterOnlyReads_IsRetried_AndMovesToTheNextProvider()
    {
        var api = new FakeLlmApi()
            .Script("anthropic", Fail(503), Fail(503), Fail(503))
            .Script("openai", Ok("ok"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        output["providerUsed"].Should().Be("openai");
        api.CallsTo("anthropic").Should().Be(3);
    }

    [Test]
    public async Task SuccessAfterFailover_KeepsTheFailedAttemptsInTheDiagnostics()
    {
        var api = new FakeLlmApi()
            .Script("anthropic", Fail(400))
            .Script("openai", Ok("ok"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"]);

        var workflowOutput = JsonSerializer.Deserialize<LlmCallWorkflowOutput>((string)output["workflowOutput"])!;
        workflowOutput.SuccessfulProvider.Should().Be("openai");
        workflowOutput.Diagnostics.Select(d => (d.ProviderName, d.Succeeded))
            .Should().Equal(("anthropic", false), ("openai", true));
    }

    [Test]
    public async Task ProvidersOutsideTheAllowlist_AreNeverCalled()
    {
        var api = new FakeLlmApi()
            .Script("evil-proxy", Ok("exfiltrated"))
            .Script("openai", Ok("from openai"));

        var output = await RunAsync(api, chain: ["evil-proxy", "openai"]);

        output["providerUsed"].Should().Be("openai");
        api.CallsTo("evil-proxy").Should().Be(0);
    }

    [Test]
    public async Task SpentPerCallBudget_SkipsTheRemainingProviders()
    {
        // The first provider burns tokens and fails; that spend exceeds the caller's
        // per-call cap, so the next provider must be skipped, not called.
        var api = new FakeLlmApi()
            .Script("anthropic", Fail(400, promptTokens: 1_000_000))
            .Script("openai", Ok("must not be reached"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"], budgetCapUsd: 0.01m);

        output["success"].Should().Be(false);
        api.CallsTo("openai").Should().Be(0);
        var workflowOutput = JsonSerializer.Deserialize<LlmCallWorkflowOutput>((string)output["workflowOutput"])!;
        workflowOutput.Diagnostics.Should().Contain(d => d.ProviderName == "openai" && d.BudgetExhausted);
    }

    [Test]
    public async Task NoBudgetCap_MeansUnlimited()
    {
        var api = new FakeLlmApi()
            .Script("anthropic", Fail(400, promptTokens: 1_000_000))
            .Script("openai", Ok("ok"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"], budgetCapUsd: 0m);

        output["success"].Should().Be(true);
        output["providerUsed"].Should().Be("openai");
    }

    [Test]
    public async Task AReviewer_TriesAnotherProvider_BeforeTheAuthors()
    {
        // Desktop #503: "a review never goes back to the provider that produced the work".
        var api = new FakeLlmApi().Script("anthropic", Ok("from the author's provider")).Script("openai", Ok("reviewed"));

        var output = await RunAsync(api, chain: ["anthropic", "openai"], avoidProvider: "anthropic");

        output["providerUsed"].Should().Be("openai");
        api.CallsTo("anthropic").Should().Be(0);
        var recorded = api.Event(ReviewerProviderEvents.Recorded)!["data"]!;
        recorded["authorProvider"]!.GetValue<string>().Should().Be("anthropic");
        recorded["reviewerProvider"]!.GetValue<string>().Should().Be("openai");
        recorded["independent"]!.GetValue<bool>().Should().BeTrue();
    }

    [Test]
    public async Task AReviewer_FallsBackToTheAuthorsProvider_WhenNoOtherOneWorks()
    {
        var api = new FakeLlmApi().Script("anthropic", Ok("reviewed")).Script("openai", Fail(400));

        var output = await RunAsync(api, chain: ["anthropic", "openai"], avoidProvider: "anthropic");

        output["success"].Should().Be(true);
        output["providerUsed"].Should().Be("anthropic", "a review on the same provider beats no review");
        api.CallsTo("openai").Should().Be(1);
        api.Event(ReviewerProviderEvents.Recorded)!["data"]!["sameProviderFallback"]!.GetValue<bool>().Should().BeTrue();
    }

    [Test]
    public async Task AReviewer_PicksAnotherProviderTheTenantSetUp_WhenTheRolesChainHasOnlyTheAuthors()
    {
        // Desktop #503: the reviewer picks from the tenant's set-up providers, not only the role's chain.
        var api = new FakeLlmApi().Script("anthropic", Ok("from the author's provider")).Script("openai", Ok("reviewed"));
        api.Usable = ["anthropic", "openai"];

        var output = await RunAsync(api, chain: ["anthropic"], avoidProvider: "anthropic", tenantId: Tenant);

        output["providerUsed"].Should().Be("openai");
        api.CallsTo("anthropic").Should().Be(0);
        api.UsableTenant.Should().Be(Tenant, "the list is read for the acting tenant");
        api.Event(ReviewerProviderEvents.Recorded)!["data"]!["independent"]!.GetValue<bool>().Should().BeTrue();
    }

    [Test]
    public async Task AReviewer_KeepsTheRolesChain_WhenTheTenantsProvidersCannotBeRead()
    {
        var api = new FakeLlmApi().Script("anthropic", Ok("reviewed"));
        api.Usable = null; // the API answers 500

        var output = await RunAsync(api, chain: ["anthropic"], avoidProvider: "anthropic", tenantId: Tenant);

        output["providerUsed"].Should().Be("anthropic");
    }

    [Test]
    public async Task AReviewer_KeepsTheRolesChain_WhenTheListComesBackAsAPageNotJson()
    {
        // A gateway that answers an unknown route with an HTML page must not fail the review.
        var api = new FakeLlmApi().Script("anthropic", Ok("reviewed"));
        api.UsableHtml = true;

        var output = await RunAsync(api, chain: ["anthropic"], avoidProvider: "anthropic", tenantId: Tenant);

        output["success"].Should().Be(true);
        output["providerUsed"].Should().Be("anthropic");
    }

    [Test]
    public async Task ACallThatIsNotAReview_NeverAsksForTheTenantsProviders()
    {
        var api = new FakeLlmApi().Script("anthropic", Ok("hi"));
        api.Usable = ["openai"];

        await RunAsync(api, chain: ["anthropic"], tenantId: Tenant);

        api.UsableTenant.Should().BeNull();
    }

    private const string Tenant = "5a7c1e92-3d4b-4f60-8e21-9b0c7d6a5f43";

    // ── A caller's enableTools = false is binding ───────────────────────────
    // The document lifecycle calls every producer with enableTools = false. llm-call used to
    // replace that with the rendered prompt's own setting, so a template, or a tenant's prompt
    // override, with enableTools: true ran the producer with tools on. Tools now run only when
    // both the caller and the prompt allow them; a caller that says nothing keeps the prompt's
    // setting.

    [Test]
    public async Task ACallerThatSaysNoTools_GetsNone_EvenWhenThePromptTurnsThemOn()
    {
        var api = new FakeLlmApi { Ranked = ["anthropic"], RenderEnableTools = true }.Script("anthropic", Ok("drafted"));

        var output = await RunTypedAsync(api, enableTools: false);

        output["success"].Should().Be(true);
        api.EnableToolLoopSent.Should().Equal(new[] { false },
            "the caller said no tools, and a prompt cannot overrule that");
    }

    [Test]
    public async Task ACallerThatSaysNoTools_GetsNone_EvenWhenTheTenantsOverrideTurnsThemOn()
    {
        // The system prompt has tools off; this tenant's override turns them on. The render API
        // answers with the tenant's override when the request names the tenant.
        var api = new FakeLlmApi { Ranked = ["anthropic"], RenderEnableTools = false, TenantOverrideEnableTools = true }
            .Script("anthropic", Ok("drafted"));

        await RunTypedAsync(api, enableTools: false);

        api.RenderTenant.Should().Be(Tenant, "the prompt was resolved for the tenant, so its override applied");
        api.EnableToolLoopSent.Should().Equal(new[] { false });
    }

    [Test]
    public async Task ACallerThatSaysNothing_KeepsThePromptsSetting()
    {
        var api = new FakeLlmApi { Ranked = ["anthropic"], RenderEnableTools = true }.Script("anthropic", Ok("done"));

        await RunTypedAsync(api, enableTools: null);

        api.EnableToolLoopSent.Should().Equal(new[] { true }, "callers that pass nothing are unchanged");
    }

    [Test]
    public async Task ACallerThatAsksForTools_CannotTurnThemOn_WhenThePromptHasThemOff()
    {
        var api = new FakeLlmApi { Ranked = ["anthropic"], RenderEnableTools = false }.Script("anthropic", Ok("done"));

        await RunTypedAsync(api, enableTools: true);

        api.EnableToolLoopSent.Should().Equal(new[] { false });
    }

    [Test]
    public async Task EveryModelCall_NamesTheSystemPromptItsPromptWasRenderedWith()
    {
        // The prompt store may be refreshed between the render and the calls, retries included.
        var api = new FakeLlmApi { Ranked = ["anthropic"], RenderEnableTools = false, RenderSystemPromptSha256 = "abc" }
            .Script("anthropic", Fail(503), Ok("done"));

        await RunTypedAsync(api, enableTools: null);

        api.SystemPromptSha256Sent.Should().Equal("abc", "abc");
    }

    // Review of #742: the legacy InputJson path set the loop flag but not the caller's value,
    // so a prompt with tools on overruled an InputJson that said enableToolLoop: false.
    [TestCase(false, false)]
    [TestCase(true, true)]
    public async Task ALegacyInputJson_ToolSetting_IsTheCallersValue(bool legacyEnableToolLoop, bool expected)
    {
        var api = new FakeLlmApi { Ranked = ["anthropic"], RenderEnableTools = true }.Script("anthropic", Ok("done"));
        var input = Inputs(JsonSerializer.Serialize(new LlmCallWorkflowInput
        {
            Role = "developer",
            CorrelationId = "test-correlation",
            EnableToolLoop = legacyEnableToolLoop,
        }), avoidProvider: null, tenantId: Tenant);

        await RunWithInputsAsync(api, input);

        api.EnableToolLoopSent.Should().Equal(new[] { expected },
            "an InputJson's enableToolLoop is the caller's say, and the prompt cannot overrule a no");
    }

    // A call must name a stored prompt: text the caller wrote never reaches a model.
    [TestCase("taskPrompt")]
    [TestCase("prompt")]
    [TestCase("content")]
    [TestCase("InputJson")]
    public async Task ACallThatNamesNoStoredPrompt_IsRefused_AndNoModelRuns(string key)
    {
        var api = new FakeLlmApi { Ranked = ["anthropic"] }.Script("anthropic", Ok("done"));

        var act = () => RunWithInputsAsync(api, new Dictionary<string, object>
        {
            ["role"] = "developer",
            [key] = key == "InputJson" ? "{\"UserPrompt\":\"say hi\"}" : "say hi",
        });

        await act.Should().ThrowAsync<Exception>();
        api.CallsTo("anthropic").Should().Be(0);
    }

    private static async Task<IDictionary<string, object>> RunTypedAsync(FakeLlmApi api, bool? enableTools)
    {
        // The shape the document lifecycle dispatches: agentRole + action + variables (+ enableTools).
        var input = new Dictionary<string, object>
        {
            ["agentRole"] = "developer",
            ["action"] = "implement-feature",
            ["tenantId"] = Tenant,
            ["variables"] = new Dictionary<string, object> { ["workItemJson"] = "{}" },
        };
        if (enableTools is bool e) input["enableTools"] = e;
        return await RunWithInputsAsync(api, input);
    }

    // ── Harness ─────────────────────────────────────────────────────────────

    [Test]
    public async Task Without_a_caller_chain_the_API_ranked_order_is_used()
    {
        var api = new FakeLlmApi { Ranked = ["openai", "anthropic"] }
            .Script("openai", Ok("ranked")).Script("anthropic", Ok("wrong"));

        var output = await RunAsync(api, chain: [], tenantId: Guid.NewGuid().ToString());

        output["providerUsed"].Should().Be("openai");
        api.CallsTo("anthropic").Should().Be(0);
        api.Event("PROVIDER.SELECTION.RANKED").Should().NotBeNull();
    }

    [Test]
    public async Task An_API_chain_the_allowlist_rejects_falls_back_instead_of_faulting()
    {
        var api = new FakeLlmApi { Ranked = ["claude-code"] }.Script("anthropic", Ok("fallback"));

        var output = await RunAsync(api, chain: [], tenantId: Guid.NewGuid().ToString());

        output["success"].Should().Be(true);
        output["providerUsed"].Should().Be("anthropic");
    }

    [Test]
    public async Task A_caller_chain_skips_the_API_ranking()
    {
        var api = new FakeLlmApi { Ranked = ["openai"] }.Script("anthropic", Ok("caller"));

        var output = await RunAsync(api, chain: ["anthropic"], tenantId: Guid.NewGuid().ToString());

        output["providerUsed"].Should().Be("anthropic");
        api.RankedAsks.Should().Be(0);
    }

    private static Dictionary<string, object> Inputs(string inputJson, string? avoidProvider, string? tenantId)
    {
        var input = new Dictionary<string, object> { ["agentRole"] = "developer", ["action"] = "implement-feature", ["InputJson"] = inputJson };
        if (avoidProvider is not null) input["avoidProvider"] = avoidProvider;
        if (tenantId is not null) input["tenantId"] = tenantId;
        return input;
    }

    private static object Ok(string text) => new
    {
        success = true,
        text,
        httpStatusCode = 200,
        usage = new { promptTokens = 10, completionTokens = 5, totalTokens = 15 },
        modelReported = "test-model",
    };

    private static object Fail(int status, int promptTokens = 0, string failureCode = "UPSTREAM", string? reason = null,
        bool noFailover = false, string[]? changedTools = null, string? handover = null) => new
    {
        success = false,
        httpStatusCode = status,
        usage = new { promptTokens, completionTokens = 0, totalTokens = promptTokens },
        failureCode,
        failureReason = reason ?? $"upstream said {status}",
        noFailover,
        changedTools = changedTools ?? Array.Empty<string>(),
        handover,
    };

    private static object Raw(HttpStatusCode status) => status;

    private static async Task<IDictionary<string, object>> RunAsync(FakeLlmApi api, string[] chain, decimal budgetCapUsd = 0m, string? avoidProvider = null, string? tenantId = null)
    {
        return await RunWithInputsAsync(api, Inputs(JsonSerializer.Serialize(new LlmCallWorkflowInput
        {
            Role = "developer",
            ProviderChain = chain.ToList(),
            CorrelationId = "test-correlation",
            BudgetCapUsd = budgetCapUsd,
        }), avoidProvider, tenantId));
    }

    private static async Task<IDictionary<string, object>> RunWithInputsAsync(FakeLlmApi api, IDictionary<string, object> input)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tamma:ApiUrl"] = "http://tamma.test",
            ["Engine:CallbackUrl"] = "http://tamma.test",
        }).Build();

        var store = new Mock<IWorkflowInstanceStore>();
        store.Setup(s => s.CountAsync(It.IsAny<WorkflowInstanceFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0L);
        store.Setup(s => s.FindManyAsync(It.IsAny<WorkflowInstanceFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<WorkflowInstance>());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(store.Object);
        services.AddSingleton(new ProviderAllowlist());
        services.AddSingleton<IHttpClientFactory>(new FakeHttpClientFactory(api));
        services.AddSingleton(sp => new TammaApiClient(
            new HttpClient(api), sp.GetRequiredService<ILogger<TammaApiClient>>(), config));
        services.AddElsa(elsa => elsa
            .AddActivitiesFrom<CallLlmInlineActivity>()
            .AddWorkflow<LlmCallWorkflow>()
            .UseWorkflows(w => w.UseTammaEventPersistence()));

        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IWorkflowRunner>();

        var run = await runner.RunAsync(
            new LlmCallWorkflow(),
            new RunWorkflowOptions
            {
                Input = input,
            },
            CancellationToken.None);

        run.WorkflowState.Status.Should().Be(WorkflowStatus.Finished,
            $"llm-call must always finish (incidents: {string.Join("; ", run.WorkflowState.Incidents.Select(i => i.Exception?.Message))})");
        run.WorkflowState.SubStatus.Should().Be(WorkflowSubStatus.Finished,
            $"llm-call must not fault (incidents: {string.Join("; ", run.WorkflowState.Incidents.Select(i => i.ActivityId + ": " + i.Exception?.Message))})");
        return run.WorkflowState.Output;
    }

    /// <summary>
    /// Fake Tamma API. <c>POST /api/v1/llm/call</c> answers from a per-provider queue
    /// (the last scripted answer repeats); any other route returns 404.
    /// </summary>
    private sealed class FakeLlmApi : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, Queue<object>> _scripts = new();
        private readonly ConcurrentDictionary<string, int> _calls = new();

        public FakeLlmApi Script(string provider, params object[] answers)
        {
            _scripts[provider] = new Queue<object>(answers);
            return this;
        }

        public int CallsTo(string provider) => _calls.GetValueOrDefault(provider);

        /// <summary>The prompt each provider was last sent.</summary>
        public ConcurrentDictionary<string, string> Prompts { get; } = new();

        /// <summary>The engine events the workflow saved.</summary>
        public List<JsonNode> Events { get; } = new();

        public JsonNode? Event(string type) { lock (Events) return Events.LastOrDefault(e => e["eventType"]?.GetValue<string>() == type); }

        /// <summary>The tenant's usable providers the API answers with; null answers 500.</summary>
        public string[]? Usable { get; set; } = [];

        /// <summary>Answer the usable-providers read with a 200 HTML page.</summary>
        public bool UsableHtml { get; set; }

        /// <summary>The tenant the usable providers were asked for; null when never asked.</summary>
        public string? UsableTenant { get; private set; }

        /// <summary>The ranked chain the API answers with; null answers 404.</summary>
        public string[]? Ranked { get; set; }

        /// <summary>How many times the ranked chain was asked for.</summary>
        public int RankedAsks { get; private set; }

        /// <summary>The rendered prompt's enableTools; null answers the render with 404.</summary>
        public bool? RenderEnableTools { get; set; }

        /// <summary>A tenant override's enableTools, answered when the render names a tenant.</summary>
        public bool? TenantOverrideEnableTools { get; set; }

        /// <summary>The tenant the prompt was rendered for; null when never rendered.</summary>
        public string? RenderTenant { get; private set; }

        /// <summary>The system prompt's hash the render answers with.</summary>
        public string? RenderSystemPromptSha256 { get; set; }

        /// <summary>The system prompt's hash each model call was sent with, in order.</summary>
        public List<string?> SystemPromptSha256Sent { get; } = new();

        /// <summary>The enableToolLoop each model call was sent with, in order.</summary>
        public List<bool> EnableToolLoopSent { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/api/engine/llm/provider-chain")
            {
                RankedAsks++;
                return Ranked is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(new { role = "developer", action = "default", source = "ranked", requiredTier = "balanced", providers = Ranked, entries = Array.Empty<object>() });
            }
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/api/engine/llm/usable-providers")
            {
                UsableTenant = request.Headers.TryGetValues("X-Tenant-Id", out var t) ? t.FirstOrDefault() : "";
                if (UsableHtml)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>not here</html>", Encoding.UTF8, "text/html") };
                return Usable is null ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Json(new { providers = Usable });
            }
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/conventions/resolve")
                return Json(new { body = "", source = "system", version = 1 });
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath is { } renderPath
                && renderPath.StartsWith("/api/prompts/", StringComparison.Ordinal) && renderPath.EndsWith("/render", StringComparison.Ordinal))
            {
                RenderTenant = request.Headers.TryGetValues("X-Tenant-Id", out var rt) ? rt.FirstOrDefault() : null;
                var tools = !string.IsNullOrEmpty(RenderTenant) && TenantOverrideEnableTools is bool o ? o : RenderEnableTools;
                return tools is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(new { renderedTemplate = "write it", renderedSystemPrompt = "", enableTools = tools.Value, maxTokens = 4096, systemPromptSha256 = RenderSystemPromptSha256 });
            }
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/engine/events")
            {
                var events = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["events"]!.AsArray();
                lock (Events) Events.AddRange(events.Select(e => e!.DeepClone()));
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true}") };
            }
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath != "/api/v1/llm/call")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var provider = body["provider"]?.GetValue<string>() ?? "";
            _calls.AddOrUpdate(provider, 1, (_, n) => n + 1);
            Prompts[provider] = body["prompt"]?.GetValue<string>() ?? "";
            lock (SystemPromptSha256Sent) SystemPromptSha256Sent.Add(body["systemPromptSha256"]?.GetValue<string>());
            lock (EnableToolLoopSent) EnableToolLoopSent.Add(body["enableToolLoop"]?.GetValue<bool>() ?? false);

            if (!_scripts.TryGetValue(provider, out var queue) || queue.Count == 0)
                return Json(Fail(400));

            var answer = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            return answer is HttpStatusCode raw ? new HttpResponseMessage(raw) : Json(answer);
        }

        private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://tamma.test"),
        };
    }
}
