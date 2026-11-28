using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Deployment;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// Unit coverage for <see cref="DeploymentMode.Resolve"/> — the shared, pure
/// single-vs-SaaS resolver the engine layer uses to thread a real <c>mode</c> into
/// the deployment pipeline's production-approval gate (IMPORTANT fix, 2026-06-22).
///
/// <para>The load-bearing guarantee: SaaS/business resolves to <c>"business"</c>
/// (gate ON) and an absent/unknown mode FAILS SAFE to <c>"business"</c> — never a
/// silent <c>"dev"</c> that would skip the human gate and auto-deploy to prod.</para>
/// </summary>
[TestFixture]
public class DeploymentModeTests
{
    // ── Explicit workflow input ──────────────────────────────────

    [TestCase("saas")]
    [TestCase("SaaS")]
    [TestCase("  saas  ")]
    [TestCase("business")]
    public void Resolve_ExplicitSaaSOrBusiness_IsBusiness(string explicitMode)
    {
        DeploymentMode.Resolve(explicitMode).Should().Be(DeploymentMode.Business);
    }

    [TestCase("single-user")]
    [TestCase("singleuser")]
    [TestCase("single_user")]
    [TestCase("dev")]
    [TestCase("DEV")]
    public void Resolve_ExplicitSingleUser_IsDev(string explicitMode)
    {
        DeploymentMode.Resolve(explicitMode).Should().Be(DeploymentMode.Dev);
    }


    // ── Fail-safe: unknown explicit mode REQUIRES approval ─────────────────

    [TestCase("prod")]
    [TestCase("enterprise")]
    [TestCase("xyz")]
    public void Resolve_UnknownExplicitMode_FailsSafeToBusiness_NotDev(string bad)
    {
        DeploymentMode.Resolve(bad).Should().Be(DeploymentMode.Business,
            "an unrecognised explicit mode must REQUIRE approval (fail-safe) — never a silent prod auto-deploy");
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void AbsentInputDefaultsToBusiness(string? input) =>
        DeploymentMode.Resolve(input).Should().Be(DeploymentMode.Business);

    // ── Gate semantics: business → the pipeline gate engages ───────────────

    [Test]
    public void BusinessToken_MatchesPipelineGateCondition()
    {
        // The pipeline's ProdApprovalNeeded gate fires on mode == "business"
        // (case-insensitive). The resolver's Business token must equal that literal.
        DeploymentMode.Business.Should().Be("business",
            "the resolved SaaS token must equal the pipeline gate's 'business' literal so the gate engages");
    }
}
