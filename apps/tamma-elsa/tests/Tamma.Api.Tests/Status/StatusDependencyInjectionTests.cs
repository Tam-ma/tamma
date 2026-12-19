using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Status;
using Tamma.Api.Services.Tasks;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Status;

[TestFixture]
public sealed class StatusDependencyInjectionTests
{
    [Test]
    public void AddStatusAnswerJob_wires_three_tenant_scoped_readers_and_reads_the_dashboard_base_url_not_the_webhook_public_base_url()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:PublicBaseUrl"] = "https://hooks.example", ["Dashboard:CustomerUrl"] = "https://dash.example/", ["Dashboard:Url"] = "http://localhost:3001" })
            .Build();
        var events = new InMemoryTenantEventRepository();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEventRepository>(events);
        services.AddSingleton(new Mock<ITaskAudienceResolver>().Object);
        services.AddScoped<TaskInboxProjection>();
        services.AddScoped<ChatHistoryProjection>();
        StatusServiceCollectionExtensions.AddStatusAnswerJob(services, config);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetServices<IStatusSourceReader>().Select(r => r.Name)
            .Should().BeEquivalentTo("event-store", "task-board", "thread-history");
        scope.ServiceProvider.GetRequiredService<IStatusAnswerJob>().Should().BeOfType<StatusAnswerJob>();
        scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<StatusAnswerOptions>>().Value.DashboardBaseUrl
            .Should().Be("https://dash.example", "links point at the customer dashboard, never at the webhook ingress base or the admin-port default");
    }

    [Test]
    public void The_chat_service_takes_the_job_through_dependency_injection()
    {
        var ctor = typeof(OrchestratorChatService).GetConstructors().Single();
        ctor.GetParameters().Select(p => p.ParameterType).Should().Contain(typeof(IStatusAnswerJob));
    }

    [Test]
    public void The_orchestrator_prompt_tells_the_model_not_to_answer_status_from_memory()
    {
        OrchestratorSession.SystemPrompt.Should().Contain("status-answer job").And.Contain("never answer one yourself");
    }

    [Test]
    public void With_no_customer_dashboard_url_links_stay_rooted_dashboard_paths()
    {
        // Dashboard:Url ships as the ADMIN app's dev port, so it must never become the link base.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Dashboard:Url"] = "http://localhost:3001" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEventRepository>(new InMemoryTenantEventRepository());
        services.AddSingleton(new Mock<ITaskAudienceResolver>().Object);
        services.AddScoped<TaskInboxProjection>();
        services.AddScoped<ChatHistoryProjection>();
        StatusServiceCollectionExtensions.AddStatusAnswerJob(services, config);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<StatusAnswerOptions>>().Value.DashboardBaseUrl
            .Should().BeNull();
    }

    [Test]
    public void The_throttle_is_one_shared_instance_across_requests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEventRepository>(new InMemoryTenantEventRepository());
        services.AddSingleton(new Mock<ITaskAudienceResolver>().Object);
        services.AddScoped<TaskInboxProjection>();
        services.AddScoped<ChatHistoryProjection>();
        StatusServiceCollectionExtensions.AddStatusAnswerJob(services, new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        using var a = provider.CreateScope();
        using var b = provider.CreateScope();
        a.ServiceProvider.GetRequiredService<IStatusAnswerThrottle>()
            .Should().BeSameAs(b.ServiceProvider.GetRequiredService<IStatusAnswerThrottle>());
    }
}
