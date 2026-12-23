using System.Net;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Extensions;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Alerts;
using Tamma.Api.Services.Alerts.Channels;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Alerts;

/// <summary>A failed delivery is described with a fixed text and at most the status code.</summary>
[TestFixture]
public sealed class AlertDeliveryErrorsTests
{
    private const string Made = "made-up text";

    private static IEnumerable<TestCaseData> Channels()
    {
        yield return new TestCaseData(AlertChannelType.Slack, "Slack webhook returned 503.");
        yield return new TestCaseData(AlertChannelType.PagerDuty, "PagerDuty returned 503.");
        yield return new TestCaseData(AlertChannelType.Webhook, "Webhook returned 503.");
    }

    [TestCaseSource(nameof(Channels))]
    public async Task A_refused_delivery_keeps_only_the_status(string type, string expected)
    {
        using var handler = new Handler(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(Made), ReasonPhrase = Made });
        (await SendAsync(type, handler, readable: true)).Should().Be(expected);
    }

    [TestCaseSource(nameof(Channels))]
    public async Task An_exception_is_described_without_its_text(string type, string _)
    {
        using var broken = new Handler(() => throw new HttpRequestException(Made));
        (await SendAsync(type, broken, readable: true)).Should().Be(AlertDeliveryErrors.RequestFailed);
        using var slow = new Handler(() => throw new TaskCanceledException(Made));
        (await SendAsync(type, slow, readable: true)).Should().Be(AlertDeliveryErrors.TimedOut);
        (await SendAsync(type, broken, readable: false)).Should().Be(AlertDeliveryErrors.SecretUnreadable);
    }

    [Test]
    public async Task The_email_channel_describes_its_failures_without_their_text()
    {
        await using var db = new ControlPlaneDbContext(new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(new RefusedOutbox()).Options);
        var email = new EmailAlertChannel(db, TimeProvider.System, new ConfigurationBuilder().Build());
        async Task<string?> Send(string config) => (await email.SendAsync(MadeUpAlert(),
            new AlertChannel { Id = Guid.NewGuid(), Name = "ops", ChannelType = AlertChannelType.Email, Config = config }, default)).Error;

        (await Send($"{{{Made}")).Should().Be(AlertDeliveryErrors.ConfigUnreadable);
        (await Send("""{"toAddress":"ops@example.test"}""")).Should().Be(AlertDeliveryErrors.OutboxFailed);
        // The dispatcher writes the failure with the same context.
        db.Alerts.Add(MadeUpAlert());
        (await db.SaveChangesAsync()).Should().Be(1);
    }

    [Test]
    public void The_channels_client_writes_no_request_to_the_log()
    {
        var lines = new List<string>();
        var services = new ServiceCollection();
        services.AddLogging(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(new Lines(lines)));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddTammaAlerts();
        services.AddHttpClient(AlertServiceCollectionExtensions.AlertChannelHttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new Handler(() => new HttpResponseMessage(HttpStatusCode.OK)));
        using var provider = services.BuildServiceProvider();

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(AlertServiceCollectionExtensions.AlertChannelHttpClientName);
        client.GetAsync("https://hooks.test/made-up-secret").GetAwaiter().GetResult().Dispose();

        lines.Should().BeEmpty();
    }

    private sealed class Lines(List<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add($"{formatter(state, exception)} {exception}");
        public void Dispose() { }
    }

    private sealed class RefusedOutbox : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default) =>
            data.Context!.ChangeTracker.Entries<PlatformEmailOutboxMessage>().Any() ? throw new DbUpdateException(Made) : ValueTask.FromResult(result);
    }

    private static Alert MadeUpAlert() => new() { Id = Guid.NewGuid(), Severity = AlertSeverity.Warning, Title = "Made-up alert", Description = "", CreatedAt = DateTime.UtcNow };

    [Test]
    public void Every_fixed_description_is_kept_and_anything_else_is_not()
    {
        var texts = typeof(AlertDeliveryErrors).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetValue(null)!).ToList();
        texts.Should().NotBeEmpty();
        texts.Should().OnlyContain(text => AlertDeliveryErrors.Describe(text) == text);

        AlertDeliveryErrors.Describe(null).Should().BeNull();
        AlertDeliveryErrors.Describe(AlertDeliveryErrors.WebhookStatus(HttpStatusCode.BadGateway)).Should().Be("Webhook returned 502.");
        AlertDeliveryErrors.Describe($"Slack webhook returned 429: {Made}").Should().Be("Slack webhook returned 429.");
        AlertDeliveryErrors.Describe($"HTTP call failed: {Made}").Should().Be(AlertDeliveryErrors.Unknown);
        AlertDeliveryErrors.Describe($"{Made} Webhook returned 502.").Should().Be(AlertDeliveryErrors.Unknown);
    }

    [Test]
    public async Task The_alert_page_shows_only_the_description_of_a_stored_error([Values] bool organizationPage)
    {
        await using var db = new ControlPlaneDbContext(new DbContextOptionsBuilder<ControlPlaneDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var (tenant, alert) = (Guid.NewGuid(), Guid.NewGuid());
        db.Alerts.Add(new Alert { Id = alert, TenantId = tenant, Severity = AlertSeverity.Warning, Title = "Made-up alert", Description = "", CreatedAt = DateTime.UtcNow });
        foreach (var error in new[] { $"Webhook returned 502: {Made}", $"Channel threw: {Made}" })
            db.AlertDeliveryAttempts.Add(new AlertDeliveryAttempt { Id = Guid.NewGuid(), AlertId = alert, ChannelId = Guid.NewGuid(), AttemptNumber = 2, Status = AlertDeliveryStatus.Failed, Error = error, CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var http = new DefaultHttpContext();
        var result = organizationPage ? await AlertEndpoints.GetTenantAlert(http, db,
            new CallerAccess(new EventAccess(Mock.Of<IRepoAccessEvaluator>(), Mock.Of<IEventRepository>()), Mock.Of<IRepoAccessEvaluator>(), Mock.Of<IEventRepository>(), () => null), tenant, alert) : await AlertEndpoints.GetAlert(http, db, alert);

        var body = System.Text.Json.JsonSerializer.Serialize(((IValueHttpResult)result).Value);
        body.Should().Contain("Webhook returned 502.").And.Contain(AlertDeliveryErrors.Unknown).And.NotContain(Made);
    }

    private static async Task<string?> SendAsync(string type, HttpMessageHandler handler, bool readable)
    {
        var secret = Guid.NewGuid();
        var secrets = new Secrets(readable);
        var http = new WebhookAlertChannelTests.StubHttpFactory(handler);
        IAlertChannel channel = type switch
        {
            AlertChannelType.Slack => new SlackAlertChannel(http, secrets, NullLogger<SlackAlertChannel>.Instance),
            AlertChannelType.PagerDuty => new PagerDutyAlertChannel(http, secrets, NullLogger<PagerDutyAlertChannel>.Instance),
            _ => new WebhookAlertChannel(http, secrets, TimeProvider.System, NullLogger<WebhookAlertChannel>.Instance),
        };
        var result = await channel.SendAsync(
            MadeUpAlert(),
            new AlertChannel { Id = Guid.NewGuid(), Name = "ops", ChannelType = type, Config = """{"url":"https://hooks.test/a"}""", CredentialsSecretId = secret }, default);
        result.Success.Should().BeFalse();
        return result.Error;
    }

    private sealed class Secrets(bool readable) : IAlertChannelSecretReader
    {
        public Task<string?> GetPlaintextAsync(Guid secretId, CancellationToken ct) =>
            readable ? Task.FromResult<string?>("https://hooks.test/b") : throw new InvalidOperationException(Made);
    }

    private sealed class Handler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer());
    }
}
