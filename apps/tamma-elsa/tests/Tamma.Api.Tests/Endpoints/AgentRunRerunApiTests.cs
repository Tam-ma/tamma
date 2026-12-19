using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services;
using Tamma.Api.Services.Providers;
using Tamma.Core.Documents.Channels;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Endpoints;

/// <summary>
/// <c>POST /api/adl/agent-run/rerun</c>: a person re-runs an agent run held after a
/// <c>model_unavailable</c> stop. The caller's own tenant goes to the engine (folded into the
/// bookmark name, so another tenant's held run is a 404), the person who asked is derived
/// from the caller, and junk is a 400 before anything is forwarded. The route group applies
/// <c>WorkflowsManage</c> (tenant owner/admin), as for the other ADL resume routes.
/// </summary>
[TestFixture]
public class AgentRunRerunApiTests
{
    private Mock<IElsaWorkflowService> _elsa = null!;

    [SetUp]
    public void SetUp() => _elsa = new Mock<IElsaWorkflowService>();

    private static ITenantContext TenantContext(Guid? tenantId)
    {
        var ctx = new Mock<ITenantContext>();
        ctx.SetupGet(c => c.TenantId).Returns(tenantId);
        return ctx.Object;
    }

    private static ClaimsPrincipal Principal(string email)
        => new(new ClaimsIdentity(new[] { new Claim(JwtRegisteredClaimNames.Email, email) }, "test"));

    private static int? StatusOf(IResult result) => (result as IStatusCodeHttpResult)?.StatusCode;

    private static AdlEndpoints.AgentRunRerunRequest Request(string repo = "acme/widgets", string branch = "tamma/issue-7", string session = "adl-7-task-0",
        string? answer = null, string? note = null)
        => new(repo, branch, session, answer, note);

    [Test]
    public async Task A_held_run_is_forwarded_with_the_callers_tenant_and_the_person_who_asked()
    {
        var tenant = Guid.NewGuid();
        _elsa.Setup(s => s.RerunAgentRunAsync(tenant.ToString(), "acme/widgets", "tamma/issue-7", "adl-7-task-0", "alice@example.com", null, null))
            .ReturnsAsync(new MergeApprovalResumeResult(Resumed: true, GateNotFound: false, WorkflowInstanceId: "wf-1"));

        var result = await AdlEndpoints.RerunAgentRun(
            Request(), _elsa.Object, TenantContext(tenant), Principal("alice@example.com"), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        _elsa.Verify(s => s.RerunAgentRunAsync(tenant.ToString(), "acme/widgets", "tamma/issue-7", "adl-7-task-0", "alice@example.com", null, null), Times.Once);
    }

    [TestCase("skip", "skip")]
    [TestCase("Alternative", "alternative")]
    [TestCase("stop", "stop")]
    [TestCase("Reply", "reply")]
    public async Task The_answer_about_a_missing_program_is_forwarded(string answer, string forwarded)
    {
        var tenant = Guid.NewGuid();
        _elsa.Setup(s => s.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new MergeApprovalResumeResult(Resumed: true, GateNotFound: false, WorkflowInstanceId: "wf-1"));

        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: answer, note: "Use miniflare."), _elsa.Object, TenantContext(tenant), Principal("alice@example.com"), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        _elsa.Verify(s => s.RerunAgentRunAsync(tenant.ToString(), "acme/widgets", "tamma/issue-7", "adl-7-task-0", "alice@example.com", forwarded, "Use miniflare."), Times.Once);
    }

