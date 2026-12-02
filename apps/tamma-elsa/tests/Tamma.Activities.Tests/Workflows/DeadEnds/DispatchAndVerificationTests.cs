using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// No synthetic evidence and no silent dispatch failures: missing intake configuration is a
/// failure (not invented candidates), detached children report scheduled / failed-to-start
/// with stable keys.
/// </summary>
[TestFixture]
public class DispatchAndVerificationTests
{
    // ── Intake configuration ──────────────────────────────────────────

    [Test]
    public void MissingIntakeConfiguration_IsAnError_NotInventedCandidates()
    {
        SelectWorkItemActivity.IntakeNotConfiguredError(hasEndpoint: false, hasClient: true).Should().NotBeNull();
        SelectWorkItemActivity.IntakeNotConfiguredError(hasEndpoint: true, hasClient: false).Should().NotBeNull();
        SelectWorkItemActivity.IntakeNotConfiguredError(hasEndpoint: true, hasClient: true).Should().BeNull();
    }

    // ── Detached dispatch ─────────────────────────────────────────────

    [Test]
    public void CycleKey_IsStableForAWorkItem_AndDistinctAcrossItemsAndTenants()
    {
        var t = Guid.NewGuid();
        DetachedDispatch.CycleKey(t, "Acme/Widgets", 7).Should().Be(DetachedDispatch.CycleKey(t, "acme/widgets", 7));
        DetachedDispatch.CycleKey(t, "acme/widgets", 7).Should().NotBe(DetachedDispatch.CycleKey(t, "acme/widgets", 8));
        DetachedDispatch.CycleKey(t, "acme/widgets", 7).Should().NotBe(DetachedDispatch.CycleKey(Guid.NewGuid(), "acme/widgets", 7));
    }
}
