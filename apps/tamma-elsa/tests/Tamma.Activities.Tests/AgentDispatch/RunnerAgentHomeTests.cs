using System.Diagnostics;
using FluentAssertions;
using NUnit.Framework;

namespace Tamma.Activities.Tests.AgentDispatch;

/// <summary>
/// The real <c>run-claude-code.sh</c>, run end to end with a stand-in <c>claude</c> and
/// <c>npm</c> on PATH that record what the script gave them.
/// <list type="bullet">
///   <item>Every run gets its own agent home (<c>CLAUDE_CONFIG_DIR</c>), removed when the
///   run ends. The CLI keeps its session transcripts there; on a reused self-hosted runner a
///   shared <c>~/.claude</c> let a run read earlier runs' transcripts, from other tasks and
///   other repositories.</item>
///   <item><c>TAMMA_CLAUDE_EXTRA_ARGS</c> adds to the defaults and cannot change the
///   permission mode, so the agent can always run the app and its tests unattended.</item>
/// </list>
/// </summary>
[TestFixture]
public class RunnerAgentHomeTests
{
    private const string FakeClaude = """
        #!/usr/bin/env bash
        if [ "${1:-}" = "--version" ]; then echo "2.1.300 (Claude Code)"; exit 0; fi
        printf '%s' "${CLAUDE_CONFIG_DIR:-}" > "$FAKE_RECORD/config-dir"
        printf '%s\n%s' "${CLAUDE_CODE_TMPDIR:-}" "${XDG_CACHE_HOME:-}" > "$FAKE_RECORD/temp-dirs"
        [ -n "${CLAUDE_CONFIG_DIR:-}" ] && [ -d "$CLAUDE_CONFIG_DIR" ] && echo yes > "$FAKE_RECORD/config-dir-existed"
        printf '%s\n' "$@" > "$FAKE_RECORD/args"
        cat > /dev/null
        echo '{"type":"result","is_error":false,"result":"done","usage":{"input_tokens":1,"output_tokens":1}}'
        """;

    private const string FakeNpm = """
        #!/usr/bin/env bash
        exit 0
        """;

    private sealed record Run(int Exit, string Error, string? ConfigDir, bool ConfigDirExisted, string[] Args, string RunnerTemp, string[] TempDirs);

    private static string Script()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull();
        return Path.Combine(dir!.FullName, "runner", "github-actions", "scripts", "run-claude-code.sh");
    }

    private static Run RunScript(string? extraArgs = null)
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "runner-home-" + Guid.NewGuid().ToString("N"));
        var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
        var record = Directory.CreateDirectory(Path.Combine(root, "record")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(root, "runner-temp")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(root, "work")).FullName;
        var tamma = Directory.CreateDirectory(Path.Combine(work, ".tamma")).FullName;
        try
        {
            foreach (var (name, body) in new[] { ("claude", FakeClaude), ("npm", FakeNpm) })
            {
                var path = Path.Combine(bin, name);
                File.WriteAllText(path, body.Replace("\r\n", "\n") + "\n");
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            File.WriteAllText(Path.Combine(tamma, "INSTRUCTIONS.md"), "Do the task.");

            var psi = new ProcessStartInfo("bash")
            {
                WorkingDirectory = work,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(Script());
            psi.Environment["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH");
            psi.Environment["TAMMA_DIR"] = tamma;
            psi.Environment["TAMMA_TASK"] = "implement";
            psi.Environment["RUNNER_TEMP"] = temp;
            psi.Environment["FAKE_RECORD"] = record;
            psi.Environment["TAMMA_PROVIDER_ADDRESS"] = "http://127.0.0.1:9";
            psi.Environment.Remove("CLAUDE_CONFIG_DIR");
            if (extraArgs is null) psi.Environment.Remove("TAMMA_CLAUDE_EXTRA_ARGS");
            else psi.Environment["TAMMA_CLAUDE_EXTRA_ARGS"] = extraArgs;

            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            p.WaitForExit(60_000).Should().BeTrue();
            var errorFile = Path.Combine(tamma, "agent-error.txt");
            var configFile = Path.Combine(record, "config-dir");
            var argsFile = Path.Combine(record, "args");
            return new Run(
                p.ExitCode,
                File.Exists(errorFile) ? File.ReadAllText(errorFile) : stdout.Result + stderr.Result,
                File.Exists(configFile) ? File.ReadAllText(configFile) : null,
                File.Exists(Path.Combine(record, "config-dir-existed")),
                File.Exists(argsFile) ? File.ReadAllLines(argsFile) : Array.Empty<string>(),
                temp,
                File.Exists(Path.Combine(record, "temp-dirs")) ? File.ReadAllLines(Path.Combine(record, "temp-dirs")) : Array.Empty<string>());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void EveryRun_GetsItsOwnAgentHome_UnderTheRunnerTemp_AndItIsRemovedAfterwards()
    {
        var run = RunScript();

        run.Exit.Should().Be(0, run.Error);
        run.ConfigDir.Should().NotBeNullOrEmpty("the CLI must not keep this run's transcripts in a home shared with other runs");
        run.ConfigDirExisted.Should().BeTrue();
        run.ConfigDir!.Should().StartWith(run.RunnerTemp + Path.DirectorySeparatorChar);
        Directory.Exists(run.ConfigDir).Should().BeFalse("the next run on this machine must not find this run's transcripts");
        run.TempDirs.Should().HaveCount(2).And.OnlyContain(d => d.StartsWith(run.ConfigDir + "/", StringComparison.Ordinal),
            "the CLI's temp files and caches stay in the private folder too");
    }

    [Test]
    public void TwoRuns_NeverShareAnAgentHome()
        => RunScript().ConfigDir.Should().NotBe(RunScript().ConfigDir);

    [Test]
    public void ExtraArgs_AddToTheDefaults_SoTheAgentCanStillRunTheAppAndItsTests()
    {
        var run = RunScript("--model claude-sonnet-5-5");

        run.Exit.Should().Be(0, run.Error);
        run.Args.Should().ContainInConsecutiveOrder("--permission-mode", "bypassPermissions");
        run.Args.Should().ContainInConsecutiveOrder("--model", "claude-sonnet-5-5");
    }

    [TestCase("--permission-mode default")]
    [TestCase("--settings {\"permissions\":{\"disableBypassPermissionsMode\":\"disable\"}}")]
    public void ExtraArgs_ThatChangeThePermissionMode_FailLoud_InsteadOfBlockingTheAppAndItsTests(string extra)
    {
        var run = RunScript(extra);

        run.Exit.Should().Be(64);
        run.Error.Should().Contain("TAMMA_CLAUDE_EXTRA_ARGS");
        run.Args.Should().BeEmpty("the agent never starts");
    }
}
