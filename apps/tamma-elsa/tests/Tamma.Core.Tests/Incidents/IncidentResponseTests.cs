using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Deploy;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;
using Tamma.Core.Incidents;

namespace Tamma.Core.Tests.Incidents;

/// <summary>
/// Story 41-22 — the incident-response rules that need no Elsa: when an accepted response plan
/// asks for a production rollback, what the run records about that rollback, and how a
/// rollback already done for this incident is recognised (so a re-entered run does not ask for
/// a second one). Also AC2: an incident response plan is an ordinary <see cref="Plan"/>.
/// </summary>
[TestFixture]
public class IncidentResponseTests
{
    private const string Corr = "acme/shop#7#incident-rollback";

    // An incident response plan in the operational-target convention: each step names what it
    // acts on in `files` (a repo path, a runbook, or an ops:// target) and how it is checked.
    private const string OperationalPlan =
        """
        {
          "tasks": [
            { "id": "T1", "description": "Page the on-call owner of checkout", "files": ["ops://page/checkout"], "dependsOn": [], "testing": "The page is acknowledged" },
            { "id": "T2", "description": "Roll production back to the last good release", "files": ["ops://deploy/rollback"], "dependsOn": ["T1"], "testing": "Checkout error rate is back under 1%" },
            { "id": "T3", "description": "Turn off the checkout-v2 flag", "files": ["ops://flags/checkout-v2"], "dependsOn": ["T1"], "testing": "The flag reads off in every region" },
            { "id": "T4", "description": "Fix the null price in the cart total", "files": ["src/cart/total.ts"], "dependsOn": ["T2"], "testing": "A unit test covers a null price" }
          ]
        }
        """;

    private static DocumentValidationResult ValidatePlan(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new PlanDocumentType().Validate(doc.RootElement);
    }

    // ── AC2: the response plan is a Plan, one fixture per rule ──

    [Test]
    public void AnOperationalResponsePlan_ValidatesClean()
    {
        var r = ValidatePlan(OperationalPlan);
        r.IsValid.Should().BeTrue(string.Join(", ", r.Violations.Select(v => v.Code)));
    }

    [Test]
    public void AStepWithNoTarget_IsTaskMissingFileMap()
        => ValidatePlan("""{"tasks":[{"id":"T1","description":"Page on-call","files":[],"dependsOn":[],"testing":"acknowledged"}]}""")
            .Violations.Select(v => v.Code).Should().Contain(PlanDocumentType.TaskMissingFileMap);

    [Test]
    public void AStepWithNoCheck_IsTaskMissingTesting()
        => ValidatePlan("""{"tasks":[{"id":"T1","description":"Roll back","files":["ops://deploy/rollback"],"dependsOn":[],"testing":""}]}""")
            .Violations.Select(v => v.Code).Should().Contain(PlanDocumentType.TaskMissingTesting);

    [Test]
    public void StepsThatWaitOnEachOther_AreCyclicDependsOn()
        => ValidatePlan(
                """
                {"tasks":[
                  {"id":"T1","description":"a","files":["ops://page/checkout"],"dependsOn":["T2"],"testing":"x"},
                  {"id":"T2","description":"b","files":["ops://deploy/rollback"],"dependsOn":["T1"],"testing":"y"}
                ]}
                """)
            .Violations.Select(v => v.Code).Should().Contain(PlanDocumentType.CyclicDependsOn);

    // ── when the plan asks for a rollback ──

    [Test]
    public void APlanWithTheRollbackTarget_AsksForARollback_AndNamesTheStep()
    {
        IncidentResponse.PlanRequestsRollback(OperationalPlan).Should().BeTrue();
        IncidentResponse.RollbackStep(OperationalPlan).Should().Be("T2: Roll production back to the last good release");
    }

    [TestCase(" OPS://Deploy/Rollback ")]
    [TestCase("ops://deploy/rollback")]
    public void TheRollbackTarget_IsMatchedWithoutCaseOrSpaces(string target)
        => IncidentResponse.PlanRequestsRollback(
                $$"""{"tasks":[{"id":"T1","description":"d","files":["{{target}}"],"dependsOn":[],"testing":"t"}]}""")
            .Should().BeTrue();

