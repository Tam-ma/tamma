using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Access;
using Tamma.Core.Debugging;

namespace Tamma.Core.Tests.Access;

[TestFixture]
public class AccessFlowsTests
{
    [TestCase("local", DebugAccess.Auto)]
    [TestCase("dev", DebugAccess.Auto)]
    [TestCase("qa", DebugAccess.Ask)]
    [TestCase("staging", DebugAccess.Human)]
    [TestCase("prod", DebugAccess.Human)]
    [TestCase("", DebugAccess.Human)]
    [TestCase("uat", DebugAccess.Human)]
    public void ShellRow_FollowsTheAccessTable_UnlabelledIsProd(string env, DebugAccess expected)
    {
        AccessTable.Shell(env).Should().Be(expected);
        AccessFlows.ServerOpensAlone(env).Should().Be(expected == DebugAccess.Auto);
    }

    [TestCase("local", true)]
    [TestCase("dev", true)]
    [TestCase("qa", true)]
    [TestCase("staging", false)]
    [TestCase("prod", false)]
    [TestCase(null, false)]
    public void WriteShell_IsNeverOfferedOnStagingOrProd(string? env, bool allowed)
    {
        AccessTable.ShellWriteAllowed(env).Should().Be(allowed);
        var refusal = AccessFlows.CheckServerRequest(env, "api-1", "read the disk usage", "write", 15);
        refusal.Should().Be(allowed ? "" : AccessFlows.Refusal.WriteNotAllowed);
    }

    [TestCase("local", DebugAccess.Never)]
    [TestCase("dev", DebugAccess.Never)]
    [TestCase("qa", DebugAccess.Never)]
    [TestCase("staging", DebugAccess.Human)]
    [TestCase("prod", DebugAccess.Human)]
    [TestCase("", DebugAccess.Human)]
    public void UserDataRow_IsNeverAutomatic(string env, DebugAccess expected)
        => AccessTable.UserData(env).Should().Be(expected);

    [Test]
    public void UserData_InLocalDevQa_IsRefused_NoUserDataThere()
    {
        foreach (var env in new[] { "local", "dev", "qa" })
            AccessFlows.CheckUserDataRequest(env, "support ticket 12", "orders table, one account", "read-only", 30)
                .Should().Be(AccessFlows.Refusal.NoUserDataHere);
    }

    [TestCase("", "purpose", "read-only", 10, AccessFlows.Refusal.MissingField)]
    [TestCase("api-1", "", "read-only", 10, AccessFlows.Refusal.MissingField)]
    [TestCase("api-1", "purpose", "root", 10, AccessFlows.Refusal.BadMode)]
    [TestCase("api-1", "purpose", "read-only", 0, AccessFlows.Refusal.BadDuration)]
    [TestCase("api-1", "find mail for jane@example.com", "read-only", 10, AccessFlows.Refusal.UnsafeText)]
    [TestCase("api-1", "check disk", "", 10, "")]
    public void ServerRequest_IsChecked(string host, string purpose, string mode, int minutes, string expected)
        => AccessFlows.CheckServerRequest("staging", host, purpose, mode, minutes).Should().Be(expected);

    [Test]
    public void ServerRequest_HasNoFixedDurationCap()
        => AccessFlows.CheckServerRequest("prod", "api-1", "check disk", "read-only", 600).Should().BeEmpty();

    [TestCase("", "scope", "read-only", 10, AccessFlows.Refusal.MissingField)]
    [TestCase("reason", "", "read-only", 10, AccessFlows.Refusal.MissingField)]
    [TestCase("reason", "scope", "delete", 10, AccessFlows.Refusal.BadMode)]
    [TestCase("reason", "scope", "write", -5, AccessFlows.Refusal.BadDuration)]
    [TestCase("reason", "rows where email = 'a@b.io'", "read-only", 10, AccessFlows.Refusal.UnsafeText)]
    [TestCase("refund a stuck order", "orders, one row by id", "write", 20, "")]
    public void UserDataRequest_IsChecked(string reason, string scope, string mode, int minutes, string expected)
        => AccessFlows.CheckUserDataRequest("prod", reason, scope, mode, minutes).Should().Be(expected);

