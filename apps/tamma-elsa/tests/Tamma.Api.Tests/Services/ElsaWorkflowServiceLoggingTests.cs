using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Tamma.Api.Services;
using Tamma.Api.Tests.Infrastructure;

namespace Tamma.Api.Tests.Services;

/// <summary>
/// Review fix (CRITICAL) — <see cref="ElsaWorkflowService.StartWorkflowAsync"/>
/// must NEVER log the dispatch input's values. The rotate-secret dispatch puts
/// the operator's NEW secret plaintext under the <c>newPlaintext</c> key; the
/// previous code destructured the entire dict (<c>{@Input}</c>) at Information
/// level, leaking the plaintext in cleartext. The service now logs the workflow
/// name and the input key COUNT only: keys can be caller-chosen text (the
/// tenant start route), so they are not logged either.
///
/// <para>The log line runs BEFORE the ELSA health-check / HTTP call, so we can
/// capture it then let the (no-network) dispatch fail — the assertion is on the
/// captured log content, not on the dispatch result.</para>
/// </summary>
[TestFixture]
public sealed class ElsaWorkflowServiceLoggingTests
{
    private const string Plaintext = "S3cr3t-Rotated-Value-9f3a2b71c0d4";

    private static (ElsaWorkflowService Svc, CapturingLoggerProvider Logs) Build()
    {
        var provider = new CapturingLoggerProvider();
        // Do NOT dispose the factory — that would dispose the provider and we
        // need it live to capture the synchronous log line below.
        var loggerFactory = LoggerFactory.Create(b => b.AddProvider(provider));
        var logger = loggerFactory.CreateLogger<ElsaWorkflowService>();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Point at a black hole so EnsureHealthyAsync fails fast AFTER
                // the log line we care about has already been emitted.
                ["Elsa:ServerUrl"] = "http://127.0.0.1:1",
            })
            .Build();

        var svc = new ElsaWorkflowService(new SimpleHttpClientFactory(), config, logger);
        return (svc, provider);
    }

    [Test]
    public void StartWorkflow_NeverLogsInputValues()
    {
        var (svc, logs) = Build();

        var input = new Dictionary<string, object>
        {
            ["secretId"] = Guid.NewGuid().ToString(),
            ["graceWindowSeconds"] = 900L,
            ["newPlaintext"] = Plaintext, // <- must never reach a log
        };

        // The log line is emitted synchronously before the first await (the
        // health check), so it is captured without waiting out the retries.
        var pending = svc.StartWorkflowAsync("rotate-secret", input);
        pending.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);

        var all = string.Join("\n", logs.Messages);

        all.Should().NotContain(Plaintext);
        all.Should().Contain("rotate-secret");
        all.Should().Contain("3 input keys");
    }

    [Test]
    public void StartWorkflow_NeverLogsInputKeyNames()
    {
        var (svc, logs) = Build();

        var input = new Dictionary<string, object>
        {
            ["acme-customer-42"] = "x",
            ["apiKey"] = "sk-should-not-appear",
        };

        var pending = svc.StartWorkflowAsync("some-workflow", input);
        pending.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);

        var all = string.Join("\n", logs.Messages);

        all.Should().NotContain("acme-customer-42");
        all.Should().NotContain("apiKey");
        all.Should().NotContain("sk-should-not-appear");
        all.Should().Contain("2 input keys");
    }

    /// <summary>
    /// Minimal <see cref="IHttpClientFactory"/> — returns a plain HttpClient.
    /// The service's health check targets an unreachable address so it fails
    /// fast after the (already-emitted) log line.
    /// </summary>
    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new() { Timeout = TimeSpan.FromMilliseconds(200) };
    }
}
