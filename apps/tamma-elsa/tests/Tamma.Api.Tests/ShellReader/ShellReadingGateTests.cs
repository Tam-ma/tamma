using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Actions.ShellReader;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Tests.ShellReader;

/// <summary>
/// A shell reader's reading only raises a shell call: at or below the shell's level nothing
/// changes; above it the call is the reading's action at the reading's level, and Desktop's 101
/// (or a reader that failed) is a person's at every dial, 100 included.
/// </summary>
[TestFixture]
public sealed class ShellReadingGateTests
{
    private const int ShellLevel = 50;

    /// <summary>Every action at <see cref="ShellLevel"/> for the tenant, except where named.</summary>
    private static CatalogDefaultToolLoopAutonomyGate Gate(int dial, Dictionary<string, int>? levels = null) =>
        new(dial, d => levels is not null && levels.TryGetValue(d.Key.ToWire(), out var l) ? l : ShellLevel);

    private static ShellReading Reading(string action, int level) =>
        new(action, level, new[] { new ShellReadPart("cat", null, action, level, "map", null, null) }, null, null);

    private static ToolLoopGateDecision Shell(CatalogDefaultToolLoopAutonomyGate gate, int dial) =>
        gate.Evaluate("Bash", """{"command":"cat x"}""", dial);

    [Test]
    public void AReadingAtOrBelowTheShell_ChangesNothing()
    {
        var gate = Gate(75);
        var shell = Shell(gate, 75);

        ShellReadingGate.Apply(gate, shell, Reading("fs.read", 5), 75).Should().BeSameAs(shell);
        ShellReadingGate.Apply(gate, shell, Reading("shell.run", ShellLevel), 75).Should().BeSameAs(shell);
    }

    [Test]
    public void AReadingAboveTheShell_IsTheReadingsActionAtItsLevel()
    {
        var gate = Gate(80);

        var outside = ShellReadingGate.Apply(gate, Shell(gate, 80), Reading("fs.read.outside", 90), 80);

        outside.Should().BeEquivalentTo(new
        {
            Outcome = ToolLoopGateOutcome.Denied,
            ActionKey = (ActionKey?)new ActionKey(ActionNamespace.Effect, "fs.read.outside"),
            MinAutonomy = (int?)90,
            Reason = AutonomyGateEvaluator.ReasonBelowMinAutonomy,
        });
        ShellReadingGate.Apply(gate, Shell(gate, 95), Reading("fs.read.outside", 90), 95).IsDenied.Should().BeFalse("the dial is above it");
    }

    [Test]
    public void Desktops101_IsAPersons_EvenAtTheTopOfTheDial()
    {
        var gate = Gate(AutonomyDial.Max);

        var opaque = ShellReadingGate.Apply(gate, Shell(gate, AutonomyDial.Max), Reading("shell.opaque", 101), AutonomyDial.Max);

        opaque.IsDenied.Should().BeTrue();
        opaque.MinAutonomy.Should().Be(AutonomyDial.AlwaysHuman);
        opaque.Reason.Should().Be(AutonomyGateEvaluator.ReasonAlwaysHuman);
        opaque.ActionKey!.Value.ToWire().Should().Be("effect:shell.opaque");
    }

    [Test]
    public void AReaderThatFailed_IsShellOpaque_APersons()
    {
        var gate = Gate(AutonomyDial.Max);

        var failed = ShellReadingGate.Apply(gate, Shell(gate, AutonomyDial.Max), ShellReading.Failed("timeout"), AutonomyDial.Max);

        failed.ActionKey!.Value.ToWire().Should().Be("effect:shell.opaque");
        failed.Reason.Should().Be(AutonomyGateEvaluator.ReasonAlwaysHuman);
    }

    [TestCase("shell.invalid", "effect:shell.invalid")]
    [TestCase("shell.oversize", "effect:shell.oversize")]
    [TestCase("unknown", "effect:shell.opaque")]
    [TestCase("fs.read.secrets", "effect:secret.read")]
    [TestCase("git.push.force", "effect:shell.run")]
    public void EachReaderActionMapsToACatalogAction(string readerAction, string expected)
    {
        var gate = Gate(70);

        ShellReadingGate.Apply(gate, Shell(gate, 70), Reading(readerAction, 95), 70).ActionKey!.Value.ToWire().Should().Be(expected);
    }

    [Test]
    public void ATenantLevelAboveTheReading_RaisesItFurther_NeverLowers()
    {
        var gate = Gate(92, new Dictionary<string, int> { ["effect:fs.read.outside"] = 95 });

        var decision = ShellReadingGate.Apply(gate, Shell(gate, 92), Reading("fs.read.outside", 90), 92);

        decision.MinAutonomy.Should().Be(95);
        decision.IsDenied.Should().BeTrue();
    }

    [Test]
    public void APolicyRefusalOfTheShell_IsNeverTurnedIntoAnythingElse()
    {
        var gate = Gate(70);
        var refused = new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, new ActionKey(ActionNamespace.Tool, "shell_execute"), 50, 70,
            AutonomyGateEvaluator.ReasonDisabled);

        ShellReadingGate.Apply(gate, refused, Reading("shell.opaque", 101), 70).Should().BeSameAs(refused);
    }
}