    [Test]
    public void SecondPerson_OnlyForProd_WhenTheOrgHasMoreThanOne()
    {
        AccessTable.NeedsSecondPerson("prod", 2).Should().BeTrue();
        AccessTable.NeedsSecondPerson("", 3).Should().BeTrue();
        AccessTable.NeedsSecondPerson("prod", 1).Should().BeFalse();
        AccessTable.NeedsSecondPerson("staging", 5).Should().BeFalse();
    }

    [Test]
    public void Decision_SelfApprovalInProd_IsNotAnApproval()
    {
        var me = Guid.NewGuid().ToString();
        AccessFlows.CheckDecision("approve", true, me, me).Should().Be(AccessFlows.Decision.SelfApproval);
        AccessFlows.CheckDecision("approve", true, me, Guid.NewGuid().ToString()).Should().Be(AccessFlows.Decision.Approved);
        AccessFlows.CheckDecision("approve", false, me, me).Should().Be(AccessFlows.Decision.Approved);
        AccessFlows.CheckDecision("approve", true, me.ToUpperInvariant(), me).Should().Be(AccessFlows.Decision.SelfApproval);
    }

    [Test]
    public void Decision_UnknownPeople_FailClosed()
    {
        var me = Guid.NewGuid().ToString();
        // No requester on a second-person request: Tamma cannot tell who asked.
        AccessFlows.CheckDecision("approve", true, "", me).Should().Be(AccessFlows.Decision.UnknownPerson);
        // No approver id (a service key): never an approval.
        AccessFlows.CheckDecision("approve", false, me, "").Should().Be(AccessFlows.Decision.UnknownPerson);
        AccessFlows.CheckDecision("approve", false, me, Guid.Empty.ToString()).Should().Be(AccessFlows.Decision.UnknownPerson);
    }

    [TestCase("reject")]
    [TestCase("")]
    [TestCase(null)]
    [TestCase("yes")]
    public void Decision_AnythingButApprove_IsRejected(string? decision)
        => AccessFlows.CheckDecision(decision, false, "", "").Should().Be(AccessFlows.Decision.Rejected);