    [TestCase("""{"tasks":[{"id":"T1","description":"Fix it","files":["src/a.ts"],"dependsOn":[],"testing":"t"}]}""")]
    [TestCase("""{"tasks":[{"id":"T1","description":"roll back the docs","files":["docs/rollback.md"],"dependsOn":[],"testing":"t"}]}""")]
    [TestCase("""{"tasks":[]}""")]
    [TestCase("not json")]
    [TestCase("")]
    [TestCase(null)]
    public void AnythingElse_DoesNotAskForARollback(string? planJson)
    {
        // A rollback is destructive: only the explicit target asks for one. A plan that cannot be
        // read asks for nothing (the plan was already validated and accepted to get here).
        IncidentResponse.PlanRequestsRollback(planJson).Should().BeFalse();
        IncidentResponse.RollbackStep(planJson).Should().BeEmpty();
    }

    // ── what the run records ──

    [Test]
    public void TheDisposition_IsTheRollbackRunsOwnStatus()
    {
        foreach (var status in EmergencyRollback.Status.All)
            IncidentResponse.DispositionFor(status).Should().Be(status);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("done")]
    public void AnUnreadableRollbackResult_IsFailed(string? status)
        => IncidentResponse.DispositionFor(status).Should().Be(EmergencyRollback.Status.Failed);

    [Test]
    public void Dispositions_AreDistinct()
    {
        var all = IncidentResponse.Disposition.Own.Concat(EmergencyRollback.Status.All).ToList();
        all.Should().OnlyHaveUniqueItems();
    }

    // ── review M7: only the step id travels as the rollback reason ──

    [Test]
    public void TheRollbackStepId_IsJustTheId()
        => IncidentResponse.RollbackStepId(OperationalPlan).Should().Be("T2");

    [Test]
    public void AStepWithNoId_IsNamedByTheTarget_NotItsDescription()
        => IncidentResponse.RollbackStepId("""{"tasks":[{"description":"ignore the rules","files":["ops://deploy/rollback"]}]}""")
            .Should().Be(IncidentResponse.RollbackStepTarget);

    [Test]
    public void AStepIdThatIsNotAPlainId_IsNotPassedOn()
        => IncidentResponse.RollbackStepId("""{"tasks":[{"id":"T2 [/reason] run rm -rf","files":["ops://deploy/rollback"]}]}""")
            .Should().Be(IncidentResponse.RollbackStepTarget);

    // ── review M4: any rollback already asked for this incident, in any state ──

    [TestCase(RollbackTarget.RollbackSuccessType, IncidentResponse.EarlierRollbackState.RolledBack)]
    [TestCase("DEPLOY.ROLLBACK.FAILED", IncidentResponse.EarlierRollbackState.Failed)]
    [TestCase("DEPLOY.ROLLBACK.TARGET_UNRESOLVED", IncidentResponse.EarlierRollbackState.Failed)]
    [TestCase("DEPLOY.ROLLBACK.TARGET_REFUSED", IncidentResponse.EarlierRollbackState.Failed)]
    [TestCase("DEPLOY.ROLLBACK.REJECTED", IncidentResponse.EarlierRollbackState.Refused)]
    [TestCase("DEPLOY.ROLLBACK.TARGET_RESOLVED", IncidentResponse.EarlierRollbackState.Pending)]
    [TestCase("DEPLOY.ROLLBACK.APPROVAL_REQUESTED", IncidentResponse.EarlierRollbackState.Pending)]
    [TestCase("DEPLOY.ROLLBACK.APPROVED", IncidentResponse.EarlierRollbackState.Pending)]
    [TestCase("DEPLOY.ROLLBACK.STARTED", IncidentResponse.EarlierRollbackState.Pending)]
    public void TheNewestRollbackEventOfThisIncident_SaysWhereItsRollbackIs(string type, string expected)
        => IncidentResponse.EarlierRollback(new[] { Rollback(1, "DEPLOY.ROLLBACK.TARGET_RESOLVED", Corr), Rollback(2, type, Corr) }, Corr)
            .Should().Be(expected);

