using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Policy;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// Port of tamma-desktop #1021: an agent never writes a secret file. One floor at the tool-loop
/// gate (the server's tool loop and the runner agent's calls over the channel), before any
/// classification or dial: a write that names a secret path anywhere in the call is refused
/// outright with the secret-file reason, at every dial, so no grant, remembered answer or person
/// can let it run.
/// </summary>
[TestFixture]
public class SecretFileWriteFloorTests
{
    private static string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value);

    private static void ShouldBeRefusedAsSecretFile(string tool, string argumentsJson)
    {
        foreach (var dial in new[] { AutonomyDial.Min, 70, AutonomyDial.Max })
        {
            // A threshold override of 1 stands in for any classification that would allow a write.
            var decision = new CatalogDefaultToolLoopAutonomyGate(dial, minAutonomyOverride: _ => AutonomyDial.Min)
                .Evaluate(tool, argumentsJson);
            decision.Outcome.Should().Be(ToolLoopGateOutcome.Denied, $"{tool} {argumentsJson} at dial {dial}");
            decision.Reason.Should().Be(CatalogDefaultToolLoopAutonomyGate.ReasonSecretFile);
            CatalogDefaultToolLoopAutonomyGate.IsRefusedOutright(decision.Reason).Should().BeTrue(
                "no grant, remembered answer or person can let a secret-file write run");
        }
    }

    [TestCase("Write", "file_path", ".env")]
    [TestCase("Write", "file_path", "apps/api/.env")]
    [TestCase("Write", "file_path", "/home/runner/work/app/app/.env")]
    [TestCase("Write", "file_path", ".kube/config")]
    [TestCase("Write", "file_path", "/home/runner/.kube/config")]
    [TestCase("Edit", "file_path", ".env")]
    [TestCase("Edit", "file_path", "/srv/tamma/worktrees/run-1/.kube/config")]
    [TestCase("MultiEdit", "file_path", ".env")]
    [TestCase("NotebookEdit", "notebook_path", "certs/server.key")]
    [TestCase("file_write", "path", ".env")]
    [TestCase("file_write", "path", "./config/.env.production")]
    [TestCase("Write", "file_path", "~/.ssh/authorized_keys")]
    [TestCase("Write", "file_path", "/home/runner/.ssh/authorized_keys")]
    [TestCase("Write", "file_path", "../../.ssh/authorized_keys")]
    [TestCase("Write", "file_path", "C:\\Users\\me\\.aws\\credentials")]
    public void AWriteToASecretFile_IsRefused_AtEveryDial(string tool, string field, string path)
        => ShouldBeRefusedAsSecretFile(tool, Json(new Dictionary<string, string> { [field] = path, ["content"] = "X=made-up" }));

    [Test]
    public void AMultiPathEdit_ThatMixesANormalFileWithASecret_IsRefused()
    {
        ShouldBeRefusedAsSecretFile("MultiEdit", Json(new
        {
            file_path = "src/app.ts",
            edits = new object[] { new { file_path = "src/app.ts", old_string = "a", new_string = "b" }, new { file_path = ".env", old_string = "", new_string = "X=1" } },
        }));
        ShouldBeRefusedAsSecretFile("file_write", Json(new { paths = new[] { "src/app.ts", ".env" } }));
    }

    [TestCase("*** Begin Patch\n*** Add File: .env\n+API_KEY=made-up\n*** End Patch")]
    [TestCase("*** Begin Patch\n*** Update File: src/settings.txt\n*** Move to: .env\n@@\n-a\n+b\n*** End Patch")]
    [TestCase("*** Begin Patch\n*** Update File: .env\n*** Move to: src/settings.txt\n@@\n-a\n+b\n*** End Patch")]
    [TestCase("*** Begin Patch\n*** Update File: src/a.ts\n@@\n-a\n+b\n*** Add File: deploy/.kube/config\n+x\n*** End Patch")]
    [TestCase("*** Begin Patch\n*** Delete File: .env\n*** End Patch")]
    public void AnApplyPatchThatTouchesASecretFile_IsRefusedAsASecretFile(string patch)
    {
        ShouldBeRefusedAsSecretFile("apply_patch", Json(new { input = patch }));
        ShouldBeRefusedAsSecretFile("apply_patch", Json(new { patch }));
    }

    [Test]
    public void AnApplyPatchOfOrdinaryFiles_StaysAnUnknownTool()
    {
        var decision = new CatalogDefaultToolLoopAutonomyGate(dial: 100)
            .Evaluate("apply_patch", Json(new { input = "*** Begin Patch\n*** Add File: src/a.ts\n+x\n*** End Patch" }));

        decision.Reason.Should().Be(CatalogDefaultToolLoopAutonomyGate.ReasonUnknownTool,
            "the SaaS tool loop has no apply_patch tool; it was refused before this change too");
    }

    [TestCase("Write", ".env.example")]
    [TestCase("Write", "config/.env.sample")]
    [TestCase("Edit", "src/environment.ts")]
    [TestCase("Write", "keys/deploy.pub")]
    [TestCase("Write", "keys/id_ed25519.pub")]
    [TestCase("Write", "/home/runner/.ssh/id_rsa.pub")]
    public void AWriteToAnOrdinaryFile_IsStillAFileWrite(string tool, string path)
    {
        var decision = new CatalogDefaultToolLoopAutonomyGate(dial: 70).Evaluate(tool, Json(new { file_path = path }));

        decision.ActionKey.Should().Be(new ActionKey(ActionNamespace.Tool, ToolAction.FileWrite.ToWire()));
        decision.Outcome.Should().Be(ToolLoopGateOutcome.Allowed);
    }

    [Test]
    public void AReadOfASecret_IsStillASecretRead_NotTheWriteFloor()
    {
        var decision = new CatalogDefaultToolLoopAutonomyGate(dial: 70).Evaluate("Read", Json(new { file_path = ".env" }));

        decision.ActionKey.Should().Be(new ActionKey(ActionNamespace.Effect, ExternalEffect.SecretRead.ToWire()));
        decision.Reason.Should().NotBe(CatalogDefaultToolLoopAutonomyGate.ReasonSecretFile);
    }

    [Test]
    public void TheDenialMessage_NamesTheSecretFileReason()
    {
        var decision = new CatalogDefaultToolLoopAutonomyGate(dial: 100).Evaluate("Write", Json(new { file_path = ".env" }));

        InlineToolLoopRunner.ComposeDenialMessage("Write", decision).Should().Contain("secret file");
    }
}
