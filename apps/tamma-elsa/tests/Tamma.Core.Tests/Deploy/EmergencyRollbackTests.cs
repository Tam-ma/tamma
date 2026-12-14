using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Deploy;

namespace Tamma.Core.Tests.Deploy;

[TestFixture]
public class EmergencyRollbackTests
{
    [Test]
    public void ApprovalIsRequired_UnlessTheCallerTurnsItOff_AndTheGateAutomates()
    {
        EmergencyRollback.NeedsApproval(requireApproval: true, gateAutomates: true).Should().BeTrue();
        EmergencyRollback.NeedsApproval(requireApproval: true, gateAutomates: false).Should().BeTrue();
        EmergencyRollback.NeedsApproval(requireApproval: false, gateAutomates: false).Should().BeTrue(
            "turning the approval off alone does nothing while the dial says a person decides");
        EmergencyRollback.NeedsApproval(requireApproval: false, gateAutomates: true).Should().BeFalse();
    }

    [Test]
    public void RequireApproval_DefaultsOn()
    {
        EmergencyRollback.ReadRequireApproval(null).Should().BeTrue();
        EmergencyRollback.ReadRequireApproval("").Should().BeTrue();
        EmergencyRollback.ReadRequireApproval("nope").Should().BeTrue();
        EmergencyRollback.ReadRequireApproval(42).Should().BeTrue();
        EmergencyRollback.ReadRequireApproval(JsonDocument.Parse("null").RootElement).Should().BeTrue();
        EmergencyRollback.ReadRequireApproval(true).Should().BeTrue();
    }

    [Test]
    public void RequireApproval_IsOffOnlyForAnExplicitFalse()
    {
        EmergencyRollback.ReadRequireApproval(false).Should().BeFalse();
        EmergencyRollback.ReadRequireApproval("false").Should().BeFalse();
        EmergencyRollback.ReadRequireApproval(JsonDocument.Parse("false").RootElement).Should().BeFalse();
        EmergencyRollback.ReadRequireApproval(JsonDocument.Parse("\"FALSE\"").RootElement).Should().BeFalse();
    }

    [Test]
    public void AnUnresolvedTarget_IsNoKnownGood_OnlyWhenTheHistoryWasRead()
    {
        EmergencyRollback.StatusForUnresolved(RollbackTarget.OutcomeNoKnownGood).Should().Be(EmergencyRollback.Status.NoKnownGoodRelease);
        EmergencyRollback.StatusForUnresolved(RollbackTarget.OutcomeQueryFailed).Should().Be(EmergencyRollback.Status.Failed);
        EmergencyRollback.StatusForUnresolved(null).Should().Be(EmergencyRollback.Status.Failed);
    }

    [Test]
    public void Statuses_AreDistinct_AndOnlyOneMeansRolledBack()
    {
        EmergencyRollback.Status.All.Should().OnlyHaveUniqueItems();
        EmergencyRollback.Status.All.Should().ContainSingle(s => s == "rolled_back");
        EmergencyRollback.DefinitionId.Should().Be("emergency-rollback");
    }
}
