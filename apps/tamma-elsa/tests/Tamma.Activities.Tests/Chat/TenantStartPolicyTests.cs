using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Activities.Tests.Chat;

/// <summary>
/// The tenant start endpoint (<c>POST /api/workflows/definitions/{id}/start</c>): a tenant member
/// starts a run but never sets its policy. Acceptance rules, approvals, the loop's configuration and
/// labels, the bot assignee, retry counts and the like are refused by name, recorded, and nothing
/// starts. Owners and admins set policy through the policy and config endpoints. The rules a run
/// uses are the tenant's own, resolved on the server for the run's document type.
/// </summary>
[TestFixture]
public sealed class TenantStartPolicyTests
{
    private static readonly Guid CallerTenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid CallerUser = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private const string Repo = "acme/app";

    private Mock<IElsaWorkflowService> _elsa = null!;
    private Mock<IWorkflowInitiationAuthorizer> _authorizer = null!;
    private Mock<IInstallationRepository> _installations = null!;
    private Mock<IAcceptanceRulesResolver> _rules = null!;
    private Mock<IEventRepository> _events = null!;
    private List<DomainEvent> _appended = null!;
    private Dictionary<string, object>? _startedInput;

    [SetUp]
    public void SetUp()
    {
        _startedInput = null;
        _appended = new List<DomainEvent>();
        _elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        _elsa.Setup(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()))
            .Callback<string, Dictionary<string, object>>((_, i) => _startedInput = i)
            .ReturnsAsync("instance-1");
        _installations = new Mock<IInstallationRepository>();
        _installations.Setup(r => r.GetByRepoFullNameAsync(It.IsAny<string>())).ReturnsAsync((GitHubInstallation?)null);
        _authorizer = new Mock<IWorkflowInitiationAuthorizer>(MockBehavior.Strict);
        _authorizer.Setup(a => a.AuthorizeAsync(CallerUser, CallerTenant, Repo, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkflowInitiationDecision.Allow());
        _rules = new Mock<IAcceptanceRulesResolver>(MockBehavior.Strict);
        _events = new Mock<IEventRepository>(MockBehavior.Strict);
        _events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(e => _appended.Add(e))
            .ReturnsAsync((DomainEvent e) => e);
    }

