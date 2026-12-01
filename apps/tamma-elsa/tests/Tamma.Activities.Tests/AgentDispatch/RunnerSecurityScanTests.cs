using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Core.Security;

namespace Tamma.Activities.Tests.AgentDispatch;

/// <summary>
/// The runner's security scan (<c>task=security-scan</c>): the REAL
/// <c>run-security-scan.sh</c> and <c>collect-results.sh</c> run against a throwaway git
/// repository. The scanners themselves (gitleaks, gh, npm, dotnet, semgrep) are small fake
/// programs first on <c>PATH</c>, so the tests pin what the script does with their answers:
/// what it reports, what it never reports, and that the result decodes through
/// <see cref="AgentResultArtifactParser"/> into the gate's verdict.
/// </summary>
[TestFixture]
public class RunnerSecurityScanTests
{
    private const string RunnerDir = "runner/github-actions";

    private static string ElsaRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the test must run from within the apps/tamma-elsa tree");
        return dir!.FullName;
    }

    private static string RunnerPath(params string[] parts) =>
        Path.Combine(new[] { ElsaRoot() }.Concat(RunnerDir.Split('/')).Concat(parts).ToArray());

    private static string ReadRunnerFile(params string[] parts) => File.ReadAllText(RunnerPath(parts));

    // ── Static contract ──────────────────────────────────────────────────

    [Test]
    public void ScanRun_UsesTheReadOnlyJob_NoAgent_NoAgentKey_AndNoPush()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");

        var scanStep = yaml[yaml.IndexOf("      - name: Run security scan\n", StringComparison.Ordinal)..];
        scanStep = scanStep[..scanStep.IndexOf("\n      # ── 6.", StringComparison.Ordinal)];
        scanStep.Should().Contain("if: inputs.task == 'security-scan'");
        scanStep.Should().Contain("\"${TAMMA_SCRIPTS_DIR}/run-security-scan.sh\"");
        scanStep.Should().NotContain("ANTHROPIC_API_KEY", "the scan runs no model and evaluates untrusted project files");
        scanStep.Should().NotContain("secrets.", "no repository secret is in the scan step's environment");
        scanStep.Should().Contain("continue-on-error: true", "a failed scan must still upload a result");

        var agentStep = yaml[yaml.IndexOf("      - name: Run coding agent\n", StringComparison.Ordinal)..];
        agentStep = agentStep[..agentStep.IndexOf("        env:", StringComparison.Ordinal)];
        agentStep.Should().Contain("if: inputs.task != 'security-scan'", "no agent runs for a scan");

        yaml.Should().Contain("TAMMA_AGENT_OUTCOME: ${{ inputs.task == 'security-scan' && steps.scan.outcome || steps.agent.outcome }}",
            "the collector reads the scan step's outcome for a scan run");
        yaml.Should().Contain("for script in run-claude-code.sh run-security-scan.sh collect-results.sh; do",
            "the install check covers the scan script");
        ReadRunnerFile("install-runner.sh").Should().Contain("for script in run-claude-code.sh run-security-scan.sh collect-results.sh; do");
    }

    [Test]
    public void ScanScript_TakesItsRulesFromTheBaseBranch_AndNeverPrintsScannerOutput()
    {
        var script = ReadRunnerFile("scripts", "run-security-scan.sh");
        script.Should().Contain("git show \"${MERGE_BASE}:.gitleaks.toml\"", "the branch under scan cannot rewrite the rules");
        script.Should().Contain("git show \"${MERGE_BASE}:.gitleaksignore\"", "the branch under scan cannot ignore its own leak");
        script.Should().Contain("--ignore-gitleaks-allow").And.Contain("--redact");
        script.Should().Contain("--package-lock-only --ignore-scripts", "npm audit must not run the branch's install scripts");
        script.Should().NotContain(".Secret").And.NotContain(".Match", "the secret itself never enters the report");
        script.Should().Contain("551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb",
            "the downloaded gitleaks is pinned by digest");
    }

    [Test]
    public void GoldenExample_AndSchema_CarryTheSecurityScanKey()
    {
        using var example = JsonDocument.Parse(ReadRunnerFile("result.example.json"));
        example.RootElement.TryGetProperty("security_scan", out _).Should().BeTrue();
        using var schema = JsonDocument.Parse(ReadRunnerFile("result.schema.json"));
        var scan = schema.RootElement.GetProperty("properties").GetProperty("security_scan");
        scan.GetProperty("required").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("status", "scanners", "findings", "truncated");
    }

    // ── Behaviour ────────────────────────────────────────────────────────

    [Test]
    public void ALeakedSecret_IsReported_Blocks_AndTheSecretItselfNeverLeavesTheRunner()
    {
        using var repo = ScanRepo.Create();
        repo.Fake("gitleaks", """
            for a in "$@"; do echo "$a" >> "$FAKE_LOG"; done
            out=""; while [ $# -gt 0 ]; do [ "$1" = "--report-path" ] && out="$2"; shift; done
            echo 'Finding: SUPERSECRETVALUE'
            printf '%s' '[{"RuleID":"aws-access-token","Description":"AWS access token","File":"src/a.cs","StartLine":12,"Secret":"SUPERSECRETVALUE","Match":"key=SUPERSECRETVALUE"}]' > "$out"
            """);

        var run = repo.Scan();

        run.Exit.Should().Be(0, "a blocking scan is still a finished scan: " + run.Output);
        var report = SecurityScanReport.Parse(run.Report)!;
        report.Findings.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Scanner = "gitleaks", Kind = "secrets", Severity = "critical", Rule = "aws-access-token",
            File = "src/a.cs", Line = 12, Preexisting = false,
        });
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Blocked);

        (run.Report + run.Log + run.Output).Should().NotContain("SUPERSECRETVALUE",
            "neither the report, the log nor the step output carries the secret");

        var args = repo.FakeLog();
        args.Should().Contain("--redact").And.Contain("--ignore-gitleaks-allow").And.Contain("--config");
        args.Should().Contain(l => l.Contains("..") && l.Length > 40, "only the commits the branch adds are scanned");
        args.Should().NotContain(l => l.EndsWith("/.gitleaks.toml", StringComparison.Ordinal) && l.StartsWith(repo.Dir, StringComparison.Ordinal),
            "the branch's own gitleaks config is not used");
    }

    [Test]
    public void ACleanRepo_WithNoManifests_Passes_AndSaysWhichScannersDidNotRun()
    {
        using var repo = ScanRepo.Create();
        var run = repo.Scan();

        run.Exit.Should().Be(0, run.Output);
        var report = SecurityScanReport.Parse(run.Report)!;
        report.Scanners.Single(s => s.Name == "gitleaks").Status.Should().Be(SecurityScanner.Ran);
        report.Scanners.Single(s => s.Name == "npm-audit").Status.Should().Be(SecurityScanner.NotApplicable);
        report.Scanners.Single(s => s.Name == "dotnet-vulnerable").Status.Should().Be(SecurityScanner.NotApplicable);
        report.Scanners.Single(s => s.Name == "semgrep").Status.Should().Be(SecurityScanner.Unavailable);
        report.Scanners.Single(s => s.Name == SecurityScanner.DependencyReview).Status.Should().Be(SecurityScanner.Unavailable);

        var decision = SecurityScanGate.Evaluate(report);
        decision.Status.Should().Be(SecurityScanGate.Passed);
        decision.Detail.Should().Contain("semgrep");
        using var doc = JsonDocument.Parse(run.Report!);
        doc.RootElement.GetProperty("status").GetString().Should().Be("passed", "the runner's summary agrees with the gate");
    }

    [Test]
    public void ASecretsScannerThatFails_MakesTheScanUnavailable_NotClean()
    {
        using var repo = ScanRepo.Create();
        repo.Fake("gitleaks", "exit 2");

        var run = repo.Scan();

        run.Exit.Should().Be(0, run.Output);
        var report = SecurityScanReport.Parse(run.Report)!;
        report.Scanners.Single(s => s.Name == "gitleaks").Should().BeEquivalentTo(
            new { Status = SecurityScanner.Unavailable, Reason = "gitleaks exited with an error" });
        report.Findings.Should().BeEmpty();
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Unavailable);
    }

    [Test]
    public void AVulnerabilityTheBranchAdds_Blocks_ButOneTheBaseAlreadyHad_DoesNot()
    {
        using var repo = ScanRepo.Create(baseFiles: new() { ["package-lock.json"] = "{}", ["package.json"] = "{}" });
        // The base checkout lives under the scan's work directory (…/base).
        repo.Fake("npm", """
            old='"lodash":{"severity":"high","range":"<4.17.21","via":[{"title":"Prototype pollution","url":"https://github.com/advisories/GHSA-old"}]}'
            new='"minimist":{"severity":"critical","range":"<1.2.6","via":[{"title":"Prototype pollution in minimist","url":"https://github.com/advisories/GHSA-new"}]}'
            case "$PWD" in
              */base|*/base/*) printf '{"vulnerabilities":{%s}}' "$old" ;;
              *) printf '{"vulnerabilities":{%s,%s}}' "$old" "$new" ;;
            esac
            exit 1
            """);

        var run = repo.Scan();

        run.Exit.Should().Be(0, run.Output);
        var report = SecurityScanReport.Parse(run.Report)!;
        report.Scanners.Single(s => s.Name == "npm-audit").Status.Should().Be(SecurityScanner.Ran,
            "npm audit exits non-zero when it finds something; its JSON is what counts");
        report.Findings.Single(f => f.Package == "lodash").Preexisting.Should().BeTrue();
        var added = report.Findings.Single(f => f.Package == "minimist");
        added.Preexisting.Should().BeFalse();
        added.Rule.Should().Be("GHSA-new");
        added.File.Should().Be("package-lock.json");

        var decision = SecurityScanGate.Evaluate(report);
        decision.Status.Should().Be(SecurityScanGate.Blocked);
        decision.BlockingFindings.Should().ContainSingle().Which.Package.Should().Be("minimist");
        repo.Git("worktree list").Trim().Split('\n').Should().ContainSingle("the base checkout is removed after the scan");
    }

    [Test]
    public void OnlyPreexistingVulnerabilities_DoNotBlockTheBranch()
    {
        using var repo = ScanRepo.Create(baseFiles: new() { ["package-lock.json"] = "{}" });
        repo.Fake("npm", """
            printf '{"vulnerabilities":{"lodash":{"severity":"critical","range":"<4.17.21","via":[{"title":"Prototype pollution","url":"https://github.com/advisories/GHSA-old"}]}}}'
            exit 1
            """);

        var report = SecurityScanReport.Parse(repo.Scan().Report)!;

        report.Findings.Should().ContainSingle().Which.Preexisting.Should().BeTrue();
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Passed);
    }

    [Test]
    public void AnNpmAuditThatDoesNotAnswer_IsUnavailable()
    {
        using var repo = ScanRepo.Create(baseFiles: new() { ["package-lock.json"] = "{}" });
        repo.Fake("npm", "echo 'npm ERR! network' >&2; exit 1");

        var report = SecurityScanReport.Parse(repo.Scan().Report)!;

        report.Scanners.Single(s => s.Name == "npm-audit").Status.Should().Be(SecurityScanner.Unavailable);
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Unavailable,
            "a lockfile nobody could audit is not a clean lockfile");
    }

    [Test]
    public void ThePlatformsDependencyReview_ReportsWhatTheBranchAdds_AndCoversALocalScannerThatCouldNotRun()
    {
        using var repo = ScanRepo.Create(baseFiles: new() { ["package-lock.json"] = "{}" });
        repo.Fake("npm", "exit 1");
        repo.Fake("gh", """
            printf '%s' '[{"change_type":"added","manifest":"package-lock.json","ecosystem":"npm","name":"left-pad","version":"1.0.0","vulnerabilities":[{"severity":"moderate","advisory_ghsa_id":"GHSA-mod","advisory_summary":"ReDoS","advisory_url":"https://github.com/advisories/GHSA-mod"}]},{"change_type":"removed","manifest":"package-lock.json","name":"gone","version":"0.1.0","vulnerabilities":[{"severity":"critical","advisory_ghsa_id":"GHSA-gone","advisory_summary":"removed","advisory_url":"https://x"}]}]'
            """);

        var report = SecurityScanReport.Parse(repo.Scan(env: new() { ["GH_TOKEN"] = "x", ["GH_REPO"] = "acme/widgets" }).Report)!;

        report.Scanners.Single(s => s.Name == SecurityScanner.DependencyReview).Status.Should().Be(SecurityScanner.Ran);
        report.Findings.Should().ContainSingle("a removed dependency's advisory is not a finding")
            .Which.Should().BeEquivalentTo(new { Package = "left-pad", Severity = "moderate", Rule = "GHSA-mod" });
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Passed,
            "moderate does not block, and the platform review covers the lockfile npm could not audit");
    }

    [Test]
    public void ALockfileWithNoScanner_IsUnavailable_UnlessThePlatformReviewRan()
    {
        using var repo = ScanRepo.Create(baseFiles: new() { ["Cargo.lock"] = "" });

        var report = SecurityScanReport.Parse(repo.Scan().Report)!;

        report.Scanners.Single(s => s.Name == "other-ecosystems").Reason.Should().Contain("Cargo.lock");
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Unavailable);
    }

    [Test]
    public void WithoutTheBaseBranch_TheScanWritesNoReport_AndSaysWhy()
    {
        using var repo = ScanRepo.Create();
        repo.Git("update-ref -d refs/remotes/origin/main");

        var run = repo.Scan();

        run.Exit.Should().Be(70);
        run.Report.Should().BeNull("a scan that cannot tell what the branch adds reports nothing");
        File.ReadAllText(Path.Combine(repo.Dir, ".tamma", "agent-error.txt")).Should().Contain("cannot find the base branch");
    }

    // ── collect-results.sh ───────────────────────────────────────────────

    [Test]
    public void Collect_CarriesTheScanReportIntoTheResult_AndTheParserReadsIt()
    {
        using var repo = ScanRepo.Create();
        repo.Scan().Exit.Should().Be(0);

        var artifact = AgentResultArtifactParser.ParseResultJson(repo.Collect(agentOutcome: "success"))!;

        artifact.Success.Should().BeTrue();
        artifact.Task.Should().Be("security-scan");
        artifact.SecurityScan.Should().NotBeNull();
        artifact.SecurityScan!.Scanners.Should().Contain(s => s.Name == "gitleaks" && s.Status == SecurityScanner.Ran);
        artifact.Review.Should().BeNull();
    }

    [Test]
    public void Collect_AScanRunWithoutAReport_IsAFailedRun()
    {
        using var repo = ScanRepo.Create();

        var artifact = AgentResultArtifactParser.ParseResultJson(repo.Collect(agentOutcome: "success"))!;

        artifact.Success.Should().BeFalse("a scan with no report must never look like a clean scan");
        artifact.ErrorMessage.Should().Contain("produced no report");
        artifact.SecurityScan.Should().BeNull();
    }

    [Test]
    public void Collect_AnImplementRun_HasNoScanReport()
    {
        using var repo = ScanRepo.Create();

        var json = repo.Collect(agentOutcome: "success", task: "implement");

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("security_scan").ValueKind.Should().Be(JsonValueKind.Null);
        AgentResultArtifactParser.ParseResultJson(json)!.SecurityScan.Should().BeNull();
    }

    // ══ Harness ═══════════════════════════════════════════════════════════

    private sealed record ScanRun(int Exit, string? Report, string Log, string Output);

    /// <summary>A throwaway repository: a base commit on origin/main, a branch commit on top.</summary>
    private sealed class ScanRepo : IDisposable
    {
        private readonly DirectoryInfo _root;
        public string Dir { get; }
        private string Bin { get; }
        private string FakeLogPath { get; }

        private ScanRepo(DirectoryInfo root)
        {
            _root = root;
            Dir = Path.Combine(root.FullName, "repo");
            Bin = Path.Combine(root.FullName, "bin");
            FakeLogPath = Path.Combine(root.FullName, "fake.log");
            Directory.CreateDirectory(Dir);
            Directory.CreateDirectory(Bin);
        }

        public static ScanRepo Create(Dictionary<string, string>? baseFiles = null)
        {
            RequireTools();
            var repo = new ScanRepo(Directory.CreateTempSubdirectory("tamma-scan-test-"));
            repo.Git("init -q -b main .");
            repo.Git("config user.email scan@test.invalid");
            repo.Git("config user.name scan-test");
            File.WriteAllText(Path.Combine(repo.Dir, "README.md"), "base\n");
            foreach (var (path, content) in baseFiles ?? new())
                File.WriteAllText(Path.Combine(repo.Dir, path), content);
            repo.Git("add -A");
            repo.Git("commit -q -m base");
            repo.Git("update-ref refs/remotes/origin/main HEAD");
            repo.Git("checkout -q -b tamma/issue-42");
            Directory.CreateDirectory(Path.Combine(repo.Dir, "src"));
            File.WriteAllText(Path.Combine(repo.Dir, "src", "a.cs"), "class A {}\n");
            repo.Git("add -A");
            repo.Git("commit -q -m change");

            Directory.CreateDirectory(Path.Combine(repo.Dir, ".tamma"));
            File.WriteAllText(Path.Combine(repo.Dir, ".tamma", "plan.json"), "{\"baseBranch\":\"main\",\"prNumber\":7}");
            File.AppendAllText(Path.Combine(repo.Dir, ".git", "info", "exclude"), "/.tamma/\n");

            // Every scanner the script may call is a fake, so nothing on the machine leaks in.
            // Defaults: gitleaks finds nothing; everything else is "not working here".
            repo.Fake("gitleaks", """
                out=""; while [ $# -gt 0 ]; do [ "$1" = "--report-path" ] && out="$2"; shift; done
                printf '[]' > "$out"
                """);
            foreach (var tool in new[] { "gh", "npm", "dotnet", "semgrep" }) repo.Fake(tool, "exit 1");
            return repo;
        }

        public void Fake(string tool, string body)
        {
            var path = Path.Combine(Bin, tool);
            var lines = body.Replace("\r", "").Split('\n').Select(l => l.TrimStart());
            File.WriteAllText(path, "#!/usr/bin/env bash\n" + string.Join('\n', lines) + "\n");
            Run("chmod", new[] { "+x", path }, Dir, null);
        }

        public string[] FakeLog() => File.Exists(FakeLogPath) ? File.ReadAllLines(FakeLogPath) : Array.Empty<string>();

        public string Git(string args)
        {
            var (exit, output) = Run("git", args.Split(' '), Dir, null);
            exit.Should().Be(0, $"git {args}: {output}");
            return output;
        }

        private Dictionary<string, string> Env(Dictionary<string, string>? extra)
        {
            var env = new Dictionary<string, string>
            {
                ["PATH"] = Bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["TAMMA_DIR"] = ".tamma",
                ["RUNNER_TEMP"] = _root.FullName,
                ["FAKE_LOG"] = FakeLogPath,
                ["GH_TOKEN"] = "",
                ["GH_REPO"] = "",
                // semgrep is "installed but failing" by default; a missing one is the same status.
                ["TAMMA_SCAN_NO_DOWNLOAD"] = "true",
            };
            foreach (var (k, v) in extra ?? new()) env[k] = v;
            return env;
        }

        public ScanRun Scan(Dictionary<string, string>? env = null)
        {
            var (exit, output) = Run("bash", new[] { RunnerPath("scripts", "run-security-scan.sh") }, Dir, Env(env));
            var reportPath = Path.Combine(Dir, ".tamma", "security-scan.json");
            var logPath = Path.Combine(Dir, ".tamma", "agent.log");
            return new ScanRun(exit, File.Exists(reportPath) ? File.ReadAllText(reportPath) : null,
                File.Exists(logPath) ? File.ReadAllText(logPath) : "", output);
        }

        public string Collect(string agentOutcome, string task = "security-scan")
        {
            var (exit, output) = Run("bash", new[] { RunnerPath("scripts", "collect-results.sh") }, Dir, Env(new()
            {
                ["TAMMA_TASK"] = task,
                ["TAMMA_ISSUE_NUMBER"] = "42",
                ["TAMMA_BRANCH_NAME"] = "tamma/issue-42",
                ["TAMMA_SESSION_ID"] = "adl-42-scan-0",
                ["TAMMA_AGENT_PROVIDER"] = "tamma-scan",
                ["TAMMA_AGENT_OUTCOME"] = agentOutcome,
                ["TAMMA_PUSH_OUTCOME"] = "skipped",
            }));
            exit.Should().Be(0, output);
            return File.ReadAllText(Path.Combine(Dir, ".tamma", "result.json"));
        }

        public void Dispose()
        {
            try { _root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static (int Exit, string Output) Run(string file, string[] args, string cwd, Dictionary<string, string>? env)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env ?? new()) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit(120_000).Should().BeTrue($"{file} must finish");
        return (p.ExitCode, stdout.Result + stderr.Result);
    }

    private static void RequireTools()
    {
        foreach (var tool in new[] { "bash", "jq", "git" })
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(tool, "--version")
                    { RedirectStandardOutput = true, RedirectStandardError = true })!;
                p.WaitForExit();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Ignore($"{tool} is not installed; the runner's scan script needs it");
            }
        }
    }
}
