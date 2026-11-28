using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Tamma.Api.Extensions;
using Tamma.Api.Services.Billing;
using Tamma.Api.Services.Billing.Tasks;
using Tamma.Api.Services.PlatformTasks;
using Tamma.Api.Services.Secrets.Stopgap;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Billing;

[TestFixture]
public class AddTammaBillingTests
{
    private sealed class FakeHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tamma.Api";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static ServiceProvider BuildProvider()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment());

        services.AddDbContextFactory<ControlPlaneDbContext>(
            o => o.UseInMemoryDatabase($"billing-di-{Guid.NewGuid():N}"));
        services.AddScoped(sp =>
            sp.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>().CreateDbContext());
        services.AddScoped(_ => Moq.Mock.Of<IEventRepository>());
        services.AddScoped(_ => Moq.Mock.Of<IRuntimeSecretResolver>());
        services.AddScoped(_ => Moq.Mock.Of<ITenantMembershipRepository>());
        services.AddScoped(_ => Moq.Mock.Of<ITenantDbContextFactory>());
        services.AddPlatformTaskWorker(configuration);

        services.AddTammaBilling(configuration);
        services.AddBillingModeTagging(configuration);
        services.AddTammaQuota(configuration);
        return services.BuildServiceProvider();
    }

    [Test]
    public void Production_Graph_Resolves_Real_Billing_Metering_Quota_And_Invoice_Services()
    {
        using var sp = BuildProvider();
        using var scope = sp.CreateScope();
        var services = scope.ServiceProvider;

        services.GetRequiredService<IBillingProvider>().Should().BeOfType<StripeBillingProvider>();
        services.GetRequiredService<IBillingModeTagger>().Should().BeOfType<BillingModeTagger>();
        services.GetRequiredService<IQuotaService>().Should().BeOfType<QuotaService>();
        services.GetRequiredService<IInvoiceService>().Should().BeOfType<InvoiceService>();
        services.GetRequiredService<ISubscriptionService>().Should().BeOfType<SubscriptionService>();
    }

    [Test]
    public void Retry_Handler_Is_Registered()
    {
        using var sp = BuildProvider();
        using var scope = sp.CreateScope();

        scope.ServiceProvider.GetServices<IPlatformTaskHandler>()
            .Should().Contain(h => h is CreateBillingCustomerTaskHandler);
    }

    [Test]
    public void Catalog_And_Factory_Are_Registered()
    {
        using var sp = BuildProvider();
        using var scope = sp.CreateScope();

        scope.ServiceProvider.GetService<IBillingCatalog>().Should().NotBeNull();
        scope.ServiceProvider.GetService<IStripeServicesFactory>().Should().NotBeNull();
    }
}