    private static TenantWorkflowStartRequest Body(Dictionary<string, object?> input) =>
        new(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(input)));

    private Task<IResult> Start(string definitionId, Dictionary<string, object?> input)
    {
        var tenant = new TenantContext();
        tenant.SetTenantId(CallerTenant);
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, CallerUser.ToString()) }, "Test"));
        return TenantWorkflowStartEndpoints.Start(definitionId, Body(input), tenant, user,
            _authorizer.Object, _elsa.Object, _installations.Object, _rules.Object, _events.Object, CancellationToken.None);
    }

    private static int StatusOf(IResult result) => ((IStatusCodeHttpResult)result).StatusCode ?? 0;

    private static async Task<JsonElement> BodyOf(IResult result)
    {
        var context = new DefaultHttpContext { RequestServices = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddLogging().BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (await JsonDocument.ParseAsync(context.Response.Body)).RootElement.Clone();
    }

    private void NothingStarted() =>
        _elsa.Verify(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()), Times.Never);

    private static ResolvedAcceptanceRules Resolved(DocumentTypeKey type, AcceptanceRulesSource source, int? maxRounds = null)
    {
        var rules = AcceptanceDefaults.For(type);
        if (maxRounds is int n) rules = rules with { MaxRevisionRounds = n };
        return new(rules, source, 3, type.ToWire(), DateTimeOffset.UtcNow);
    }

    // ── policy inputs are refused, named and recorded ──────────────────────

    [TestCase("research", "acceptanceRulesJson")]
    [TestCase("research", "AcceptanceRulesJSON")]
    [TestCase("plan-generation", "panelRulesJson")]
    [TestCase("single-issue-cycle", "requireProdApproval")]
    [TestCase("single-issue-cycle", "requireStagingApproval")]
    [TestCase("single-issue-cycle", "botAssignee")]
    [TestCase("adl-orchestrator", "configJson")]
    [TestCase("adl-orchestrator", "issueLabels")]
    [TestCase("adl-orchestrator", "botAssignee")]
    [TestCase("mentorship", "maxBasicRetries")]
    [TestCase("mentorship", "maxDebugRetries")]
    [TestCase("incident-response", "decisionExpiryMinutes")]
    [TestCase("research", "sessionId")]
    [TestCase("research", "reviewWorkflowDefinitionId")]
    [TestCase("research", "autonomyLevel")]
    [TestCase("research", "provider")]
    [TestCase("research", "enableTools")]
    [TestCase("emergency-rollback", "correlationId")]
    [TestCase("research", "contextIds")]
    // Not listed by name, refused by shape: a new policy input is refused before anyone lists it.
    [TestCase("research", "securityRulesJson")]
    [TestCase("single-issue-cycle", "requireQaApproval")]
    public async Task A_policy_input_is_refused_by_name_recorded_and_nothing_starts(string definitionId, string key)
    {
        var result = await Start(definitionId, new() { ["repository"] = Repo, ["issueNumber"] = 4, [key] = "x" });

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        var body = await BodyOf(result);
        body.GetProperty("error").GetString().Should().Be("policy_input_not_allowed");
        body.GetProperty("rejectedInputKeys").EnumerateArray().Select(e => e.GetString()).Should().Equal(key);
        body.GetProperty("message").GetString().Should().Contain(key).And.Contain("policy");
        NothingStarted();
        // Refused only after the caller was found allowed to start runs on the repository.
        _authorizer.Verify(a => a.AuthorizeAsync(CallerUser, CallerTenant, Repo, definitionId, It.IsAny<CancellationToken>()), Times.Once);

        var refused = _appended.Should().ContainSingle(e => e.Type == TenantWorkflowStartEndpoints.StartRefusedEvent).Subject;
        refused.TenantId.Should().Be(CallerTenant);
        var data = JsonDocument.Parse(refused.Data).RootElement;
        data.GetProperty("definitionId").GetString().Should().Be(definitionId);
        data.GetProperty("rejectedInputKeys").EnumerateArray().Select(e => e.GetString()).Should().Equal(key);
        JsonDocument.Parse(refused.Tags).RootElement.GetProperty("userId").GetString().Should().Be(CallerUser.ToString("D"));
    }

    [Test]
    public async Task Every_policy_input_is_named_at_once()
    {
        var result = await Start("adl-orchestrator", new()
        {
            ["repository"] = Repo, ["configJson"] = "{}", ["issueLabels"] = "bug", ["botAssignee"] = "bot", ["baseBranch"] = "main",
        });

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        (await BodyOf(result)).GetProperty("rejectedInputKeys").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("configJson", "issueLabels", "botAssignee");
        NothingStarted();
    }

    // Every input a tenant-startable workflow legitimately reads (other than policy) still starts.
    [TestCase("single-issue-cycle", "issueNumber", "baseBranch", "workItemJson")]
    [TestCase("adl-orchestrator", "baseBranch")]
    [TestCase("triage-item-cycle", "itemJson")]
    [TestCase("issue-decomposition", "issueId", "issueNumber", "issueTitle", "workItemJson", "findings", "skipContextGathering")]
    [TestCase("plan-generation", "issueId", "issueNumber", "workItemJson", "poSummary", "reviewNotes", "revisionNumber")]
    [TestCase("research", "issueId", "issueNumber", "topic", "workItemJson")]
    [TestCase("design-proposal", "issueId", "issueNumber", "requirement", "constraints", "conventions")]
    [TestCase("adr-authoring", "issueId", "issueNumber", "workItemJson", "decisionContext", "audience")]
    [TestCase("backlog-prioritization", "backlogScope", "itemsJson", "repoContext")]
    [TestCase("mentorship", "juniorId", "storyId")]
    [TestCase("emergency-rollback", "reason", "targetRef", "badRef")]
    [TestCase("incident-response", "issueId", "issueNumber", "incidentId", "alertId", "badRef")]
    public async Task Ordinary_inputs_still_start(string definitionId, params string[] keys)
    {
        _rules.Setup(r => r.ResolveForTenantAsync(CallerTenant, It.IsAny<DocumentTypeKey>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, DocumentTypeKey t, CancellationToken _) => Resolved(t, AcceptanceRulesSource.SystemDefault));
        var input = new Dictionary<string, object?> { ["repository"] = Repo };
        foreach (var key in keys)
            input[key] = key is "badRef" or "targetRef" ? "v1.2.3" : key == "issueNumber" ? 5 : "x";

        var result = await Start(definitionId, input);

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted, string.Join(",", keys));
        _appended.Should().BeEmpty();
    }

    // ── the tenant's own rules, resolved on the server ─────────────────────

    [TestCase("issue-decomposition", DocumentTypeKey.Decomposition)]
    [TestCase("plan-generation", DocumentTypeKey.Plan)]
    [TestCase("research", DocumentTypeKey.Findings)]
    [TestCase("design-proposal", DocumentTypeKey.Design)]
    [TestCase("adr-authoring", DocumentTypeKey.Prose)]
    [TestCase("backlog-prioritization", DocumentTypeKey.BacklogOrdering)]
    public async Task A_tenant_override_is_passed_to_the_run(string definitionId, DocumentTypeKey type)
    {
        var resolved = Resolved(type, AcceptanceRulesSource.TypeOverride, maxRounds: 4);
        _rules.Setup(r => r.ResolveForTenantAsync(CallerTenant, type, It.IsAny<CancellationToken>())).ReturnsAsync(resolved);

        var result = await Start(definitionId, new() { ["repository"] = Repo });

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        _startedInput!["acceptanceRulesJson"].Should().Be(AcceptanceRulesJson.Serialize(resolved.Rules));
        AcceptanceRulesJson.Deserialize((string)_startedInput["acceptanceRulesJson"]).MaxRevisionRounds.Should().Be(4);
    }

    [Test]
    public async Task A_tenant_base_rule_is_passed_too()
    {
        var resolved = Resolved(DocumentTypeKey.Findings, AcceptanceRulesSource.PrincipalDefault, maxRounds: 2);
        _rules.Setup(r => r.ResolveForTenantAsync(CallerTenant, DocumentTypeKey.Findings, It.IsAny<CancellationToken>())).ReturnsAsync(resolved);

        await Start("research", new() { ["repository"] = Repo });

        _startedInput!["acceptanceRulesJson"].Should().Be(AcceptanceRulesJson.Serialize(resolved.Rules));
    }

    [Test]
    public async Task With_no_tenant_rules_the_run_keeps_its_own_default()
    {
        // A tenant with no override row: the workflow's own default applies, as for any other start.
        _rules.Setup(r => r.ResolveForTenantAsync(CallerTenant, DocumentTypeKey.Plan, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Resolved(DocumentTypeKey.Plan, AcceptanceRulesSource.SystemDefault));

        var result = await Start("plan-generation", new() { ["repository"] = Repo });

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        _startedInput.Should().NotContainKey("acceptanceRulesJson");
    }

    [Test]
    public async Task When_the_rules_cannot_be_read_nothing_starts()
    {
        _rules.Setup(r => r.ResolveForTenantAsync(CallerTenant, DocumentTypeKey.Design, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var result = await Start("design-proposal", new() { ["repository"] = Repo });

        StatusOf(result).Should().Be(StatusCodes.Status503ServiceUnavailable,
            "a run must never fall back to the shipped rules when the tenant's can't be read");
        (await BodyOf(result)).GetProperty("error").GetString().Should().Be("acceptance_rules_unavailable");
        NothingStarted();
    }

    [TestCase("single-issue-cycle")]
    [TestCase("issue-triage")]
    [TestCase("adl-orchestrator")]
    [TestCase("emergency-rollback")]
    public async Task Workflows_that_read_no_rules_do_not_look_them_up(string definitionId)
    {
        var result = await Start(definitionId, new() { ["repository"] = Repo, ["issueNumber"] = 3 });

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        _rules.VerifyNoOtherCalls();
        _startedInput.Should().NotContainKey("acceptanceRulesJson");
    }

    [Test]
    public async Task A_caller_without_repository_access_gets_no_refusal_record()
    {
        _authorizer.Setup(a => a.AuthorizeAsync(CallerUser, CallerTenant, "other/repo", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkflowInitiationDecision.Deny("no access"));

        var result = await Start("research", new() { ["repository"] = "other/repo", ["acceptanceRulesJson"] = "{}" });

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        (await BodyOf(result)).GetProperty("error").GetString().Should().Be("repository_not_authorized");
        _appended.Should().BeEmpty("a caller who may not use the repository writes nothing under its name");
        NothingStarted();
    }

    [Test]
    public async Task A_refusal_that_cannot_be_recorded_is_still_refused()
    {
        _events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>())).ThrowsAsync(new InvalidOperationException("store down"));

        var result = await Start("research", new() { ["repository"] = Repo, ["acceptanceRulesJson"] = "{}" });

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        (await BodyOf(result)).GetProperty("error").GetString().Should().Be("policy_input_not_allowed");
        NothingStarted();
    }

    [Test]
    public void Every_rules_reading_workflow_has_a_document_type_and_is_tenant_startable()
    {
        TenantStartPolicy.RulesDocumentType.Keys.Should().BeEquivalentTo(
            "issue-decomposition", "plan-generation", "research", "design-proposal", "adr-authoring", "backlog-prioritization");
        TenantStartPolicy.RulesDocumentType.Keys.Should().BeSubsetOf(TenantStartableWorkflows.Allowed);
    }
}
