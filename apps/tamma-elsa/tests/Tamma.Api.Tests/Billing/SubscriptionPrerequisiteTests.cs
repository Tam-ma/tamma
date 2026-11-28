using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Billing;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Billing;

[TestFixture]
public class SubscriptionPrerequisiteTests
{
    [Test]
    public async Task Checkout_Without_Customer_Fails_Without_Calling_Stripe()
    {
        var h = SubscriptionHarness.Create(nameof(Checkout_Without_Customer_Fails_Without_Calling_Stripe));
        var tenantId = Guid.NewGuid();
        h.SeedCatalog("team", "price_team");

        var act = async () => await h.Service.CreateCheckoutSessionAsync(tenantId, "team", null, null);

        (await act.Should().ThrowAsync<Tamma.Core.TammaError>())
            .Which.Code.Should().Be(SubscriptionService.NoCustomerCode);
        h.Factory.Verify(f => f.CreateAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Mutation_Without_Active_Subscription_Fails_Without_Calling_Stripe()
    {
        var h = SubscriptionHarness.Create(nameof(Mutation_Without_Active_Subscription_Fails_Without_Calling_Stripe));
        var tenantId = Guid.NewGuid();

        var act = async () => await h.Service.CancelAsync(tenantId, atPeriodEnd: false);

        (await act.Should().ThrowAsync<Tamma.Core.TammaError>())
            .Which.Code.Should().Be(SubscriptionService.NoActiveSubscriptionCode);
        h.Factory.Verify(f => f.CreateAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Checkout_Without_Stripe_Price_Fails_Without_Calling_Stripe()
    {
        var h = SubscriptionHarness.Create(nameof(Checkout_Without_Stripe_Price_Fails_Without_Calling_Stripe));
        var tenantId = Guid.NewGuid();
        h.SeedCustomer(tenantId);
        h.Catalog.Setup(c => c.GetBySlugAsync("team", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BillingPlanPrice
            {
                Id = Guid.NewGuid(),
                PlanSlug = "team",
                StripeProductId = "prod_team",
                StripePriceId = null,
            });

        var act = async () => await h.Service.CreateCheckoutSessionAsync(tenantId, "team", null, null);

        (await act.Should().ThrowAsync<Tamma.Core.TammaError>())
            .Which.Code.Should().Be("BILLING.CATALOG.NO_PRICE");
        h.Factory.Verify(f => f.CreateAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Get_Without_Subscription_Returns_Free_Default()
    {
        var h = SubscriptionHarness.Create(nameof(Get_Without_Subscription_Returns_Free_Default));

        var projection = await h.Service.GetAsync(Guid.NewGuid());

        projection.PlanSlug.Should().Be("free");
        projection.Status.Should().Be("active");
        projection.Seats.Should().Be(1);
    }
}
