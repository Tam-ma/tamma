using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Actions;

namespace Tamma.Core.Tests.Actions;

/// <summary>
/// The shape an approval answer is remembered under (port of tamma-desktop #581). The key
/// holds no values, so a remembered answer can never cover a request with a different
/// program, subcommand, option set or argument count — and anything whose meaning lives in
/// a value (a host, a URL, inline code, a written path) is never remembered at all.
/// </summary>
[TestFixture]
public class ApprovalShapeTests
{
    private const string Shell = "tool:shell_execute";
    private const string AboveDial = "below-min-autonomy";

    private static ApprovalShape.Result ShellShape(string command, string gateReason = AboveDial)
        => ApprovalShape.For(Shell, "shell_execute", System.Text.Json.JsonSerializer.Serialize(new { command }), gateReason);

    [Test]
    public void TheSameShape_WithDifferentValues_HasTheSameKey()
    {
        var a = ShellShape("npm test -- --watch=false | tail -n 20");
        var b = ShellShape("npm test -- --watch=true | tail -n 5");

        a.IsRememberable.Should().BeTrue(a.NotRememberableReason);
        a.Key.Should().Be(b.Key);
        a.Key.Should().StartWith("v1:");
        a.Display.Should().Be("npm test -- --watch · tail -n <1 arg>");
    }

    [TestCase("npm test | tail -n 20", "npm run test | tail -n 20", "another subcommand")]
    [TestCase("npm test | tail -n 20", "npm test | tail -c 20", "another option")]
    [TestCase("npm test | tail -n 20", "npm test | head -n 20", "another program")]
    [TestCase("git status", "git status --short", "an added option")]
    [TestCase("ls src", "ls src lib", "another argument count")]
    public void AnyDifferenceInShape_IsADifferentKey(string a, string b, string why)
        => ShellShape(a).Key.Should().NotBe(ShellShape(b).Key, why);

    [TestCase("curl https://example.com/api", "network")]
    [TestCase("wget example.com", "network")]
    [TestCase("ssh deploy@host uptime", "network")]
    [TestCase("git push origin main", "network")]
    [TestCase("git fetch", "network")]
    [TestCase("npm publish", "network")]
    [TestCase("docker pull nginx", "network")]
    [TestCase("rsync -a dist/ user@host:/srv", "network")]
    [TestCase("python3 -c 'import os'", "inline_code")]
    [TestCase("node -e 'process.exit(1)'", "inline_code")]
    [TestCase("bash -c 'make'", "shell_or_escalation")]
    [TestCase("sudo apt-get update", "shell_or_escalation")]
    [TestCase("cd src", "shell_or_escalation")]
    [TestCase("xargs rm", "shell_or_escalation")]
    [TestCase("FOO=1 npm test", "env_assignment")]
    [TestCase("npm test; rm -rf /", "complex_shell")]
    [TestCase("npm test && npm run build", "complex_shell")]
    [TestCase("echo $HOME", "complex_shell")]
    [TestCase("ls > out.txt", "complex_shell")]
    [TestCase("ls `pwd`", "complex_shell")]
    [TestCase("ls\nrm x", "complex_shell")]
    public void ValueBearingOrComplexCommands_AreNeverRemembered(string command, string reason)
    {
        var shape = ShellShape(command);
        shape.IsRememberable.Should().BeFalse();
        shape.NotRememberableReason.Should().Be(reason);
    }

    [TestCase("always-human", "not_above_dial")]
    [TestCase("unknown-tool", "not_above_dial")]
    [TestCase("policy-snapshot-unavailable", "not_above_dial")]
    public void OnlyAnAboveDialAsk_CanBeRemembered(string gateReason, string reason)
        => ShellShape("npm test", gateReason).NotRememberableReason.Should().Be(reason);

    [TestCase("tool:file_write", "file_write", "write_tool")]
    [TestCase("tool:git_operations.write", "git_operations", "write_tool")]
    [TestCase("tool:workflow_control", "workflow_control", "write_tool")]
    [TestCase("effect:secret.read", "shell_execute", "not_a_tool_action")]
    [TestCase("effect:mcp.tool.invoke", "mcp__github__create_issue", "not_a_tool_action")]
    public void WriteTools_AndEffects_AreNeverRemembered(string action, string tool, string reason)
        => ApprovalShape.For(action, tool, "{\"path\":\"a\"}", AboveDial).NotRememberableReason.Should().Be(reason);

    [Test]
    public void AReadTool_IsRememberedByItsActionAndName_NotItsArguments()
    {
        var a = ApprovalShape.For("tool:file_read", "file_read", "{\"path\":\"a.txt\"}", AboveDial);
        var b = ApprovalShape.For("tool:file_read", "file_read", "{\"path\":\"b.txt\"}", AboveDial);
        a.IsRememberable.Should().BeTrue();
        a.Key.Should().Be(b.Key);
        a.Display.Should().Be("file_read");
    }

    [Test]
    public void AShellCallWithoutACommand_IsNotRemembered()
        => ApprovalShape.For(Shell, "shell_execute", "{}", AboveDial).NotRememberableReason.Should().Be("no_command");
}