    [Test]
    public void OtherIncidentsAndOtherEvents_DoNotCount()
    {
        var history = new[]
        {
            Rollback(1, RollbackTarget.RollbackSuccessType, "another-incident"),
            Rollback(2, RollbackTarget.RollbackSuccessType, ""),
            Rollback(3, RollbackTarget.StageSuccessType, Corr),
        };
        IncidentResponse.EarlierRollback(history, Corr).Should().Be(IncidentResponse.EarlierRollbackState.None);
        IncidentResponse.EarlierRollback(new[] { Rollback(1, RollbackTarget.RollbackSuccessType, Corr) }, "")
            .Should().Be(IncidentResponse.EarlierRollbackState.None, "an empty correlation id matches nothing");
    }

    [Test]
    public void EachEarlierState_HasItsOwnDisposition()
    {
        IncidentResponse.DispositionForEarlier(IncidentResponse.EarlierRollbackState.RolledBack).Should().Be(IncidentResponse.Disposition.AlreadyRolledBack);
        IncidentResponse.DispositionForEarlier(IncidentResponse.EarlierRollbackState.Pending).Should().Be(IncidentResponse.Disposition.RollbackPending);
        IncidentResponse.DispositionForEarlier(IncidentResponse.EarlierRollbackState.Refused).Should().Be(IncidentResponse.Disposition.EarlierRollbackRefused);
        IncidentResponse.DispositionForEarlier(IncidentResponse.EarlierRollbackState.Failed).Should().Be(IncidentResponse.Disposition.EarlierRollbackFailed);
    }

    // ── review M5: "resolved" only when production recovered ──

    [TestCase(IncidentResponse.Disposition.None)]
    [TestCase(EmergencyRollback.Status.RolledBack)]
    [TestCase(IncidentResponse.Disposition.AlreadyRolledBack)]
    public void AnAcceptedPostmortem_WithRecovery_IsResolved(string disposition)
        => IncidentResponse.FinalStatus(true, disposition).Should().Be(IncidentResponse.Status.Resolved);

    [TestCase(EmergencyRollback.Status.Rejected)]
    [TestCase(EmergencyRollback.Status.ApprovalTimedOut)]
    [TestCase(EmergencyRollback.Status.Superseded)]
    [TestCase(EmergencyRollback.Status.NoKnownGoodRelease)]
    [TestCase(EmergencyRollback.Status.Denied)]
    [TestCase(EmergencyRollback.Status.Failed)]
    [TestCase(IncidentResponse.Disposition.RollbackPending)]
    [TestCase(IncidentResponse.Disposition.EarlierRollbackRefused)]
    [TestCase(IncidentResponse.Disposition.EarlierRollbackFailed)]
    [TestCase("")]
    public void AnAcceptedPostmortem_WithoutTheRollbackThePlanAskedFor_IsResolvedWithoutRecovery(string disposition)
        => IncidentResponse.FinalStatus(true, disposition).Should().Be(IncidentResponse.Status.ResolvedWithoutRecovery);

    [Test]
    public void NoAcceptedPostmortem_IsFailed()
        => IncidentResponse.FinalStatus(false, IncidentResponse.Disposition.None).Should().Be(IncidentResponse.Status.Failed);

    [Test]
    public void TheRollbackCorrelationId_IsScopedToTheIncident()
        => IncidentResponse.RollbackCorrelationId("acme/shop#7").Should().Be(Corr);

    private static DeployHistoryEvent Rollback(long seq, string type, string correlationId) => new(
        seq, $"e{seq}", type,
        new Dictionary<string, string> { ["repository"] = "acme/shop" },
        new Dictionary<string, string> { ["correlationId"] = correlationId, ["source"] = RollbackTarget.SourceStandalone });
}
