using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Data;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// The tool-loop gate (the server's tool loop and the runner agent's calls over the channel):
/// <list type="bullet">
///   <item>a file call is graded by its path, as Tamma Desktop's matrix does: reading secret
///   material is <c>effect:secret.read</c> (90) and writing an agent's permissions or config is
///   <c>effect:fs.write.agent-permissions</c> (100). Without it a read of
///   <c>/proc/self/environ</c> (level 5) and a web read (level 30) both ran at the shipped dial
///   70, and a written <c>.claude/agents/x.md</c> hook ran through a subagent (level 35);</item>
///   <item>a policy row that turns an action off, or limits it to roles, refuses it, as it
///   does on the HTTP seam; before, only the threshold was read.</item>
/// </list>
/// </summary>
[TestFixture]
public class ToolLoopPathAndPolicyTests
{
    private static string Json(string field, string value) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { [field] = value });

    [TestCase("Read", "file_path", "/proc/self/environ")]
    [TestCase("Read", "file_path", "/proc/1234/environ")]
    [TestCase("Read", "file_path", ".env")]
    [TestCase("Read", "file_path", "apps/api/.env.production")]
    [TestCase("Read", "file_path", "/home/runner/.ssh/id_ed25519")]
    [TestCase("Read", "file_path", "/home/runner/.aws/credentials")]
    [TestCase("Read", "file_path", "/home/runner/.config/gh/hosts.yml")]
    [TestCase("Read", "file_path", "/home/runner/.docker/config.json")]
    [TestCase("Read", "file_path", "/home/runner/.npmrc")]
    [TestCase("Read", "file_path", "certs/server.key")]
    [TestCase("Read", "file_path", "/run/secrets/db")]
    [TestCase("Grep", "path", "/proc/self")]
    [TestCase("file_read", "path", "C:\\\\Users\\\\me\\\\.ssh\\\\id_rsa")]
    public void ReadingSecretMaterial_IsASecretRead_NotAFileRead(string tool, string field, string path)
    {
        var decision = new CatalogDefaultToolLoopAutonomyGate(dial: 70).Evaluate(tool, Json(field, path));

        decision.ActionKey.Should().Be(new ActionKey(ActionNamespace.Effect, ExternalEffect.SecretRead.ToWire()));
        decision.Outcome.Should().Be(ToolLoopGateOutcome.Denied, "a secret read is level 90, above the shipped dial");
    }

    [TestCase("Read", "src/app.ts")]
    [TestCase("Read", ".env.example")]
    [TestCase("Read", "config/.env.sample")]
    [TestCase("Read", "docs/environment.md")]
    [TestCase("Read", "src/keys.ts")]
    public void AnOrdinaryRead_StaysAFileRead(string tool, string path)
    {
        var decision = new CatalogDefaultToolLoopAutonomyGate(dial: 70).Evaluate(tool, Json("file_path", path));

        decision.ActionKey.Should().Be(new ActionKey(ActionNamespace.Tool, ToolAction.FileRead.ToWire()));
        decision.Outcome.Should().Be(ToolLoopGateOutcome.Allowed);
    }

    [TestCase("Write", ".claude/settings.json")]
    [TestCase("Write", ".claude/agents/helper.md")]
    [TestCase("Edit", "packages/web/.claude/skills/x/SKILL.md")]
    [TestCase("MultiEdit", ".mcp.json")]
    [TestCase("Write", ".cursor/hooks.json")]
    [TestCase("Write", ".tamma/config.json")]
    [TestCase("file_write", "./.codex/config.toml")]
    public void WritingAnAgentsPermissions_IsItsOwnAction_AtTheTopOfTheDial(string tool, string path)
    {
        var key = new ActionKey(ActionNamespace.Effect, ExternalEffect.AgentPermissionsWrite.ToWire());

        var at99 = new CatalogDefaultToolLoopAutonomyGate(dial: 99).Evaluate(tool, Json("file_path", path));
        var at100 = new CatalogDefaultToolLoopAutonomyGate(dial: 100).Evaluate(tool, Json("file_path", path));

        at99.ActionKey.Should().Be(key);
        at99.Outcome.Should().Be(ToolLoopGateOutcome.Denied, "hooks, subagents, skills and the test command run without a tool call Tamma sees");
        at100.Outcome.Should().Be(ToolLoopGateOutcome.Allowed);
    }

    [TestCase(".tamma/report.json")]
    [TestCase(".tamma/conflicts.json")]
    [TestCase("src/claude.ts")]
    [TestCase("docs/.claude.md")]
    public void AnOrdinaryWrite_StaysAFileWrite(string path)
    {
        var decision = new CatalogDefaultToolLoopAutonomyGate(dial: 70).Evaluate("Write", Json("file_path", path));

        decision.ActionKey.Should().Be(new ActionKey(ActionNamespace.Tool, ToolAction.FileWrite.ToWire()));
        decision.Outcome.Should().Be(ToolLoopGateOutcome.Allowed, "the agent is told to write its reports under .tamma/");
    }

    // ── Policy rows that refuse ──────────────────────────────────────────

    private sealed class FixedSnapshots(GovernancePolicySnapshot snapshot) : IGovernancePolicySnapshotProvider
    {
        public GovernancePolicySnapshot GetSnapshot(GovernancePrincipal principal) => snapshot;
        public GovernancePolicySnapshot GetSnapshotForAmbient(Guid? tenantId) => snapshot;
        public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FixedTenant : ITenantContext
    {
        public Guid? TenantId { get; private set; } = Guid.NewGuid();
        public void SetTenantId(Guid tenantId) => TenantId = tenantId;
        public void ClearTenantId() => TenantId = null;
    }

    private static CatalogDefaultToolLoopAutonomyGate Gate(
        Dictionary<string, ActionAssignmentValue>? principalActions = null,
        Dictionary<string, ActionAssignmentValue>? platformGroups = null)
        => new(new FixedSnapshots(GovernancePolicySnapshot.FromSuccessfulRead(
            None(), platformGroups ?? None(), principalActions ?? None(), None())), new FixedTenant());

    private static Dictionary<string, ActionAssignmentValue> None() => new(StringComparer.Ordinal);

    [Test]
    public void AnActionTheTenantTurnedOff_IsRefused_AtEveryDial()
    {
        var gate = Gate(principalActions: new(StringComparer.Ordinal)
        {
            ["effect:web.fetch"] = new(null, null, Enabled: false, null),
        });

        var decision = gate.Evaluate("WebFetch", Json("url", "https://example.com"), dial: 100);

        decision.Outcome.Should().Be(ToolLoopGateOutcome.Denied);
        decision.Reason.Should().Be(AutonomyGateEvaluator.ReasonDisabled);
        CatalogDefaultToolLoopAutonomyGate.IsRefusedOutright(decision.Reason).Should().BeTrue();
        InlineToolLoopRunner.ComposeDenialMessage("WebFetch", decision).Should().Contain("turned off by this team's action policy");
    }

    [Test]
    public void AGroupThePlatformTurnedOff_IsRefused()
    {
        var gate = Gate(platformGroups: new(StringComparer.Ordinal)
        {
            [ActionGroup.ModelInvocation.ToWire()] = new(null, null, Enabled: false, null),
        });

        gate.Evaluate("Agent", "{}", dial: 100).Reason.Should().Be(AutonomyGateEvaluator.ReasonDisabled);
    }

    [Test]
    public void AnActionLimitedToRoles_IsRefused_OnASeamWithNoRole()
    {
        var gate = Gate(principalActions: new(StringComparer.Ordinal)
        {
            ["tool:shell_execute"] = new(null, null, null, AllowedRoles: new[] { "devops" }),
        });

        var decision = gate.Evaluate("Bash", Json("command", "npm test"), dial: 100);

        decision.Reason.Should().Be(AutonomyGateEvaluator.ReasonRoleNotAllowed);
        CatalogDefaultToolLoopAutonomyGate.IsRefusedOutright(decision.Reason).Should().BeTrue();
    }

    [Test]
    public void WithNoPolicyRows_TheDialDecides()
    {
        Gate().Evaluate("WebFetch", Json("url", "https://example.com"), dial: 70).Outcome.Should().Be(ToolLoopGateOutcome.Allowed);
    }

    // ── What a person is shown, and how long a yes lasts ─────────────────

    [TestCase("WebFetch", "url", "https://docs.example.com/api", "https://docs.example.com/api")]
    [TestCase("WebFetch", "url", "https://user:hunter2@example.com/x", "https://[REDACTED]@example.com/x")]
    [TestCase("WebSearch", "query", "elsa 3 bookmarks", "elsa 3 bookmarks")]
    [TestCase("Skill", "skill", "deploy", "deploy")]
    [TestCase("Agent", "subagent_type", "general-purpose", "general-purpose")]
    public void ThePersonSeesWhatTheCallTargets(string tool, string field, string value, string shown)
    {
        ToolApprovalAsk.ShownCommand(tool, Json(field, value)).Should().Be(shown);
    }

    [TestCase("tool:shell_execute", "correlation-standing")]
    [TestCase("tool:file_write", "correlation-standing")]
    [TestCase("effect:web.fetch", "single-use")]
    [TestCase("effect:shell.opaque", "single-use")]
    [TestCase("effect:agent.mode.switch", "single-use")]
    public void AToolCallsYesCoversTheRun_AnEffectsYesCoversOneCall(string action, string scope)
    {
        ToolLoopAuthorizationBroker.StandingScopeFor(action).Should().Be(scope);
    }
}