    [TestCase(null)]
    [TestCase("   ")]
    [TestCase("\u0007\u0000\t")]
    public async Task A_reply_to_the_agents_question_with_no_words_is_400(string? note)
    {
        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: "reply", note: note), _elsa.Object, TenantContext(Guid.NewGuid()), Principal("a@b.c"), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        _elsa.VerifyNoOtherCalls();
    }

    [Test]
    public async Task An_unknown_answer_is_400_and_nothing_is_forwarded()
    {
        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: "maybe"), _elsa.Object, TenantContext(Guid.NewGuid()), Principal("a@b.c"), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        _elsa.VerifyNoOtherCalls();
    }

    [Test]
    public async Task A_note_over_the_limit_is_400_and_nothing_is_forwarded()
    {
        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: "alternative", note: new string('x', 4001)), _elsa.Object, TenantContext(Guid.NewGuid()), Principal("a@b.c"), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        _elsa.VerifyNoOtherCalls();
    }

    [Test]
    public async Task A_run_that_is_not_held_in_the_callers_tenant_is_404()
    {
        var tenant = Guid.NewGuid();
        _elsa.Setup(s => s.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new MergeApprovalResumeResult(Resumed: false, GateNotFound: true, WorkflowInstanceId: null));

        var result = await AdlEndpoints.RerunAgentRun(
            Request(), _elsa.Object, TenantContext(tenant), Principal("mallory@example.com"), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status404NotFound);
    }

    [TestCase("", "tamma/issue-7", "adl-7-task-0")]
    [TestCase("acme/widgets", " ", "adl-7-task-0")]
    [TestCase("acme/widgets", "tamma/issue-7", "")]
    public async Task A_missing_field_is_400_and_nothing_is_forwarded(string repo, string branch, string session)
    {
        var result = await AdlEndpoints.RerunAgentRun(
            Request(repo, branch, session), _elsa.Object, TenantContext(Guid.NewGuid()), Principal("a@b.c"), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        _elsa.VerifyNoOtherCalls();
    }

    [Test]
    public async Task An_engine_failure_is_502()
    {
        _elsa.Setup(s => s.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ThrowsAsync(new HttpRequestException("engine down"));

        var result = await AdlEndpoints.RerunAgentRun(
            Request(), _elsa.Object, TenantContext(Guid.NewGuid()), Principal("a@b.c"), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status502BadGateway);
    }


    // ── tamma-desktop #897: the person's re-run is the SaaS's Continue, and lifts the hold ──

    private const string PastDue = "PROVIDER_ERROR: Claude Code can't use your Claude subscription, usually because a payment is past due · Pay or renew at https://claude.ai/settings/billing";

    /// <summary>A reporter on an in-memory event stream, with the given provider's account refused.</summary>
    private static async Task<ProviderProblemReporter> ReporterWithRefusal(Guid tenant, string provider)
    {
        var stream = new List<DomainEvent>();
        var events = new Mock<IEventRepository>();
        long seq = 0;
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .ReturnsAsync((DomainEvent e) => { e.SequenceNumber = ++seq; e.CreatedAt = DateTime.UtcNow; stream.Add(e); return e; });
        events.Setup(e => e.ListByTenantAsync(tenant, ProviderProblemEventTypes.Prefix, It.IsAny<int>(), 0))
            .ReturnsAsync((Guid _, string? prefix, int limit, int _) =>
            {
                var hits = stream.Where(e => e.Type.StartsWith(prefix!, StringComparison.Ordinal))
                    .OrderByDescending(e => e.SequenceNumber).Take(limit).ToList();
                return ((IReadOnlyList<DomainEvent>)hits, hits.Count);
            });
        var reporter = new ProviderProblemReporter(events.Object, Mock.Of<IProviderProblemPublisher>(), NullLogger<ProviderProblemReporter>.Instance);
        await reporter.ReportFailureAsync(tenant, provider, new ProviderFailureReport(null, 403, PastDue, null),
            new CircuitBreakerStatus(provider, CircuitBreakerState.Open, 1, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(30), false));
        return reporter;
    }

    private static Mock<ICircuitBreakerService> HeldBreaker(Guid tenant, string provider, List<string> calls)
    {
        var breaker = new Mock<ICircuitBreakerService>();
        breaker.Setup(b => b.ListAsync(tenant, It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new CircuitBreakerStatus(provider, CircuitBreakerState.Open, 1, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(30), false),
        });
        breaker.Setup(b => b.ResetAsync(provider, tenant, It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("reset " + provider))
            .ReturnsAsync(new CircuitBreakerStatus(provider, CircuitBreakerState.Closed, 0, null, null, null, false));
        return breaker;
    }

    [TestCase(null)]
    [TestCase("reply")]
    public async Task A_rerun_lifts_the_refusal_hold_before_the_run_carries_on(string? answer)
    {
        var tenant = Guid.NewGuid();
        var calls = new List<string>();
        var breaker = HeldBreaker(tenant, "anthropic", calls);
        var problems = await ReporterWithRefusal(tenant, "anthropic");
        _elsa.Setup(s => s.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Callback(() => calls.Add("rerun"))
            .ReturnsAsync(new MergeApprovalResumeResult(Resumed: true, GateNotFound: false, WorkflowInstanceId: "wf-1"));

        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: answer, note: answer is null ? null : "Carry on."), _elsa.Object, TenantContext(tenant),
            Principal("alice@example.com"), NullLoggerFactory.Instance, breaker.Object, problems);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        calls.Should().Equal("reset anthropic", "rerun");
        (await problems.OpenProblemsAsync(tenant)).Should().BeEmpty();
    }

    [Test]
    public async Task Stopping_the_run_leaves_the_hold()
    {
        var tenant = Guid.NewGuid();
        var calls = new List<string>();
        var breaker = HeldBreaker(tenant, "anthropic", calls);
        var problems = await ReporterWithRefusal(tenant, "anthropic");
        _elsa.Setup(s => s.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new MergeApprovalResumeResult(Resumed: true, GateNotFound: false, WorkflowInstanceId: "wf-1"));

        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: "stop"), _elsa.Object, TenantContext(tenant),
            Principal("alice@example.com"), NullLoggerFactory.Instance, breaker.Object, problems);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        breaker.Verify(b => b.ResetAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task A_bad_request_leaves_the_hold()
    {
        var tenant = Guid.NewGuid();
        var breaker = HeldBreaker(tenant, "anthropic", new List<string>());
        var problems = await ReporterWithRefusal(tenant, "anthropic");

        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: "maybe"), _elsa.Object, TenantContext(tenant),
            Principal("alice@example.com"), NullLoggerFactory.Instance, breaker.Object, problems);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        breaker.Verify(b => b.ResetAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
