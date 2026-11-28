using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Extensions;
using Tamma.Api.Services.Billing;
using Tamma.Data;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Billing;

[TestFixture]
public class BillingPrerequisiteTests
{
    [TestCase("Tamma.Api.Services.Billing.NullBillingProvider")]
    [TestCase("Tamma.Api.Services.Billing.NullBillingModeTagger")]
    [TestCase("Tamma.Api.Services.Billing.NullQuotaService")]
    public void Production_Assembly_Does_Not_Contain_Billing_Or_Quota_Shims(string typeName)
    {
        typeof(StripeBillingProvider).Assembly.GetType(typeName, throwOnError: false)
            .Should().BeNull();
    }

    [Test]
    public void Missing_Billing_And_Invoice_Registrations_Fail_Explicitly()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var billing = () => services.GetRequiredService<IBillingProvider>();
        var invoices = () => services.GetRequiredService<IInvoiceService>();

        billing.Should().Throw<InvalidOperationException>().WithMessage("*IBillingProvider*");
        invoices.Should().Throw<InvalidOperationException>().WithMessage("*IInvoiceService*");
    }

    [Test]
    public void Quota_Resolution_Without_Tenant_DbFactory_Fails_Explicitly()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<ControlPlaneDbContext>(
            o => o.UseInMemoryDatabase($"quota-prerequisite-{Guid.NewGuid():N}"));
        services.AddScoped(sp =>
            sp.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>().CreateDbContext());
        services.AddScoped(_ => Moq.Mock.Of<IEventRepository>());
        services.AddTammaQuota(configuration);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var resolve = () => scope.ServiceProvider.GetRequiredService<IQuotaService>();

        resolve.Should().Throw<InvalidOperationException>().WithMessage("*ITenantDbContextFactory*");
    }
}