    [Test]
    public void Report_IsParsed_AndUnknownPracticesAreDropped()
    {
        var r = AccessFlows.ParseReport("""
            {"session":"opened","closed":true,"mode":"read-only","commands":3,"failedCommands":1,
             "missing":["audit-log","rootkit","AUDIT-LOG"],"summary":"disk at 91%"}
            """)!;
        r.Opened.Should().BeTrue();
        r.Closed.Should().BeTrue();
        r.Commands.Should().Be(3);
        r.FailedCommands.Should().Be(1);
        r.Missing.Should().Equal("audit-log");
        r.Summary.Should().Be("disk at 91%");
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    [TestCase("{\"session\":\"maybe\"}")]
    [TestCase("{\"session\":\"opened\"}")]
    public void Report_Unreadable_IsNull(string? json) => AccessFlows.ParseReport(json).Should().BeNull();

    [Test]
    public void AfterSession_RoutesEveryCase()
    {
        AccessFlows.AfterSession(null, AccessMode.ReadOnly).Should().Be(AccessFlows.Step.Unknown);
        AccessFlows.AfterSession(Report(false, false, missing: "backup"), AccessMode.Write).Should().Be(AccessFlows.Step.Blocked);
        AccessFlows.AfterSession(Report(false, false), AccessMode.ReadOnly).Should().Be(AccessFlows.Step.Failed);
        AccessFlows.AfterSession(Report(true, false), AccessMode.ReadOnly).Should().Be(AccessFlows.Step.CloseFailed);
        AccessFlows.AfterSession(Report(true, true, AccessMode.Write), AccessMode.ReadOnly).Should().Be(AccessFlows.Step.OutOfScope);
        AccessFlows.AfterSession(Report(true, true), AccessMode.ReadOnly).Should().Be(AccessFlows.Step.Done);
        AccessFlows.AfterSession(Report(true, true, AccessMode.ReadOnly), AccessMode.Write).Should().Be(AccessFlows.Step.Done);
    }

    private static AccessReport? Report(bool opened, bool closed, string mode = AccessMode.ReadOnly, string? missing = null)
        => AccessFlows.ParseReport(JsonSerializer.Serialize(new
        {
            session = opened ? "opened" : "not-opened",
            closed,
            mode,
            missing = missing is null ? Array.Empty<string>() : new[] { missing },
        }));

    [Test]
    public void Summary_WithUserData_IsDropped()
    {
        AccessFlows.SafeSummary("refunded 1 order").Should().Be("refunded 1 order");
        AccessFlows.SafeSummary("customer jane@example.com").Should().BeEmpty();
    }

    [Test]
    public void Plans_NameNoTool_AndAskForCountsOnly()
    {
        var server = AccessFlows.ServerPlanJson("prod", "api-1", "disk usage", AccessMode.ReadOnly, 20);
        var data = AccessFlows.UserDataPlanJson("prod", "stuck refund", "orders, one row", AccessMode.Write, 20);
        foreach (var plan in new[] { server, data })
        {
            plan.Should().Contain("access path this project already uses");
            foreach (var tool in new[] { "Teleport", "SSM", "Tailscale", "kubectl", "psql", "ssh " })
                plan.Should().NotContain(tool, "the agent picks the tools");
        }
        server.Should().Contain("read-only: run only commands that change nothing");
        data.Should().Contain("report counts only").And.Contain("recent restorable backup");
        AccessFlows.UserDataPlanJson("prod", "r", "s", AccessMode.ReadOnly, 5).Should().NotContain("backup of the data");
    }

    [Test]
    public void Findings_AreLabelled_AndCarryNoAgentText()
    {
        var finding = AccessFlows.MissingPracticeFindingJson("user data", "prod", "orders", new[] { "backup", "audit-log" }, 7);
        var alert = AccessFlows.AlertIssueJson("server", "staging", "api-1", "req1", AccessFlows.Step.CloseFailed, 7);
        foreach (var json in new[] { finding, alert })
        {
            var item = JsonDocument.Parse(json).RootElement[0];
            item.GetProperty("labels")[0].GetString().Should().Be(AccessFlows.FindingLabel);
            item.GetProperty("body").GetString().Should().Contain("#7");
        }
        finding.Should().Contain("backup").And.Contain("audit logging");
        alert.Should().Contain("req1").And.Contain("not closed");
        // The alert title names the request, never the target, so each alert is its own issue.
        JsonDocument.Parse(alert).RootElement[0].GetProperty("title").GetString()
            .Should().Contain("req1").And.NotContain("api-1");
    }

    [Test]
    public void ApprovalComment_SaysWhoMayApprove_AndHowToAnswer()
    {
        AccessFlows.ApprovalComment("user data", "abc", "prod", "orders", "read-only", 30, "support ticket", true)
            .Should().Contain("other than the person who asked").And.Contain("/api/access/requests/abc/decision");
        AccessFlows.ApprovalComment("server", "abc", "qa", "api-1", "write", 10, "fix config", false)
            .Should().NotContain("other than");
    }

    [Test]
    public void FailureEvents_AreMarkedAsFailures()
    {
        AccessEvents.IsFailure(UserDataAccessEvents.RevokeFailed).Should().BeTrue();
        AccessEvents.IsFailure(ServerAccessEvents.CloseFailed).Should().BeTrue();
        AccessEvents.IsFailure(ServerAccessEvents.Closed).Should().BeFalse();
        AccessEvents.IsFailure(UserDataAccessEvents.Granted).Should().BeFalse();
    }
}
