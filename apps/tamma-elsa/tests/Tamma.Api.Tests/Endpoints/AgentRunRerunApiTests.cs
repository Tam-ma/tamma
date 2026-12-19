using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services;
using Tamma.Api.Services.Providers;
using Tamma.Core.AgentDispatch;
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

    private static readonly Guid AliceId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private static ClaimsPrincipal PrincipalWithId(string email, Guid userId)
        => new(new ClaimsIdentity(new[]
        {
            new Claim(JwtRegisteredClaimNames.Email, email), new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
        }, "test"));

    private static int? StatusOf(IResult result) => (result as IStatusCodeHttpResult)?.StatusCode;

    private static AdlEndpoints.AgentRunRerunRequest Request(string repo = "acme/widgets", string branch = "tamma/issue-7", string session = "adl-7-task-0",
        string? answer = null, string? note = null)
        => new(repo, branch, session, answer, note);

    [Test]
    public async Task A_held_run_is_forwarded_with_the_callers_tenant_and_the_person_who_asked()
    {
        var tenant = Guid.NewGuid();
        _elsa.Setup(s => s.RerunAgentRunAsync(tenant.ToString(), "acme/widgets", "tamma/issue-7", "adl-7-task-0", AliceId.ToString(), null, null))
            .ReturnsAsync(new MergeApprovalResumeResult(Resumed: true, GateNotFound: false, WorkflowInstanceId: "wf-1"));

        var result = await AdlEndpoints.RerunAgentRun(
            Request(), _elsa.Object, TenantContext(tenant), PrincipalWithId("alice@example.com", AliceId), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        _elsa.Verify(s => s.RerunAgentRunAsync(tenant.ToString(), "acme/widgets", "tamma/issue-7", "adl-7-task-0", AliceId.ToString(), null, null), Times.Once,
            "the person who asked is their user id, never their email");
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
            Request(answer: answer, note: "Use miniflare."), _elsa.Object, TenantContext(tenant), PrincipalWithId("alice@example.com", AliceId), NullLoggerFactory.Instance);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        _elsa.Verify(s => s.RerunAgentRunAsync(tenant.ToString(), "acme/widgets", "tamma/issue-7", "adl-7-task-0", AliceId.ToString(), forwarded, "Use miniflare."), Times.Once);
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

    private sealed class Stream
    {
        public readonly List<DomainEvent> Events = new();
        public ProviderProblemReporter Reporter = null!;
    }

    /// <summary>A reporter on an in-memory event stream (every tenant), with the given tenants' provider accounts refused.</summary>
    private static async Task<Stream> StreamWithRefusals(string provider, params Guid[] tenants)
    {
        var stream = new Stream();
        var events = new Mock<IEventRepository>();
        long seq = 0;
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .ReturnsAsync((DomainEvent e) => { e.SequenceNumber = ++seq; e.CreatedAt = DateTime.UtcNow; stream.Events.Add(e); return e; });
        events.Setup(e => e.ListByTenantAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<int>(), 0))
            .ReturnsAsync((Guid tenant, string? prefix, int limit, int _) =>
            {
                var hits = stream.Events.Where(e => e.TenantId == tenant && e.Type.StartsWith(prefix!, StringComparison.Ordinal))
                    .OrderByDescending(e => e.SequenceNumber).Take(limit).ToList();
                return ((IReadOnlyList<DomainEvent>)hits, hits.Count);
            });
        stream.Reporter = new ProviderProblemReporter(events.Object, Mock.Of<IProviderProblemPublisher>(), NullLogger<ProviderProblemReporter>.Instance);
        foreach (var tenant in tenants)
            await stream.Reporter.ReportFailureAsync(tenant, provider, new ProviderFailureReport(null, 403, PastDue, null), Held(provider));
        return stream;
    }

    private static CircuitBreakerStatus Held(string provider) =>
        new(provider, CircuitBreakerState.Open, 1, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(30), false);

    private static Mock<ICircuitBreakerService> HeldBreaker(Guid? tenant, string provider, List<string> calls)
    {
        var breaker = new Mock<ICircuitBreakerService>();
        breaker.Setup(b => b.ListAsync(tenant, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Held(provider) });
        breaker.Setup(b => b.LiftHoldAsync(provider, tenant, It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("lift " + provider))
            .ReturnsAsync(true);
        return breaker;
    }

    private void SetupRerun(List<string> calls, bool held = true, string? heldFor = AgentRunHolds.ProviderLimit) =>
        _elsa.Setup(s => s.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Callback(() => calls.Add("rerun"))
            .ReturnsAsync(held
                ? new MergeApprovalResumeResult(Resumed: true, GateNotFound: false, WorkflowInstanceId: "wf-1") { HeldFor = heldFor }
                : new MergeApprovalResumeResult(Resumed: false, GateNotFound: true, WorkflowInstanceId: null));

    [Test]
    public async Task A_rerun_of_a_run_held_for_its_provider_lifts_the_refusal_hold()
    {
        string? answer = null;
        var tenant = Guid.NewGuid();
        var calls = new List<string>();
        var breaker = HeldBreaker(tenant, "anthropic", calls);
        var stream = await StreamWithRefusals("anthropic", tenant);
        SetupRerun(calls);

        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: answer), _elsa.Object, TenantContext(tenant),
            PrincipalWithId("alice@example.com", AliceId), NullLoggerFactory.Instance, breaker.Object, stream.Reporter);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        // The re-run dispatches the same agent provider again and reads no tenant breaker, so
        // the hold is lifted once the engine has the held run.
        calls.Should().Equal("rerun", "lift anthropic");
        (await stream.Reporter.OpenProblemsAsync(tenant)).Should().BeEmpty();
        var lifted = stream.Events.Should().ContainSingle(e => e.Type == ProviderHoldEventTypes.Lifted).Subject;
        lifted.TenantId.Should().Be(tenant);
        System.Text.Json.JsonDocument.Parse(lifted.Data!).RootElement.GetProperty("liftedBy").GetString().Should().Be(AliceId.ToString(), "the audit names the user by id, not by email");
    }

    // The same bookmark holds a run for a missing program and for the agent's question: an
    // answer to those has nothing to do with a provider, and lifts nothing.
    [TestCase(AgentRunHolds.MissingTool, "skip")]
    [TestCase(AgentRunHolds.MissingTool, "alternative")]
    [TestCase(AgentRunHolds.MissingTool, null)]
    [TestCase(AgentRunHolds.Question, "reply")]
    [TestCase(null, null)]
    public async Task An_answer_to_a_hold_that_is_not_the_providers_lifts_nothing(string? heldFor, string? answer)
    {
        var tenant = Guid.NewGuid();
        var calls = new List<string>();
        var breaker = HeldBreaker(tenant, "anthropic", calls);
        var stream = await StreamWithRefusals("anthropic", tenant);
        SetupRerun(calls, heldFor: heldFor);

        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: answer, note: answer is null ? null : "Use miniflare."), _elsa.Object, TenantContext(tenant),
            PrincipalWithId("alice@example.com", AliceId), NullLoggerFactory.Instance, breaker.Object, stream.Reporter);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        calls.Should().Equal("rerun");
        (await stream.Reporter.OpenProblemsAsync(tenant)).Keys.Should().Equal("anthropic");
    }

    [Test]
    public async Task A_rerun_with_no_held_run_lifts_nothing()
    {
        var tenant = Guid.NewGuid();
        var calls = new List<string>();
        var breaker = HeldBreaker(tenant, "anthropic", calls);
        var stream = await StreamWithRefusals("anthropic", tenant);
        SetupRerun(calls, held: false);

        var result = await AdlEndpoints.RerunAgentRun(
            Request(session: "no-such-session"), _elsa.Object, TenantContext(tenant),
            Principal("mallory@example.com"), NullLoggerFactory.Instance, breaker.Object, stream.Reporter);

        StatusOf(result).Should().Be(StatusCodes.Status404NotFound);
        calls.Should().Equal("rerun");
        (await stream.Reporter.OpenProblemsAsync(tenant)).Keys.Should().Equal("anthropic");
    }

    [Test]
    public async Task A_rerun_leaves_another_tenants_hold()
    {
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var calls = new List<string>();
        var breaker = HeldBreaker(other, "anthropic", calls);
        var stream = await StreamWithRefusals("anthropic", other);
        SetupRerun(calls);

        var result = await AdlEndpoints.RerunAgentRun(
            Request(), _elsa.Object, TenantContext(tenant),
            Principal("alice@example.com"), NullLoggerFactory.Instance, breaker.Object, stream.Reporter);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        breaker.Verify(b => b.LiftHoldAsync(It.IsAny<string>(), other, It.IsAny<CancellationToken>()), Times.Never);
        (await stream.Reporter.OpenProblemsAsync(other)).Keys.Should().Equal("anthropic");
    }

    [Test]
    public async Task A_self_hosted_rerun_lifts_the_system_wide_hold()
    {
        var calls = new List<string>();
        var breaker = HeldBreaker(null, "anthropic", calls);
        var stream = await StreamWithRefusals("anthropic");
        SetupRerun(calls);

        var result = await AdlEndpoints.RerunAgentRun(
            Request(), _elsa.Object, TenantContext(null),
            Principal("alice@example.com"), NullLoggerFactory.Instance, breaker.Object, stream.Reporter);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        calls.Should().Equal("rerun", "lift anthropic");
    }

    [Test]
    public async Task Stopping_the_run_leaves_the_hold()
    {
        var tenant = Guid.NewGuid();
        var calls = new List<string>();
        var breaker = HeldBreaker(tenant, "anthropic", calls);
        var stream = await StreamWithRefusals("anthropic", tenant);
        SetupRerun(calls);

        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: "stop"), _elsa.Object, TenantContext(tenant),
            Principal("alice@example.com"), NullLoggerFactory.Instance, breaker.Object, stream.Reporter);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        breaker.Verify(b => b.LiftHoldAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task A_bad_request_leaves_the_hold()
    {
        var tenant = Guid.NewGuid();
        var breaker = HeldBreaker(tenant, "anthropic", new List<string>());
        var stream = await StreamWithRefusals("anthropic", tenant);

        var result = await AdlEndpoints.RerunAgentRun(
            Request(answer: "maybe"), _elsa.Object, TenantContext(tenant),
            Principal("alice@example.com"), NullLoggerFactory.Instance, breaker.Object, stream.Reporter);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        breaker.Verify(b => b.LiftHoldAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Privacy: the person who asked is a user id, in what is sent, logged and recorded ──

    [Test]
    public async Task With_no_user_id_the_person_who_asked_is_unknown_never_the_email()
    {
        var tenant = Guid.NewGuid();
        _elsa.Setup(s => s.RerunAgentRunAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new MergeApprovalResumeResult(Resumed: true, GateNotFound: false, WorkflowInstanceId: "wf-1"));

        await AdlEndpoints.RerunAgentRun(
            Request(), _elsa.Object, TenantContext(tenant), Principal("alice@example.com"), NullLoggerFactory.Instance);

        _elsa.Verify(s => s.RerunAgentRunAsync(tenant.ToString(), "acme/widgets", "tamma/issue-7", "adl-7-task-0", "unknown", null, null), Times.Once);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task No_email_is_logged_or_recorded(bool withId)
    {
        var tenant = Guid.NewGuid();
        var calls = new List<string>();
        var breaker = HeldBreaker(tenant, "anthropic", calls);
        var stream = await StreamWithRefusals("anthropic", tenant);
        SetupRerun(calls);
        var logs = new Tamma.Api.Tests.Infrastructure.CapturingLoggerProvider();
        var factory = Microsoft.Extensions.Logging.LoggerFactory.Create(b => b.AddProvider(logs));
        var principal = withId ? PrincipalWithId("alice@example.com", AliceId) : Principal("alice@example.com");

        var result = await AdlEndpoints.RerunAgentRun(
            Request(), _elsa.Object, TenantContext(tenant), principal, factory, breaker.Object, stream.Reporter);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        logs.Messages.Should().NotBeEmpty().And.OnlyContain(m => !m.Contains('@'));
        stream.Events.Should().OnlyContain(e => !(e.Data ?? "").Contains('@') && !(e.Tags ?? "").Contains('@'));
        var lifted = stream.Events.Single(e => e.Type == ProviderHoldEventTypes.Lifted);
        System.Text.Json.JsonDocument.Parse(lifted.Data!).RootElement.GetProperty("liftedBy").GetString()
            .Should().Be(withId ? AliceId.ToString() : "unknown");
    }
}
