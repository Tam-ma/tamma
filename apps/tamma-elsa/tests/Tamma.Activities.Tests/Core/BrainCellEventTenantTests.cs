using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;

namespace Tamma.Activities.Tests.Core;

/// <summary>
/// A brain cell's run events (waits, stage changes, outcomes) reach the tenant's event
/// stream. The cell keeps its tenant in a workflow property, not in a <c>TenantId</c>
/// variable; the drain reads it from there, so the events are sent with the tenant.
/// </summary>
[TestFixture]
public class BrainCellEventTenantTests
{
    private const string Tenant = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01";

    [Test]
    public async Task AWaitEvent_IsSent_WithTheCellsTenant()
    {
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture);

        using (var scope = provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(new CellWaitActivity());

        capture.Requests.Should().NotBeEmpty("the wait event must be drained");
        var (tenant, body) = capture.Requests.Single(r => r.Body.Contains("BRAIN.RUN.AWAITING_HUMAN", StringComparison.Ordinal));
        tenant.Should().Be(Tenant, "the event belongs to the tenant that started the cell run");
        JsonDocument.Parse(body).RootElement.GetProperty("events").EnumerateArray()
            .Select(e => e.GetProperty("eventType").GetString())
            .Should().Contain("BRAIN.RUN.AWAITING_HUMAN");
    }

    [Test]
    public async Task APropertyReadBackAsJson_StillGivesTheTenant()
    {
        var capture = await RunAsync(new CellWaitActivity { PropertyValue = JsonDocument.Parse($"\"{Tenant}\"").RootElement });
        WaitTenant(capture).Should().Be(Tenant, "a resumed run reads its properties back as JSON values");
    }

    [Test]
    public async Task NoTenantAnywhere_SendsNoTenant()
    {
        var capture = await RunAsync(new CellWaitActivity { PropertyValue = null });
        WaitTenant(capture).Should().BeNull("an event with no known tenant is not given one");
    }

    [Test]
    public async Task TheCellsTenant_WinsOverATenantVariable()
    {
        var capture = await RunAsync(new CellWaitActivity { VariableValue = "0b4c2c1e-5f0e-4d8a-9a7e-2f3c4d5e6f70" });
        WaitTenant(capture).Should().Be(Tenant, "the cell's tenant comes from the signed caller the bridge checked");
    }

    [Test]
    public async Task WithoutACellTenant_TheTenantVariableIsUsed()
    {
        const string variableTenant = "0b4c2c1e-5f0e-4d8a-9a7e-2f3c4d5e6f70";
        var capture = await RunAsync(new CellWaitActivity { PropertyValue = null, VariableValue = variableTenant });
        WaitTenant(capture).Should().Be(variableTenant, "runs that are not cell runs keep using their TenantId variable");
    }

    private static async Task<CapturingHandler> RunAsync(CellWaitActivity activity)
    {
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture);
        using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(activity);
        return capture;
    }

    private static string? WaitTenant(CapturingHandler capture)
        => capture.Requests.Single(r => r.Body.Contains("BRAIN.RUN.AWAITING_HUMAN", StringComparison.Ordinal)).Tenant;

    private static ServiceProvider BuildProvider(CapturingHandler capture)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa =>
        {
            elsa.AddActivity<CellWaitActivity>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(capture), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));
        return services.BuildServiceProvider();
    }

    /// <summary>Stands in for a cell activity: the bridge's tenant property, then a wait event.</summary>
    public class CellWaitActivity : CodeActivity
    {
        [JsonConstructor]
        public CellWaitActivity() { }

        [JsonIgnore] public object? PropertyValue { get; init; } = Tenant;
        [JsonIgnore] public string? VariableValue { get; init; }

        protected override void Execute(ActivityExecutionContext context)
        {
            if (PropertyValue is not null)
                context.WorkflowExecutionContext.Properties[EventPersistenceMiddleware.BrainCellTenantProperty] = PropertyValue;
            if (VariableValue is not null)
                context.SetVariable("TenantId", VariableValue);
            DesktopEventLedger.Append(context, DesktopRunEventKinds.AwaitingHuman, stageId: "verify", waitId: "w-1", reasonCode: "retries_exhausted");
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<(string? Tenant, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var tenant = request.Headers.TryGetValues("X-Tenant-Id", out var v) ? v.FirstOrDefault() : null;
            Requests.Add((tenant, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true,\"persisted\":1}") };
        }
    }
}
