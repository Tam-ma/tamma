using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using NUnit.Framework;
using Tamma.Api.Services.Billing;
using Tamma.Api.Services.Diagnostics;
using Tamma.Api.Services.Diagnostics.Models;
using Tamma.Api.Services.SaaS;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.SaaS;

/// <summary>
/// Unit tests for <see cref="LlmProxyService"/>. Exercises the happy path
/// (a canned anthropic response is parsed + diagnostics recorded), plus budget
/// enforcement and HTTP error propagation.
/// </summary>
[TestFixture]
public class LlmProxyServiceTests
{
    private Mock<IHttpClientFactory> _httpFactory = null!;
    private Mock<IDiagnosticsService> _diagnostics = null!;
    private Mock<IBillingModeTagger> _billingModeTagger = null!;
    private Mock<IEventRepository> _events = null!;
    private Mock<ILogger<LlmProxyService>> _logger = null!;
    private Mock<HttpMessageHandler> _handler = null!;

    [SetUp]
    public void SetUp()
    {
        _httpFactory = new Mock<IHttpClientFactory>();
        _diagnostics = new Mock<IDiagnosticsService>();
        _billingModeTagger = new Mock<IBillingModeTagger>();
        _events = new Mock<IEventRepository>();
        _logger = new Mock<ILogger<LlmProxyService>>();
        _handler = new Mock<HttpMessageHandler>();

        // Default: no budget (unlimited).
        _diagnostics.Setup(d => d.GetBudgetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Budget(spent: 0m, limit: 1_000_000m, over: false));

        // Story 35-2 — default the tagger to "platform" (owner-declared default).
        _billingModeTagger
            .Setup(t => t.ResolveTagAsync(
                It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BillingModeTokens.Platform);
        _events
            .Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .ReturnsAsync((DomainEvent d) => d);
    }

    private LlmProxyService CreateService()
    {
        var client = new HttpClient(_handler.Object)
        {
            BaseAddress = new Uri("https://api.anthropic.com")
        };
        _httpFactory.Setup(f => f.CreateClient("anthropic")).Returns(client);

        return new LlmProxyService(
            _httpFactory.Object, _diagnostics.Object, _billingModeTagger.Object,
            _events.Object, _logger.Object);
    }

    // ─── Happy path ────────────────────────────────────────────────────────

    [Test]
    public async Task ChatAsync_HappyPath_ReturnsParsedResponseAndRecordsDiagnostic()
    {
        var tenantId = Guid.NewGuid();
        var cannedResponse = """
            {
              "id": "msg_abc123",
              "model": "claude-sonnet-4.5",
              "content": [ { "type": "text", "text": "hello from canned" } ],
              "stop_reason": "end_turn",
              "usage": { "input_tokens": 12, "output_tokens": 34 }
            }
            """;

        SetupHttp(HttpStatusCode.OK, cannedResponse);

        var service = CreateService();
        var request = new ChatRequest(
            Model: "claude-sonnet-4.5",
            Messages: new[] { new ChatMessage("user", "Say hi") },
            MaxTokens: 64,
            Temperature: 0.2);

        var resp = await service.ChatAsync(request, tenantId);

        resp.Success.Should().BeTrue();
        resp.Text.Should().Be("hello from canned");
        resp.Model.Should().Be("claude-sonnet-4.5");
        resp.ModelResolved.Should().Be("claude-sonnet-4.5");
        resp.PromptTokens.Should().Be(12);
        resp.CompletionTokens.Should().Be(34);
        resp.TotalTokens.Should().Be(46);

        _diagnostics.Verify(d => d.RecordEventAsync(
            It.Is<ProviderDiagnostic>(p =>
                p.TenantId == tenantId &&
                p.ProviderKey == "anthropic-claude" &&
                p.TokensUsed == 46 &&
                p.Cost > 0m &&
                p.Success == true &&
                p.Model == "claude-sonnet-4.5"),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ─── Story 35-2 — billing_mode stamped on diagnostic + usage event ───────

    [Test]
    public async Task ChatAsync_Byok_StampsDiagnosticBillingMode_AndEmitsTaggedUsageEvent()
    {
        var tenantId = Guid.NewGuid();
        // Owner-declared byok resolves through the tagger.
        _billingModeTagger
            .Setup(t => t.ResolveTagAsync(
                tenantId, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BillingModeTokens.Byok);

        SetupHttp(HttpStatusCode.OK, """
            {
              "model": "claude-sonnet-4.5",
              "content": [ { "type": "text", "text": "ok" } ],
              "usage": { "input_tokens": 5, "output_tokens": 7 }
            }
            """);

        var service = CreateService();
        var resp = await service.ChatAsync(
            new ChatRequest("claude-sonnet-4.5", new[] { new ChatMessage("user", "hi") }, 32, null),
            tenantId);

        resp.Success.Should().BeTrue();

        // The diagnostic carries the resolved billing posture.
        _diagnostics.Verify(d => d.RecordEventAsync(
            It.Is<ProviderDiagnostic>(p => p.BillingMode == "byok"),
            It.IsAny<CancellationToken>()), Times.Once);

        // A tenant-scoped LLM.CALL.SUCCESS usage event carries the billing_mode tag.
        _events.Verify(e => e.AppendAsync(
            It.Is<DomainEvent>(ev =>
                ev.Type == BillingModeEvents.LlmCallSuccess &&
                ev.TenantId == tenantId &&
                ev.Tags != null && ev.Tags.Contains("\"billing_mode\":\"byok\""))),
            Times.Once);
    }

    // ─── Fix 1 — the diagnostic and the usage event share ONE per-call
    //     correlation id so the dimensional rollup dedup counts the call ONCE. ──
    [Test]
    public async Task ChatAsync_StampsSharedCorrelationId_OnDiagnosticAndUsageEvent()
    {
        var tenantId = Guid.NewGuid();
        ProviderDiagnostic? capturedDiag = null;
        DomainEvent? capturedEvent = null;

        _diagnostics
            .Setup(d => d.RecordEventAsync(It.IsAny<ProviderDiagnostic>(), It.IsAny<CancellationToken>()))
            .Callback((ProviderDiagnostic p, CancellationToken _) => capturedDiag = p)
            .ReturnsAsync(Guid.NewGuid());
        _events
            .Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .ReturnsAsync((DomainEvent d) => d)
            .Callback((DomainEvent d) => capturedEvent = d);

        SetupHttp(HttpStatusCode.OK, """
            { "model": "claude-sonnet-4.5", "content": [ { "type": "text", "text": "ok" } ],
              "usage": { "input_tokens": 5, "output_tokens": 7 } }
            """);

        var service = CreateService();
        await service.ChatAsync(
            new ChatRequest("claude-sonnet-4.5", new[] { new ChatMessage("user", "hi") }, 32, null),
            tenantId);

        capturedDiag.Should().NotBeNull();
        capturedEvent.Should().NotBeNull();
        capturedDiag!.CorrelationId.Should().NotBeNull(
            "the diagnostic must carry the per-call correlation id so the rollup dedup can fire");

        using var doc = JsonDocument.Parse(capturedEvent!.Tags!);
        var eventCorr = doc.RootElement.GetProperty("correlationId").GetString();
        eventCorr.Should().Be(capturedDiag.CorrelationId!.Value.ToString(),
            "the event's correlationId tag must equal the diagnostic's CorrelationId — both describe ONE call, "
            + "so the dimensional rollup folds them once (no 2x double-count)");
    }

    [Test]
    public async Task ChatAsync_NullTenant_EmitsNoUsageEvent()
    {
        // Single-user / anonymous — no billable-mode implication (AC8).
        SetupHttp(HttpStatusCode.OK, """
            { "model": "claude-sonnet-4.5", "content": [ { "type": "text", "text": "ok" } ],
              "usage": { "input_tokens": 1, "output_tokens": 1 } }
            """);

        var service = CreateService();
        await service.ChatAsync(
            new ChatRequest("claude-sonnet-4.5", new[] { new ChatMessage("user", "hi") }, 32, null),
            tenantId: null);

        _events.Verify(e => e.AppendAsync(It.IsAny<DomainEvent>()), Times.Never);
    }

    // The reported model is what the provider said ran: absent in the body means null,
    // never the model Tamma asked for.
    [Test]
    public async Task ChatAsync_ProviderNamesNoModel_ReportedIsNull()
    {
        SetupHttp(HttpStatusCode.OK,
            """{"content":[{"type":"text","text":"x"}],"usage":{"input_tokens":1,"output_tokens":1}}""");

        var resp = await CreateService().ChatAsync(
            new ChatRequest(Model: "claude-opus-4.7", Messages: new[] { new ChatMessage("user", "hi") },
                MaxTokens: 10, Temperature: null),
            Guid.NewGuid());

        resp.Success.Should().BeTrue();
        resp.Model.Should().BeNull();
        resp.ModelResolved.Should().Be("claude-opus-4.7");
    }

    [Test]
    public async Task ChatAsync_ForwardsPromptToAnthropic()
    {
        HttpRequestMessage? captured = null;
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((r, _) => captured = r)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"m","model":"m","content":[{"type":"text","text":"x"}],"usage":{"input_tokens":1,"output_tokens":1}}""",
                    Encoding.UTF8, "application/json")
            });

        var service = CreateService();
        var req = new ChatRequest(
            Model: "claude-opus-4.7",
            Messages: new[]
            {
                new ChatMessage("system", "be brief"),
                new ChatMessage("user", "hi"),
            },
            MaxTokens: 100,
            Temperature: null);

        await service.ChatAsync(req, null);

        captured.Should().NotBeNull();
        captured!.Method.Should().Be(HttpMethod.Post);
        captured.RequestUri!.AbsolutePath.Should().Be("/v1/messages");
        var body = await captured.Content!.ReadAsStringAsync();
        var root = JsonDocument.Parse(body).RootElement;
        root.GetProperty("model").GetString().Should().Be("claude-opus-4.7");
        root.GetProperty("max_tokens").GetInt32().Should().Be(100);
    }

    // ─── Budget enforcement ────────────────────────────────────────────────

    [Test]
    public async Task ChatAsync_OverBudget_RejectsRequestBeforeCallingUpstream()
    {
        var tenantId = Guid.NewGuid();
        _diagnostics.Setup(d => d.GetBudgetAsync(tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Budget(spent: 120m, limit: 100m, over: true));

        var service = CreateService();
        var req = new ChatRequest("m", new[] { new ChatMessage("user", "x") }, null, null);

        var resp = await service.ChatAsync(req, tenantId);

        resp.Success.Should().BeFalse();
        resp.ErrorReason.Should().Be("budget_exceeded");
        _handler.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
        _diagnostics.Verify(d => d.RecordEventAsync(
            It.IsAny<ProviderDiagnostic>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task ChatAsync_NoTenant_SkipsBudgetCheck()
    {
        SetupHttp(HttpStatusCode.OK,
            """{"id":"m","model":"m","content":[{"type":"text","text":"x"}],"usage":{"input_tokens":1,"output_tokens":1}}""");

        var service = CreateService();
        var req = new ChatRequest("m", new[] { new ChatMessage("user", "x") }, null, null);

        var resp = await service.ChatAsync(req, null);

        resp.Success.Should().BeTrue();
        _diagnostics.Verify(
            d => d.GetBudgetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ─── Upstream errors ───────────────────────────────────────────────────

    [Test]
    public async Task ChatAsync_UpstreamReturnsError_ReturnsFailureAndRecordsFailureDiagnostic()
    {
        var tenantId = Guid.NewGuid();
        SetupHttp(HttpStatusCode.InternalServerError, "{\"error\":\"upstream blew up\"}");

        var service = CreateService();
        var req = new ChatRequest("m", new[] { new ChatMessage("user", "x") }, 50, null);

        var resp = await service.ChatAsync(req, tenantId);

        resp.Success.Should().BeFalse();
        resp.ErrorReason.Should().Be("upstream_error");

        _diagnostics.Verify(d => d.RecordEventAsync(
            It.Is<ProviderDiagnostic>(p =>
                p.TenantId == tenantId &&
                p.ProviderKey == "anthropic-claude" &&
                p.Success == false &&
                !string.IsNullOrEmpty(p.ErrorMessage)),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task ChatAsync_UpstreamErrorBody_IsNotLoggedRecordedOrReturned()
    {
        const string echoed = "made-up-prompt-echo";
        SetupHttp(HttpStatusCode.BadRequest, "{\"error\":\"" + echoed + "\"}", requestId: "req_made_up");
        var diagnostics = new List<ProviderDiagnostic>();
        _diagnostics.Setup(d => d.RecordEventAsync(It.IsAny<ProviderDiagnostic>(), It.IsAny<CancellationToken>()))
            .Callback((ProviderDiagnostic d, CancellationToken _) => diagnostics.Add(d));
        var events = new List<DomainEvent>();
        _events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .ReturnsAsync((DomainEvent d) => { events.Add(d); return d; });

        var resp = await CreateService().ChatAsync(
            new ChatRequest("m", new[] { new ChatMessage("system", echoed), new ChatMessage("user", "x") }, 50, null), Guid.NewGuid());

        var logged = _logger.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log))
            .Select(i => i.Arguments[2]!.ToString()!).ToList();
        logged.Should().ContainSingle(l => l.Contains("400") && l.Contains("anthropic-claude") && l.Contains("req_made_up"));
        diagnostics.Should().ContainSingle();
        events.Should().ContainSingle();
        string.Join('\n', [.. logged, JsonSerializer.Serialize(diagnostics), JsonSerializer.Serialize(events), JsonSerializer.Serialize(resp)])
            .Should().NotContain(echoed);
    }

    [Test]
    public async Task ChatAsync_UpstreamThrows_ReturnsFailureAndRecordsFailureDiagnostic()
    {
        var tenantId = Guid.NewGuid();
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("network down"));

        var service = CreateService();
        var req = new ChatRequest("m", new[] { new ChatMessage("user", "x") }, 50, null);

        var resp = await service.ChatAsync(req, tenantId);

        resp.Success.Should().BeFalse();
        resp.ErrorReason.Should().Be("upstream_error");
        _diagnostics.Verify(d => d.RecordEventAsync(
            It.Is<ProviderDiagnostic>(p => p.Success == false),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ─── Validation ────────────────────────────────────────────────────────

    [Test]
    public async Task ChatAsync_EmptyMessages_ReturnsValidationError()
    {
        var service = CreateService();
        var req = new ChatRequest("m", Array.Empty<ChatMessage>(), null, null);

        var resp = await service.ChatAsync(req, null);

        resp.Success.Should().BeFalse();
        resp.ErrorReason.Should().Be("invalid_request");
        _handler.Protected().Verify(
            "SendAsync",
            Times.Never(),
            ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>());
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    private void SetupHttp(HttpStatusCode status, string body, string? requestId = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (requestId is not null) response.Headers.Add("request-id", requestId);
        _handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response);
    }

    private static BudgetStatus Budget(decimal spent, decimal limit, bool over) => new(
        AccountId: Guid.Empty,
        PeriodStart: DateTime.UtcNow.AddDays(-1),
        PeriodEnd: DateTime.UtcNow.AddDays(1),
        Spent: spent,
        Limit: limit,
        Remaining: limit - spent,
        PercentUsed: limit == 0 ? 0 : (double)(spent / limit * 100),
        AlertThreshold: 0.8,
        ShouldAlert: false,
        IsOverBudget: over);
}
