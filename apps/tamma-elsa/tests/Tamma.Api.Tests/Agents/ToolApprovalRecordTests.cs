using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Agents;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Activities.ToolExecution;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Policy;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Agents;

/// <summary>
/// An approval request is recorded with what was asked and why, and its answer is joined to
/// it with the delay (ported from Tamma Desktop's run timing, tamma-desktop #552). Before this,
/// a denied tool call minted a pending authorization whose only reason was the fixed text
/// "tool-loop autonomy-gate denial (Seam B)", with the action's threshold stored as "the dial
/// position at request time", and nothing recorded which command, step or role asked, or why
/// the gate said no.
/// </summary>
[TestFixture]
public class ToolApprovalRecordTests
{
    private const string Model = "claude-sonnet-4-20250514";
    private const string Password = "hunter2-not-real";
    private const string DbSecret = "s3cret-not-real";

    private static readonly string Command =
        $"PGPASSWORD={Password} psql postgres://app:{DbSecret}@db.internal/app -c 'select 1'";

    [Test]
    public async Task ADeniedToolCall_RecordsTheAsk_WithTheRedactedCommand_TheRealReason_TheDial_TheStepAndTheRole()
    {
        var ledger = new CapturingLedger();
        var events = new RecordingEventRepository();
        var runner = NewRunner(
            new SequencedHandler(
                ToolUse(("tc-1", "shell_execute", JsonSerializer.Serialize(new { command = Command }))),
                EndTurn("done")),
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"),
            new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(ledger, new FixedPrincipalResolver(TenantId, null)));

        await runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        var ask = ledger.Requests.Should().ContainSingle().Subject;
        ask.AutonomyLevelAtRequest.Should().Be(70, "the field is the dial position at request time, not the action's threshold");
        ask.Reason.Should().Contain("below-min-autonomy")
            .And.Contain("shell_execute")
            .And.Contain("developer")
            .And.Contain("turn 1")
            .And.Contain("needs 85")
            .And.Contain("psql");
        ask.Reason.Should().NotContain(Password).And.NotContain(DbSecret);

        var requested = events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.ApprovalRequestedType).Subject;
        requested.Tags.Should().Contain(ledger.Row.Id.ToString()).And.Contain("corr-approval").And.Contain("developer");
        requested.Data.Should().Contain("below-min-autonomy").And.Contain("\"dial\":70").And.Contain("\"minAutonomy\":85")
            .And.Contain("\"turn\":1").And.Contain("psql")
            .And.Contain("\"rule\":\"above_dial\"").And.Contain("\"to\":\"person\"");
        (requested.Data + requested.Tags).Should().NotContain(Password).And.NotContain(DbSecret);
    }

    // Routing (tamma-desktop #578, SaaS shape decided by the parent Orchestrator on
    // 2026-12-06): every SaaS denial goes to a person, by rule, with no model call.
    [TestCase("below-min-autonomy", "above_dial")]
    [TestCase("always-human", "always_ask")]
    [TestCase("policy-snapshot-unavailable", "policy_unavailable")]
    [TestCase("unknown-tool", "unknown_tool")]
    public void EveryDenialReason_HasARoutingRule_ToAPerson(string gateReason, string rule)
    {
        var routing = ToolApprovalAsk.Route(gateReason);
        routing.To.Should().Be("person");
        routing.Rule.Should().Be(rule);
    }

    [Test]
    public async Task AnUnknownTool_IsAskedOfAPerson_WithItsName_AndTheUnknownToolRule()
    {
        var ledger = new CapturingLedger();
        var events = new RecordingEventRepository();
        var runner = NewRunner(
            new SequencedHandler(ToolUse(("tc-1", "frobnicate_the_widget", "{}")), EndTurn("done")),
            new CatalogDefaultToolLoopAutonomyGate(),
            new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(ledger, new FixedPrincipalResolver(TenantId, null)));

        await runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        ledger.Targets.Should().ContainSingle().Which.Should().Be("tool:frobnicate_the_widget");
        ledger.ConsumeCalls.Should().Be(0, "a grant can never make a tool with no executor run");
        var requested = events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.ApprovalRequestedType).Subject;
        requested.Data.Should().Contain("\"rule\":\"unknown_tool\"").And.Contain("\"to\":\"person\"")
            .And.Contain("frobnicate_the_widget");
    }

    [Test]
    public async Task AWriteToASecretFile_IsRefused_WithNoGrantLookup_AndNoAskToAPerson()
    {
        // Port of tamma-desktop #1021: one floor, at the top of the dial too.
        var ledger = new CapturingLedger();
        var events = new RecordingEventRepository();
        var runner = NewRunner(
            new SequencedHandler(
                ToolUse(("tc-1", "file_write", JsonSerializer.Serialize(new { path = ".env", content = "X=made-up" }))),
                EndTurn("done")),
            new CatalogDefaultToolLoopAutonomyGate(),
            new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(ledger, new FixedPrincipalResolver(TenantId, null)));

        await runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        ledger.Targets.Should().BeEmpty("no person is asked: a yes could not let it run");
        ledger.ConsumeCalls.Should().Be(0, "no grant covers a secret-file write");
        events.Appended.Should().NotContain(e => e.Type == ActionGateEventsService.ApprovalRequestedType);
    }

    [Test]
    public async Task TheAskEvent_CarriesTheTenant_AndIsWrittenOncePerPendingAuthorization()
    {
        var ledger = new CapturingLedger();
        var events = new RecordingEventRepository();
        var shell = ToolUse(("tc-1", "shell_execute", JsonSerializer.Serialize(new { command = Command })));
        var again = ToolUse(("tc-2", "shell_execute", JsonSerializer.Serialize(new { command = "psql -c 'select 2'" })));
        var runner = NewRunner(
            new SequencedHandler(shell, again, EndTurn("done")),
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"),
            new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(ledger, new FixedPrincipalResolver(TenantId, null)));

        await runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        ledger.Requests.Should().HaveCount(2, "each denied call still reaches the idempotent ledger");
        var requested = events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.ApprovalRequestedType,
            "a second denied call in the same run joins the same pending authorization").Subject;
        requested.TenantId.Should().Be(TenantId);
    }

    [Test]
    public async Task WhenTheLedgerIsDown_TheAskIsStillRecorded_WithoutAnAuthorizationId()
    {
        var ledger = new CapturingLedger { ThrowOnRequest = true };
        var events = new RecordingEventRepository();
        var runner = NewRunner(
            new SequencedHandler(
                ToolUse(("tc-1", "shell_execute", JsonSerializer.Serialize(new { command = Command }))),
                EndTurn("done")),
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"),
            new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(ledger, new FixedPrincipalResolver(TenantId, null)));

        await runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        var requested = events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.ApprovalRequestedType).Subject;
        requested.TenantId.Should().Be(TenantId);
        requested.Tags.Should().NotContain("authorizationId");
        requested.Data.Should().Contain("psql").And.Contain("\"turn\":1").And.NotContain(Password);
    }

    [Test]
    public void ALongCommand_IsCut_AndTheReasonFitsTheColumn()
    {
        var shown = ToolApprovalAsk.ShownCommand("shell_execute",
            JsonSerializer.Serialize(new { command = "echo " + new string('a', 3000) }));
        shown.Length.Should().BeLessOrEqualTo(ToolApprovalAsk.MaxShownLength + 1);

        var ask = new ToolApprovalAsk("tool:shell_execute", "corr", 70, 85, "below-min-autonomy",
            "shell_execute", shown, new string('r', 900), 1);
        ask.Reason.Length.Should().BeLessOrEqualTo(ToolApprovalAsk.MaxReasonLength);
    }

    [Test]
    public void AHugeCommand_IsNotShown()
        => ToolApprovalAsk.ShownCommand("shell_execute",
                JsonSerializer.Serialize(new { command = "PGPASSWORD=" + Password + " " + new string('a', 20_000) }))
            .Should().NotContain(Password).And.StartWith("shell_execute");

    [TestCase("curl -u admin:" + Password + " https://example.com/api")]
    [TestCase("mysql -uroot -p" + Password + " app")]
    [TestCase("tool login --password=" + Password)]
    [TestCase("tool login --password " + Password)]
    [TestCase("curl -H 'Authorization: Bearer " + Password + "' https://example.com")]
    [TestCase("PGPASSWORD=" + Password + " psql app")]
    // Shapes the review of #644 found leaking.
    [TestCase("curl -u \"admin:" + Password + "\" https://x")]
    [TestCase("curl -u 'admin:" + Password + "' https://x")]
    [TestCase("curl -uadmin:" + Password + " https://x")]
    [TestCase("docker login -u me -p " + Password)]
    [TestCase("sshpass -p " + Password + " ssh host")]
    [TestCase("redis-cli --url redis://:" + Password + "@h:6379")]
    [TestCase("REDIS_URL=redis://:" + Password + "@h ./run")]
    [TestCase("tool --db-password " + Password)]
    [TestCase("tool --client-secret=" + Password)]
    [TestCase("npm config set //registry.npmjs.org/:_authToken " + Password)]
    [TestCase("aws configure set aws_secret_access_key " + Password)]
    [TestCase("cat <<\\EOF > a\nDB=" + Password + "\nEOF")]
    [TestCase("cat <<'END-DATA' > a\nDB=" + Password + "\nEND-DATA")]
    [TestCase("curl -H 'Cookie: session=" + Password + "' https://x")]
    [TestCase("vault login " + Password)]
    [TestCase("echo " + Password + " | sudo -S apt-get update")]
    [TestCase("echo " + Password + " | docker login -u me --password-stdin")]
    [TestCase("psql postgres://u:pa@" + Password + "@h/db")]
    [TestCase("PASSWORD=ab'" + Password + " ./run")]
    [TestCase("cat <<EOF > .env\nDB_PASSWORD=" + Password + "\nEOF")]
    [TestCase("psql 'host=db user=app password=" + Password + "' -c 'select 1'")]
    [TestCase("dotnet run -- \"Host=db;Password=" + Password + ";Database=app\"")]
    public void TheShownCommand_HidesSecretsByTheirShape(string command)
        => ToolApprovalAsk.ShownCommand("shell_execute", JsonSerializer.Serialize(new { command }))
            .Should().NotContain(Password);

    [Test]
    public void TheShownCommand_KeepsTheRestOfTheCommand_AroundAHiddenPassword()
        => ToolApprovalAsk.ShownCommand("shell_execute", JsonSerializer.Serialize(new { command = Command }))
            .Should().Contain("psql").And.Contain("select 1").And.NotContain(Password).And.NotContain(DbSecret);

    [Test]
    public void TheShownCommand_KeepsWhatWasRun()
        => ToolApprovalAsk.ShownCommand("shell_execute", JsonSerializer.Serialize(new { command = "npm test -- --watch=false" }))
            .Should().Be("npm test -- --watch=false");

    [Test]
    public void AToolWithoutACommand_ShowsItsName()
        => ToolApprovalAsk.ShownCommand("mcp__server__tool", "{\"token\":\"" + Password + "\"}")
            .Should().Be("mcp__server__tool");

    [Test]
    public async Task TheAnswer_IsJoinedToTheAsk_WithWhoAnsweredAndTheDelay()
    {
        var requestedAt = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        var row = new ActionAuthorization
        {
            Id = Guid.NewGuid(), TenantId = TenantId, CorrelationId = "corr-approval",
            TargetKind = "action", TargetKey = "tool:shell_execute", State = "granted",
            RequestedAtUtc = requestedAt, DecidedAtUtc = requestedAt.AddSeconds(42),
            Scope = "correlation-standing",
        };
        var ledger = new CapturingLedger { Decided = row };
        var events = new RecordingEventRepository();
        var actor = Guid.NewGuid();
        var caller = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, actor.ToString()) }, "test"));

        var result = await ActionAuthorizationEndpoints.Decide(
            row.Id, new DecideAuthorizationRequest("granted"), ledger,
            new FixedPrincipalResolver(TenantId, null), new ActionGateEventsService(events), caller, CancellationToken.None);

        result.Should().NotBeNull();
        var decided = events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.AuthorizationDecidedType).Subject;
        decided.Tags.Should().Contain(row.Id.ToString()).And.Contain("corr-approval").And.Contain(actor.ToString());
        decided.Data.Should().Contain("\"outcome\":\"granted\"").And.Contain("\"delayMs\":42000");
    }

    // ── Remembered answers (port of tamma-desktop #581) ────────────────────

    private static string NpmTest(string n) => JsonSerializer.Serialize(new { command = $"npm test | tail -n {n}" });

    private async Task<(CapturingLedger Ledger, RecordingEventRepository Events, FakeMemory Memory, RecordingTool Tool)> RunWithMemory(
        FakeMemory memory, IToolLoopAutonomyGate gate, string argsJson)
    {
        var ledger = new CapturingLedger();
        var events = new RecordingEventRepository();
        var tool = new RecordingTool("shell_execute");
        var runner = NewRunner(
            new SequencedHandler(ToolUse(("tc-1", "shell_execute", argsJson)), EndTurn("done")),
            gate, new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(ledger, new FixedPrincipalResolver(TenantId, null), memory: memory),
            tool);
        await runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);
        return (ledger, events, memory, tool);
    }

    [Test]
    public async Task ARememberedAllow_RunsTheCall_WithoutAskingAgain_AndRecordsWhy()
    {
        var key = ApprovalShape.For("tool:shell_execute", "shell_execute", NpmTest("20"), "below-min-autonomy").Key!;
        var memory = new FakeMemory { Entry = Entry(key, "allow") };

        var (ledger, events, _, tool) = await RunWithMemory(memory,
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"), NpmTest("5"));

        tool.Calls.Should().Be(1, "the same shape with other values is answered from memory");
        ledger.Requests.Should().BeEmpty("nobody is asked");
        var answered = events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.AnsweredFromMemoryType).Subject;
        answered.TenantId.Should().Be(TenantId);
        answered.Tags.Should().Contain(memory.Entry!.Id.ToString()).And.Contain("allow");
    }

    // ── Approval speed (owner rule 2026-12-06): a known action is answered at once ──

    [Test]
    public async Task AKnownActionUnderTheDial_IsAnsweredWithNoModelCall_AndItsTimeIsRecorded()
    {
        var events = new RecordingEventRepository();
        var tool = new RecordingTool("shell_execute");
        var handler = new SequencedHandler(ToolUse(("tc-1", "shell_execute", NpmTest("5"))), EndTurn("done"));
        var allowAll = new Mock<IToolLoopAutonomyGate>();
        allowAll.Setup(g => g.Evaluate(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns(new ToolLoopGateDecision(ToolLoopGateOutcome.Allowed,
                new ActionKey(ActionNamespace.Tool, "shell_execute"), 30, 70, "at-or-above-min-autonomy"));
        allowAll.Object.Evaluate("warm-up", null); // the mock's first call pays its own set-up
        var runner = NewRunner(handler, allowAll.Object, new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(new CapturingLedger(), new FixedPrincipalResolver(TenantId, null)), tool);

        await runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        tool.Calls.Should().Be(1);
        handler.Calls.Should().Be(2, "the two model turns only: answering the tool call made no model call");
        var timed = events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.DecisionsTimedType).Subject;
        timed.TenantId.Should().Be(TenantId);
        using var data = JsonDocument.Parse(timed.Data);
        var decision = data.RootElement.GetProperty("decisions").EnumerateArray().Should().ContainSingle().Subject;
        decision.GetProperty("decidedBy").GetString().Should().Be("rules");
        decision.GetProperty("toolCallId").GetString().Should().Be("tc-1");
        decision.GetProperty("decisionMs").GetDouble().Should().BeLessThan(100);
    }

    [Test]
    public async Task ARememberedAllow_RunsTheCall_BeforeItsRecordIsWritten()
    {
        var key = ApprovalShape.For("tool:shell_execute", "shell_execute", NpmTest("20"), "below-min-autonomy").Key!;
        var memory = new FakeMemory { Entry = Entry(key, "allow") };
        var events = new RecordingEventRepository { DelayMs = 300 };
        var tool = new RecordingTool("shell_execute") { OnCall = () => events.Appended.Count(e => e.Type == ActionGateEventsService.AnsweredFromMemoryType) };
        var runner = NewRunner(
            new SequencedHandler(ToolUse(("tc-1", "shell_execute", NpmTest("5"))), EndTurn("done")),
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"), new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(new CapturingLedger(), new FixedPrincipalResolver(TenantId, null), memory: memory),
            tool);

        await runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        tool.SeenAtCall.Should().Equal(new[] { 0 }, "the call ran before its record was written");
        events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.AnsweredFromMemoryType,
            "the record is still written before the turn ends");
        events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.DecisionsTimedType)
            .Which.Data.Should().Contain("\"decidedBy\":\"memory\"");
    }

    [Test]
    public async Task ARememberedAllow_WhoseRecordFails_StillFailsTheRun_AfterTheCall()
    {
        var key = ApprovalShape.For("tool:shell_execute", "shell_execute", NpmTest("20"), "below-min-autonomy").Key!;
        var events = new RecordingEventRepository { ThrowOnTypes = { ActionGateEventsService.AnsweredFromMemoryType } };
        var tool = new RecordingTool("shell_execute");
        var runner = NewRunner(
            new SequencedHandler(ToolUse(("tc-1", "shell_execute", NpmTest("5"))), EndTurn("done")),
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"), new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(new CapturingLedger(), new FixedPrincipalResolver(TenantId, null),
                memory: new FakeMemory { Entry = Entry(key, "allow") }),
            tool);

        var act = () => runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        // The shell call already ran, so the error also says which tool may have changed something
        // (port of tamma-desktop #598).
        var thrown = await act.Should().ThrowAsync<ToolLoopFailedAfterChangeException>(
            "an allow with no record of why is not let through quietly");
        thrown.WithInnerException<InvalidOperationException>().WithMessage("*event store down*");
        thrown.Which.ChangedTools.Should().Equal("shell_execute");
        tool.Calls.Should().Be(1, "the answer came first");
    }

    [Test]
    public async Task ARunThatFailsMidTurn_StillWritesTheRecordsItStarted()
    {
        var key = ApprovalShape.For("tool:shell_execute", "shell_execute", NpmTest("20"), "below-min-autonomy").Key!;
        var events = new RecordingEventRepository { DelayMs = 200 };
        // The first call is answered from memory (its record starts); the ledger then fails on the second.
        var ledger = new CapturingLedger { ThrowOnConsumeCall = 2 };
        var runner = NewRunner(
            new SequencedHandler(ToolUse(("tc-1", "shell_execute", NpmTest("5")), ("tc-2", "shell_execute", NpmTest("6"))), EndTurn("done")),
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"), new ActionGateEventsService(events),
            new ToolLoopAuthorizationBroker(ledger, new FixedPrincipalResolver(TenantId, null),
                memory: new FakeMemory { Entry = Entry(key, "allow") }),
            new RecordingTool("shell_execute"));

        var act = () => runner.RunAsync(
            "anthropic", Config(), Model, "sys", "user", 4096, 0.7,
            tools: null, enableToolLoop: true, new ToolLoopConfig(), "corr-approval",
            repair: null, trailContext: Trail(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ledger down*");
        events.Appended.Should().Contain(e => e.Type == ActionGateEventsService.AnsweredFromMemoryType,
            "the record started before the failure is awaited before the run ends");
    }

    [Test]
    public async Task ARememberedRefusal_RefusesTheCall_WithoutAsking()
    {
        var key = ApprovalShape.For("tool:shell_execute", "shell_execute", NpmTest("20"), "below-min-autonomy").Key!;
        var (ledger, events, _, tool) = await RunWithMemory(new FakeMemory { Entry = Entry(key, "refuse") },
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"), NpmTest("20"));

        tool.Calls.Should().Be(0);
        ledger.Requests.Should().BeEmpty();
        events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.AnsweredFromMemoryType);
    }

    [Test]
    public async Task AnAlwaysAskAction_IsNeverAnsweredFromMemory()
    {
        var memory = new FakeMemory { AnswerEveryShape = true };
        var (ledger, _, _, tool) = await RunWithMemory(memory,
            DenyShellGate(dial: 70, minAutonomy: 101, reason: "always-human"), NpmTest("20"));

        memory.Recalls.Should().Be(0, "an always-ask action has no shape, so memory is not even read");
        tool.Calls.Should().Be(0);
        ledger.Requests.Should().ContainSingle();
    }

    [Test]
    public async Task AnAskThatCanBeRemembered_RecordsItsShapeOnThePendingRow()
    {
        var memory = new FakeMemory();
        var (ledger, events, _, _) = await RunWithMemory(memory,
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"), NpmTest("20"));

        ledger.Requests.Should().ContainSingle();
        memory.ShapesSet.Should().ContainSingle().Which.Display.Should().Be("npm test · tail -n <1 arg>");
    }

    [Test]
    public async Task AMemoryFailure_AsksAPerson()
    {
        var (ledger, _, _, tool) = await RunWithMemory(new FakeMemory { ThrowOnRecall = true },
            DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"), NpmTest("20"));

        tool.Calls.Should().Be(0);
        ledger.Requests.Should().ContainSingle();
    }

    [Test]
    public async Task AlwaysAllow_OnDecide_RemembersTheAnswer_AndRecordsIt()
    {
        var row = new ActionAuthorization
        {
            Id = Guid.NewGuid(), TenantId = TenantId, CorrelationId = "corr-approval", TargetKind = "action",
            TargetKey = "tool:shell_execute", State = "granted", RequestedAtUtc = DateTime.UtcNow,
            DecidedAtUtc = DateTime.UtcNow, Scope = "correlation-standing",
            ShapeKey = "v1:abc", ShapeDisplay = "npm test · tail -n <1 arg>",
        };
        var memory = new FakeMemory { RememberResult = Entry("v1:abc", "allow") };
        var events = new RecordingEventRepository();
        var actor = Guid.NewGuid();
        var caller = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, actor.ToString()) }, "test"));

        var result = await ActionAuthorizationEndpoints.Decide(
            row.Id, new DecideAuthorizationRequest("granted", Remember: true), new CapturingLedger { Decided = row },
            new FixedPrincipalResolver(TenantId, null), new ActionGateEventsService(events), caller,
            CancellationToken.None, memory);

        memory.Remembered.Should().ContainSingle().Which.Should().Be((row.Id, true, actor));
        events.Appended.Should().ContainSingle(e => e.Type == ActionGateEventsService.MemoryRememberedType)
            .Which.TenantId.Should().Be(TenantId);
        JsonSerializer.Serialize(OkValue(result))
            .Should().Contain("npm test");
    }

    [Test]
    public async Task AlwaysAllow_OnAnAskThatCannotBeRemembered_SaysSo()
    {
        var row = new ActionAuthorization
        {
            Id = Guid.NewGuid(), TenantId = TenantId, CorrelationId = "corr-approval", TargetKind = "action",
            TargetKey = "tool:shell_execute", State = "granted", RequestedAtUtc = DateTime.UtcNow,
            DecidedAtUtc = DateTime.UtcNow, Scope = "correlation-standing",
        };
        var memory = new FakeMemory();
        var events = new RecordingEventRepository();
        var caller = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) }, "test"));

        var result = await ActionAuthorizationEndpoints.Decide(
            row.Id, new DecideAuthorizationRequest("granted", Remember: true), new CapturingLedger { Decided = row },
            new FixedPrincipalResolver(TenantId, null), new ActionGateEventsService(events), caller,
            CancellationToken.None, memory);

        events.Appended.Should().NotContain(e => e.Type == ActionGateEventsService.MemoryRememberedType);
        JsonSerializer.Serialize(OkValue(result))
            .Should().Contain("cannot be remembered");
    }

    [Test]
    public async Task ABreakGlassDecision_IsNeverAnsweredFromMemory()
    {
        // Review of #646: under break-glass the tenant's policy was not read, so memory must
        // not answer; the call goes to a person.
        var memory = new FakeMemory { AnswerEveryShape = true };
        var gate = new Mock<IToolLoopAutonomyGate>();
        gate.Setup(g => g.Evaluate(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns(new ToolLoopGateDecision(ToolLoopGateOutcome.Denied,
                new ActionKey(ActionNamespace.Tool, "shell_execute"), 85, 70, "below-min-autonomy",
                BreakGlassState.Engaged(DateTimeOffset.UtcNow.AddHours(1), "incident")));

        var (ledger, _, _, tool) = await RunWithMemory(memory, gate.Object, NpmTest("20"));

        memory.Recalls.Should().Be(0);
        tool.Calls.Should().Be(0);
        ledger.Requests.Should().ContainSingle();
    }

    [Test]
    public async Task AnAskWithNoShape_MarksTheRow_SoALaterAskCannotGiveItOne()
    {
        // Review of #646: the first ask (curl) has no shape; the row records the empty marker.
        var memory = new FakeMemory();
        await RunWithMemory(memory, DenyShellGate(dial: 70, minAutonomy: 85, reason: "below-min-autonomy"),
            JsonSerializer.Serialize(new { command = "curl https://example.com" }));

        memory.ShapesSet.Should().ContainSingle().Which.Should().Be((string.Empty, string.Empty));
    }

    [Test]
    public async Task AFailureToRemember_KeepsTheDecision_AndSaysSo()
    {
        var row = new ActionAuthorization
        {
            Id = Guid.NewGuid(), TenantId = TenantId, CorrelationId = "corr-approval", TargetKind = "action",
            TargetKey = "tool:shell_execute", State = "granted", RequestedAtUtc = DateTime.UtcNow,
            DecidedAtUtc = DateTime.UtcNow, Scope = "correlation-standing",
            ShapeKey = "v1:abc", ShapeDisplay = "npm test",
        };
        var memory = new FakeMemory { ThrowOnRemember = true };
        var caller = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) }, "test"));

        var result = await ActionAuthorizationEndpoints.Decide(
            row.Id, new DecideAuthorizationRequest("granted", Remember: true), new CapturingLedger { Decided = row },
            new FixedPrincipalResolver(TenantId, null), new ActionGateEventsService(new RecordingEventRepository()), caller,
            CancellationToken.None, memory);

        JsonSerializer.Serialize(OkValue(result)).Should().Contain("remembering it failed");
    }

    [Test]
    public async Task ARememberedAllow_WhoseRecordCannotBeWritten_IsTakenBack()
    {
        var row = new ActionAuthorization
        {
            Id = Guid.NewGuid(), TenantId = TenantId, CorrelationId = "corr-approval", TargetKind = "action",
            TargetKey = "tool:shell_execute", State = "granted", RequestedAtUtc = DateTime.UtcNow,
            DecidedAtUtc = DateTime.UtcNow, Scope = "correlation-standing",
            ShapeKey = "v1:abc", ShapeDisplay = "npm test",
        };
        var entry = Entry("v1:abc", "allow");
        var memory = new FakeMemory { RememberResult = entry };
        var events = new RecordingEventRepository { ThrowOnTypes = { ActionGateEventsService.MemoryRememberedType } };
        var caller = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) }, "test"));

        var result = await ActionAuthorizationEndpoints.Decide(
            row.Id, new DecideAuthorizationRequest("granted", Remember: true), new CapturingLedger { Decided = row },
            new FixedPrincipalResolver(TenantId, null), new ActionGateEventsService(events), caller,
            CancellationToken.None, memory);

        memory.Removed.Should().ContainSingle().Which.Should().Be(entry.Id);
        JsonSerializer.Serialize(OkValue(result)).Should().Contain("remembering it failed");
    }

    private static object? OkValue(IResult r)
    {
        ((IStatusCodeHttpResult)r).StatusCode.Should().Be(200);
        return ((IValueHttpResult)r).Value;
    }

    private static ApprovalMemoryEntry Entry(string key, string decision) => new()
    {
        Id = Guid.NewGuid(), TenantId = TenantId, ShapeKey = key, ShapeDisplay = "npm test · tail -n <1 arg>",
        ActionKey = "tool:shell_execute", Decision = decision, DecidedByUserId = Guid.NewGuid(),
        CreatedAtUtc = DateTime.UtcNow,
    };

    private sealed class FakeMemory : IApprovalMemoryStore
    {
        public ApprovalMemoryEntry? Entry { get; init; }
        public bool AnswerEveryShape { get; init; }
        public bool ThrowOnRecall { get; init; }
        public ApprovalMemoryEntry? RememberResult { get; init; }
        public int Recalls { get; private set; }
        public List<(string Key, string Display)> ShapesSet { get; } = new();
        public List<(Guid Id, bool Allow, Guid Actor)> Remembered { get; } = new();

        public Task SetShapeIfUnsetAsync(Guid authorizationId, string shapeKey, string shapeDisplay, CancellationToken ct = default)
        {
            ShapesSet.Add((shapeKey, shapeDisplay));
            return Task.CompletedTask;
        }

        public Task<ApprovalMemoryEntry?> RecallAsync(Guid? tenantId, Guid? userId, string shapeKey, CancellationToken ct = default)
        {
            Recalls++;
            if (ThrowOnRecall) throw new InvalidOperationException("memory unavailable");
            if (AnswerEveryShape) return Task.FromResult<ApprovalMemoryEntry?>(ApprovalMemoryEntryFor(shapeKey));
            return Task.FromResult(Entry is not null && Entry.ShapeKey == shapeKey && tenantId == Entry.TenantId ? Entry : null);
        }

        private static ApprovalMemoryEntry ApprovalMemoryEntryFor(string key) => new()
        {
            Id = Guid.NewGuid(), TenantId = TenantId, ShapeKey = key, ShapeDisplay = "x", ActionKey = "tool:shell_execute",
            Decision = "allow", DecidedByUserId = Guid.NewGuid(), CreatedAtUtc = DateTime.UtcNow,
        };

        public bool ThrowOnRemember { get; init; }
        public List<Guid> Removed { get; } = new();

        public Task<RememberedAnswer?> RememberAsync(Guid? tenantId, Guid? userId, Guid authorizationId, bool allow,
            Guid decidedByUserId, CancellationToken ct = default)
        {
            Remembered.Add((authorizationId, allow, decidedByUserId));
            if (ThrowOnRemember) throw new InvalidOperationException("unique index");
            return Task.FromResult(RememberResult is null ? null : new RememberedAnswer(RememberResult, null));
        }

        public Task<IReadOnlyList<ApprovalMemoryEntry>> ListAsync(Guid? tenantId, Guid? userId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ApprovalMemoryEntry>>(Array.Empty<ApprovalMemoryEntry>());

        public Task<ApprovalMemoryEntry?> RemoveAsync(Guid? tenantId, Guid? userId, Guid entryId, Guid removedByUserId,
            CancellationToken ct = default)
        {
            Removed.Add(entryId);
            return Task.FromResult<ApprovalMemoryEntry?>(null);
        }
    }

    private sealed class RecordingTool(string name) : IToolExecutor
    {
        public int Calls { get; private set; }
        public Func<int>? OnCall { get; init; }
        public List<int> SeenAtCall { get; } = new();
        public string ToolName => name;
        public string Description => name;
        public Dictionary<string, object> InputSchema => new();
        public ToolDescriptor Descriptor => ToolDescriptor.Default;
        public Task<ToolExecutionResult> ExecuteAsync(string toolCallId, string argumentsJson, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (OnCall is not null) SeenAtCall.Add(OnCall());
            return Task.FromResult(new ToolExecutionResult(toolCallId, name, true, "ok", 1));
        }
    }

    // ── fakes ──────────────────────────────────────────────────────────────

    private static readonly Guid TenantId = Guid.NewGuid();

    private static AgentTrailContext Trail() => new()
    {
        TenantId = TenantId, Role = "developer", Provider = "anthropic", Model = Model, CorrelationId = "corr-approval",
    };

    private static IToolLoopAutonomyGate DenyShellGate(int dial, int minAutonomy, string reason)
    {
        var gate = new Mock<IToolLoopAutonomyGate>();
        gate.Setup(g => g.Evaluate(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string name, string? _) => name == "shell_execute"
                ? new ToolLoopGateDecision(ToolLoopGateOutcome.Denied,
                    new ActionKey(ActionNamespace.Tool, "shell_execute"), minAutonomy, dial, reason)
                : new ToolLoopGateDecision(ToolLoopGateOutcome.Allowed, null, null, dial, "at-or-above-min-autonomy"));
        return gate.Object;
    }

    private sealed class CapturingLedger : IActionAuthorizationLedger
    {
        public List<(string? Reason, int? AutonomyLevelAtRequest)> RequestList { get; } = new();
        public IReadOnlyList<(string? Reason, int? AutonomyLevelAtRequest)> Requests => RequestList;
        public ActionAuthorization Row { get; } = new()
        {
            Id = Guid.NewGuid(), TenantId = TenantId, CorrelationId = "corr-approval", TargetKind = "action",
            TargetKey = "tool:shell_execute", State = "pending", RequestedAtUtc = DateTime.UtcNow,
        };
        public ActionAuthorization? Decided { get; init; }
        public bool ThrowOnRequest { get; init; }
        public List<string> Targets { get; } = new();
        public int ConsumeCalls { get; private set; }
        public int ThrowOnConsumeCall { get; init; }

        public Task<ActionAuthorization?> TryConsumeAsync(Guid? tenantId, Guid? userId, string correlationId,
            string actionKeyWire, CancellationToken ct = default)
        {
            ConsumeCalls++;
            if (ConsumeCalls == ThrowOnConsumeCall) throw new InvalidOperationException("ledger down");
            return Task.FromResult<ActionAuthorization?>(null);
        }

        public Task<ActionAuthorization> RequestAsync(Guid? tenantId, Guid? userId, string correlationId,
            string targetKind, string targetKey, string? reason, int? autonomyLevelAtRequest, TimeSpan? ttl = null,
            string scope = "single-use", CancellationToken ct = default)
        {
            RequestList.Add((reason, autonomyLevelAtRequest));
            Targets.Add(targetKey);
            if (ThrowOnRequest) throw new InvalidOperationException("ledger unavailable");
            return Task.FromResult(Row);
        }

        public Task<ActionAuthorization> MintStandingGrantAsync(Guid? tenantId, Guid? userId, string correlationId,
            string targetKind, string targetKey, Guid decidedByUserId, string? reason, TimeSpan? ttl = null,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<ActionAuthorization?> DecideAsync(Guid? tenantId, Guid? userId, Guid id, bool granted,
            Guid decidedByUserId, string? reason, CancellationToken ct = default)
        {
            if (Decided is not null) Decided.DecidedByUserId = decidedByUserId;
            return Task.FromResult(Decided);
        }

        public Task<IReadOnlyList<ActionAuthorization>> ListDecidedSinceAsync(Guid? tenantId, Guid? userId,
            DateTime sinceUtc, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FixedPrincipalResolver(Guid? tenantId, Guid? userId) : IGovernancePrincipalResolver
    {
        public Task<GovernancePrincipal> ResolveAsync(ClaimsPrincipal? caller = null, CancellationToken ct = default)
            => Task.FromResult(new GovernancePrincipal(tenantId, userId));
    }

    private sealed class RecordingEventRepository : IEventRepository
    {
        public List<DomainEvent> Appended { get; } = new();
        public HashSet<string> ThrowOnTypes { get; } = new();
        public int DelayMs { get; init; }
        public async Task<DomainEvent> AppendAsync(DomainEvent evt)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs);
            if (ThrowOnTypes.Contains(evt.Type)) throw new InvalidOperationException("event store down");
            lock (Appended) Appended.Add(evt);
            return evt;
        }
        public Task<DomainEvent?> GetByIdAsync(Guid id) => Task.FromResult<DomainEvent?>(null);
        public Task<List<DomainEvent>> QueryAsync(Guid? tenantId, string? type, int? issueNumber, int limit)
            => Task.FromResult(new List<DomainEvent>());
        public Task<DomainEvent?> GetLastByTypeAsync(Guid tenantId, string type) => Task.FromResult<DomainEvent?>(null);
        public Task ClearAsync(Guid tenantId) => Task.CompletedTask;
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> QueryWithPaginationAsync(
            Guid? tenantId, string? type, int? issueNumber, int limit, int offset)
            => Task.FromResult<(IReadOnlyList<DomainEvent>, int)>((Array.Empty<DomainEvent>(), 0));
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> ListByTenantAsync(
            Guid tenantId, string? typePrefix, int limit, int offset)
            => Task.FromResult<(IReadOnlyList<DomainEvent>, int)>((Array.Empty<DomainEvent>(), 0));
    }

    private static InlineToolLoopRunner NewRunner(HttpMessageHandler handler, IToolLoopAutonomyGate gate,
        ActionGateEventsService events, ToolLoopAuthorizationBroker broker, IToolExecutor? shell = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        var executors = new IToolExecutor[] { shell ?? new StubTool("shell_execute") };
        return new InlineToolLoopRunner(
            NullLogger<InlineToolLoopRunner>.Instance, factory.Object, configuration: null,
            sanitizer: null, autonomyGate: gate,
            toolRegistry: new ToolExecutorRegistry(executors, NullLogger<ToolExecutorRegistry>.Instance),
            actionGateEvents: events, authorizationBroker: broker);
    }

    private sealed class StubTool(string name) : IToolExecutor
    {
        public string ToolName => name;
        public string Description => name;
        public Dictionary<string, object> InputSchema => new();
        public ToolDescriptor Descriptor => ToolDescriptor.Default;
        public Task<ToolExecutionResult> ExecuteAsync(string toolCallId, string argumentsJson, CancellationToken cancellationToken = default)
            => Task.FromResult(new ToolExecutionResult(toolCallId, name, true, "ok", 1));
    }

    private static LlmProviderConfig Config() => new()
    {
        Name = "anthropic", BaseUrl = "https://api.anthropic.com", ApiKey = "test-key", TimeoutSeconds = 120,
    };

    private static string EndTurn(string text) => JsonSerializer.Serialize(new
    {
        content = new[] { new { type = "text", text } }, stop_reason = "end_turn",
        usage = new { input_tokens = 5, output_tokens = 2 }, model = Model,
    });

    private static string ToolUse(params (string Id, string Name, string ArgsJson)[] calls) => JsonSerializer.Serialize(new
    {
        content = calls.Select(c => new
        {
            type = "tool_use", id = c.Id, name = c.Name, input = JsonSerializer.Deserialize<JsonElement>(c.ArgsJson),
        }).ToArray<object>(),
        stop_reason = "tool_use", usage = new { input_tokens = 10, output_tokens = 5 }, model = Model,
    });

    private sealed class SequencedHandler(params string[] bodies) : HttpMessageHandler
    {
        private int _index;
        public int Calls => _index;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = _index < bodies.Length ? bodies[_index] : bodies[^1];
            _index++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }
}
