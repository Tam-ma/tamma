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

    [TestCase("curl https://example.com/api", "not_a_listed_command")]
    [TestCase("wget example.com", "not_a_listed_command")]
    [TestCase("ssh deploy@host uptime", "not_a_listed_command")]
    [TestCase("git push origin main", "not_a_listed_command")]
    [TestCase("git fetch", "not_a_listed_command")]
    [TestCase("npm publish", "not_a_listed_command")]
    [TestCase("docker pull nginx", "not_a_listed_command")]
    [TestCase("rsync -a dist/ user@host:/srv", "not_a_listed_command")]
    [TestCase("python3 -c 'import os'", "not_a_listed_command")]
    [TestCase("node -e 'process.exit(1)'", "not_a_listed_command")]
    [TestCase("bash -c 'make'", "not_a_listed_command")]
    [TestCase("sudo apt-get update", "not_a_listed_command")]
    [TestCase("cd src", "not_a_listed_command")]
    [TestCase("xargs rm", "not_a_listed_command")]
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

    // Review of #646: a denylist let these through. Only listed read-only and test programs
    // are remembered now, so each of these is refused.
    [TestCase("git -C . push")]
    [TestCase("git --no-pager log")]
    [TestCase("git -c core.pager=x log")]
    [TestCase("npm --registry x publish")]
    [TestCase("/usr/bin/curl example.com")]
    [TestCase("/bin/bash -c id")]
    [TestCase("./script.sh")]
    [TestCase("nice curl example.com")]
    [TestCase("command curl a.com")]
    [TestCase("time ls")]
    [TestCase("busybox ls")]
    [TestCase("perl -ne 'print'")]
    [TestCase("node -pe 1")]
    [TestCase("python3 -Bc 1")]
    [TestCase("python3 x.py")]
    [TestCase("awk 'BEGIN{print 1}'")]
    [TestCase("sed -i s/a/b/ f")]
    [TestCase("echo hi | python3")]
    [TestCase("echo hi | perl")]
    [TestCase("kubectl delete pod x")]
    [TestCase("rm -rf build")]
    [TestCase("kill -9 1")]
    [TestCase("dd if=a of=b")]
    [TestCase("echo x | tee out")]
    [TestCase("npm install left-pad")]
    [TestCase("npx something")]
    [TestCase("find . -name x -exec rm {} +")]
    [TestCase("find . -delete")]
    [TestCase("sort -o out in")]
    [TestCase("sort -no out in")]
    [TestCase("sort -oout in")]
    [TestCase("git branch -rD x")]
    [TestCase("rg --pre cat x")]
    [TestCase("git log --output=f")]
    [TestCase("git branch -D main")]
    [TestCase("git branch newbranch")]
    [TestCase("git tag v1")]
    [TestCase("uniq in out")]
    [TestCase("cat /etc/passwd")]
    [TestCase("cat ~/.ssh/id_rsa")]
    [TestCase("cat ../../secret")]
    [TestCase("ls -la ..")]
    [TestCase("cat .env")]
    public void AnythingOutsideTheReadOnlyList_IsNeverRemembered(string command)
        => ShellShape(command).IsRememberable.Should().BeFalse(command);

    [TestCase("npm run build", "npm run deploy")]
    [TestCase("make test", "make deploy")]
    [TestCase("pnpm run lint", "pnpm run release")]
    public void AScriptOrTargetName_IsPartOfTheKey(string a, string b)
    {
        ShellShape(a).IsRememberable.Should().BeTrue(ShellShape(a).NotRememberableReason);
        ShellShape(a).Key.Should().NotBe(ShellShape(b).Key);
    }

    [TestCase("ls -la src")]
    [TestCase("cat README.md | head -n 20")]
    [TestCase("git status --short")]
    [TestCase("git log --oneline -5")]
    [TestCase("git diff HEAD~1")]
    [TestCase("grep -rn TODO src")]
    [TestCase("rg -n foo")]
    [TestCase("find src -name '*.cs'")]
    [TestCase("wc -l a.txt b.txt")]
    [TestCase("dotnet test")]
    [TestCase("cargo test")]
    [TestCase("go test ./...")]
    [TestCase("pytest -q tests")]
    [TestCase("git branch")]
    [TestCase("git branch -a")]
    public void ReadOnlyAndTestCommands_AreRemembered(string command)
        => ShellShape(command).IsRememberable.Should().BeTrue(ShellShape(command).NotRememberableReason);

    [Test]
    public void GitOperationsRead_IsNotRemembered_BecauseSomeReadsWrite()
        => ApprovalShape.For("tool:git_operations.read", "git_operations", "{\"operation\":\"log\"}", AboveDial)
            .IsRememberable.Should().BeFalse();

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
