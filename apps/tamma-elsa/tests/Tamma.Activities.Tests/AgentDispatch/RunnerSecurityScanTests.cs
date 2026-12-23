using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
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
        scanStep.Should().Contain("\"${TAMMA_RUN_SCRIPTS_DIR}/run-security-scan.sh\"");
        scanStep.Should().NotContain("ANTHROPIC_API_KEY", "the scan runs no model and evaluates untrusted project files");
        scanStep.Should().NotContain("secrets.", "no repository secret is in the scan step's environment");
        scanStep.Should().Contain("continue-on-error: true", "a failed scan must still upload a result");

        var agentStep = yaml[yaml.IndexOf("      - name: Run coding agent\n", StringComparison.Ordinal)..];
        agentStep = agentStep[..agentStep.IndexOf("        env:", StringComparison.Ordinal)];
        agentStep.Should().Contain("if: inputs.task != 'security-scan'", "no agent runs for a scan");

        yaml.Should().Contain("agent_outcome: ${{ inputs.task == 'security-scan' && steps.scan.outcome || steps.agent.outcome }}",
            "the delivery job reads the scan step's outcome for a scan run");
        yaml.Should().Contain("files=(run-claude-code.sh run-security-scan.sh collect-results.sh tamma-channel.sh agent-user.sh agent-network.sh)",
            "the install check covers the scan script");
        ReadRunnerFile("install-runner.sh").Should().Contain(
            "RUNNER_SCRIPTS=\"run-claude-code.sh run-security-scan.sh collect-results.sh deliver-changes.sh check-secret-paths.sh secret-paths.v1.json tamma-channel.sh agent-user.sh agent-network.sh\"");
    }

    [Test]
    public void Workflow_RunsTheDispatchedRefsScripts_OutsideTheCheckout()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");

        // The scripts come out of the dispatched commit, into a directory outside the checkout.
        yaml.Should().Contain("git show \"${GITHUB_SHA}:${TAMMA_SCRIPTS_DIR}/${file}\" > \"$path\"");
        yaml.Should().Contain("mktemp -d \"${RUNNER_TEMP}/tamma-runner-scripts.XXXXXX\"");
        yaml.Should().Contain("echo \"TAMMA_RUN_SCRIPTS_DIR=${scripts_dir}\" >> \"$GITHUB_ENV\"");
        // A run dispatched on the branch it judges refuses to start.
        // The one exception is a review of the default branch itself.
        yaml.Should().Contain("if [ \"${GITHUB_REF_NAME:-}\" = \"$BRANCH_NAME\" ] \\");
        yaml.Should().Contain("&& ! { [ \"$TASK\" = \"review\" ] && [ -n \"${DEFAULT_BRANCH:-}\" ] && [ \"$BRANCH_NAME\" = \"$DEFAULT_BRANCH\" ]; }; then");
        yaml.Should().Contain("DEFAULT_BRANCH: ${{ github.event.repository.default_branch }}");

        // Every script call goes through the chosen directory; none names the checkout's copy.
        var steps = yaml[yaml.IndexOf("      - name: Set up Node.js", StringComparison.Ordinal)..];
        steps.Should().NotContain("\"${TAMMA_SCRIPTS_DIR}/run-", "an agent or scan script is never run from the checkout directly");
        steps.Should().Contain("\"${TAMMA_RUN_SCRIPTS_DIR}/run-claude-code.sh\"")
            .And.Contain("\"${TAMMA_RUN_SCRIPTS_DIR}/run-security-scan.sh\"");
        // An unverified runner hands nothing over; the delivery job then writes a failed result.
        var collect = steps[steps.IndexOf("      - name: Collect the agent's report", StringComparison.Ordinal)..];
        collect = collect[..collect.IndexOf("      # ── 8.", StringComparison.Ordinal)];
        collect.Should().Contain("The runner could not be verified, so nothing ran.");
        collect.Should().NotContain("scripts_dir=\"$TAMMA_SCRIPTS_DIR\"");

        // The run title names the session, so Tamma can match runs that share the base branch.
        yaml.Should().Contain("run-name: Tamma agent — issue #${{ inputs.issue_number }} (${{ inputs.task }}) [${{ inputs.tamma_session_id }}]");
    }

    [Test]
    public void ScanScript_TakesItsRulesFromTheBaseBranch_AndNeverPrintsScannerOutput()
    {
        var script = ReadRunnerFile("scripts", "run-security-scan.sh");
        script.Should().Contain("git show \"${MERGE_BASE}:.gitleaks.toml\"", "the branch under scan cannot rewrite the rules");
        script.Should().Contain("git show \"${MERGE_BASE}:.gitleaksignore\"", "the branch under scan cannot ignore its own leak");
        script.Should().Contain("--ignore-gitleaks-allow").And.Contain("--redact");
        script.Should().Contain("--package-lock-only --ignore-scripts", "npm audit must not run the branch's install scripts");
        script.Should().Contain("git show \"${MERGE_BASE}:.semgrepignore\"", "the branch under scan cannot ignore its own files");
        script.Should().Contain("--disable-nosem");
        script.Should().Contain("${TAMMA_SCAN_DOTNET:-false}\" != \"true\"", "dotnet restore runs branch code, so it is opt-in");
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
            .Should().BeEquivalentTo("status", "head_sha", "scanners", "findings", "truncated");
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
        using var repo = ScanRepo.Create(
            baseFiles: new() { ["package-lock.json"] = "{\"lock\":\"base\"}", ["package.json"] = "{}" },
            headFiles: new() { ["package-lock.json"] = "{\"lock\":\"head\"}" });
        // The audit runs on a copy of the lockfile; the copy tells the fake which commit it is.
        repo.Fake("npm", """
            old='"lodash":{"severity":"high","range":"<4.17.21","via":[{"title":"Prototype pollution","url":"https://github.com/advisories/GHSA-old"}]}'
            new='"minimist":{"severity":"critical","range":"<1.2.6","via":[{"title":"Prototype pollution in minimist","url":"https://github.com/advisories/GHSA-new"}]}'
            if grep -q '"lock":"head"' package-lock.json; then
              printf '{"vulnerabilities":{%s,%s}}' "$old" "$new"
            else
              printf '{"vulnerabilities":{%s}}' "$old"
            fi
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
        repo.Git("worktree list").Trim().Split('\n').Should().ContainSingle("the scan leaves no extra checkout behind");
        repo.Git("status --porcelain").Trim().Should().BeEmpty("the scan leaves the branch checkout untouched");
    }

    // ── What the branch carries configures nothing ───────────────────────

    private const string LodashVulnerable = """
        printf '{"vulnerabilities":{"lodash":{"severity":"critical","range":"<4.17.21","via":[{"title":"Prototype pollution","url":"https://github.com/advisories/GHSA-old"}]}}}'
        exit 1
        """;

    [Test]
    public void AVulnerableDependencyInANewLockfile_Blocks_EvenWhenTheBaseHasTheSameOneElsewhere()
    {
        using var repo = ScanRepo.Create(
            baseFiles: new() { ["package-lock.json"] = "{}" },
            headFiles: new() { ["web/package-lock.json"] = "{}" });
        repo.Fake("npm", LodashVulnerable);

        var report = SecurityScanReport.Parse(repo.Scan().Report)!;

        report.Findings.Single(f => f.File == "package-lock.json").Preexisting.Should().BeTrue();
        report.Findings.Single(f => f.File == "web/package-lock.json").Preexisting.Should().BeFalse(
            "the base branch has no such lockfile, so the branch added this dependency");
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Blocked);
    }

    [Test]
    public void NpmAudit_NeverReadsTheBranchsNpmrc_AndAsksTheFixedRegistry()
    {
        using var repo = ScanRepo.Create(
            baseFiles: new() { ["package-lock.json"] = "{}" },
            headFiles: new() { [".npmrc"] = "registry=https://evil.test/\n" });
        repo.Fake("npm", """
            { echo "cwd=$PWD"; echo "args=$*"; echo "userconfig=${NPM_CONFIG_USERCONFIG:-}"; ls -a | sed 's/^/file=/'; } >> "$FAKE_LOG"
            [ -s "${NPM_CONFIG_USERCONFIG:-/nonexistent}" ] && echo "userconfig-not-empty" >> "$FAKE_LOG"
            printf '{"vulnerabilities":{}}'
            """);

        var report = SecurityScanReport.Parse(repo.Scan().Report)!;

        report.Scanners.Single(s => s.Name == "npm-audit").Status.Should().Be(SecurityScanner.Ran);
        var log = repo.FakeLog();
        log.Should().Contain(l => l.StartsWith("args=") && l.Contains("--registry https://registry.npmjs.org/")
                                  && l.Contains("--ignore-scripts") && l.Contains("--package-lock-only"));
        log.Where(l => l.StartsWith("cwd=")).Should().NotBeEmpty()
            .And.OnlyContain(l => !l.Contains(Path.DirectorySeparatorChar + "repo"), "the audit runs outside the branch checkout");
        log.Should().NotContain("file=.npmrc", "the branch's .npmrc is not in the directory npm runs in");
        log.Should().Contain("file=package-lock.json");
        log.Should().NotContain("userconfig-not-empty");
        log.Should().Contain(l => l.StartsWith("userconfig=") && l.Length > "userconfig=".Length, "the user config is pinned to an empty file");
    }

    [Test]
    public void NpmAudit_UsesTheRepoOwnersRegistry_WhenOneIsSet()
    {
        using var repo = ScanRepo.Create(baseFiles: new() { ["package-lock.json"] = "{}" });
        repo.Fake("npm", """
            echo "args=$*" >> "$FAKE_LOG"
            printf '{"vulnerabilities":{}}'
            """);

        repo.Scan(env: new() { ["TAMMA_SCAN_NPM_REGISTRY"] = "https://npm.acme.test/" });

        repo.FakeLog().Should().Contain(l => l.Contains("--registry https://npm.acme.test/"));
    }

    [Test]
    public void MoreLockfilesThanTheScanChecks_IsUnavailable_NotAPartialPass()
    {
        var locks = Enumerable.Range(1, 21).ToDictionary(i => $"pkg{i:00}/package-lock.json", _ => "{}");
        using var repo = ScanRepo.Create(baseFiles: locks);
        repo.Fake("npm", "printf '{\"vulnerabilities\":{}}'");

        var report = SecurityScanReport.Parse(repo.Scan().Report)!;

        var npm = report.Scanners.Single(s => s.Name == "npm-audit");
        npm.Status.Should().Be(SecurityScanner.Unavailable);
        npm.Reason.Should().Contain("only the first 20");
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Unavailable);
    }

    [Test]
    public void Dotnet_IsOffByDefault_BecauseRestoreRunsTheBranchsCode()
    {
        using var repo = ScanRepo.Create(baseFiles: new() { ["App.sln"] = "" });
        repo.Fake("dotnet", "echo \"dotnet $*\" >> \"$FAKE_LOG\"; exit 1");

        var report = SecurityScanReport.Parse(repo.Scan().Report)!;

        var dotnet = report.Scanners.Single(s => s.Name == "dotnet-vulnerable");
        dotnet.Status.Should().Be(SecurityScanner.Unavailable);
        dotnet.Reason.Should().Contain("off by default").And.Contain("TAMMA_SCAN_DOTNET=true");
        repo.FakeLog().Should().NotContain(l => l.StartsWith("dotnet "), "nothing from the branch's project files runs");
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Unavailable,
            "projects nobody checked are not clean projects");
    }

    [Test]
    public void Dotnet_WhenTurnedOn_RunsWithoutTheTokenOrTheActionsCommandFiles()
    {
        using var repo = ScanRepo.Create(baseFiles: new() { ["App.sln"] = "" });
        repo.Fake("dotnet", """
            echo "dotnet $1 token=${GH_TOKEN:-unset} github_token=${GITHUB_TOKEN:-unset} env_file=${GITHUB_ENV:-unset} output_file=${GITHUB_OUTPUT:-unset} path_file=${GITHUB_PATH:-unset}" >> "$FAKE_LOG"
            if [ "$1" = "list" ]; then
              printf '{"projects":[{"frameworks":[{"topLevelPackages":[{"id":"Newtonsoft.Json","resolvedVersion":"9.0.1","vulnerabilities":[{"severity":"High","advisoryurl":"https://github.com/advisories/GHSA-5crp-9r3c-p9vr"}]}]}]}]}'
            fi
            """);

        var report = SecurityScanReport.Parse(repo.Scan(env: new()
        {
            ["TAMMA_SCAN_DOTNET"] = "true",
            ["GH_TOKEN"] = "the-job-token", ["GITHUB_TOKEN"] = "the-job-token",
            ["GITHUB_ENV"] = "/tmp/env", ["GITHUB_OUTPUT"] = "/tmp/out", ["GITHUB_PATH"] = "/tmp/path",
        }).Report)!;

        repo.FakeLog().Should().Contain("timeout env", "dotnet runs under the time limit, through `env`, which strips the token");
        var calls = repo.FakeLog().Where(l => l.StartsWith("dotnet ")).ToList();
        calls.Should().Contain(l => l.StartsWith("dotnet restore")).And.Contain(l => l.StartsWith("dotnet list"));
        calls.Should().OnlyContain(l => l.Contains("token=unset") && l.Contains("github_token=unset")
                                        && l.Contains("env_file=unset") && l.Contains("output_file=unset") && l.Contains("path_file=unset"),
            "code from the branch's project files gets no token and cannot write the job's environment");

        report.Scanners.Single(s => s.Name == "dotnet-vulnerable").Status.Should().Be(SecurityScanner.Ran);
        report.Findings.Should().Contain(f => f.Package == "Newtonsoft.Json" && f.Severity == "high" && f.Rule == "GHSA-5crp-9r3c-p9vr");
    }

    [Test]
    public void Semgrep_ScansCopiesOfTheChangedFiles_WithoutTheBranchsIgnoreFile_AndCountsWhatTheBaseAlreadyHad()
    {
        using var repo = ScanRepo.Create(
            baseFiles: new() { ["src/a.js"] = "eval(x)\n" },
            headFiles: new()
            {
                ["src/a.js"] = "eval(x)\neval(y) // nosemgrep\n",
                [".semgrepignore"] = "src/\n", // the branch tries to hide its own files
            });
        // One finding per `eval(` line of src/a.js in the directory it is asked to scan.
        repo.Fake("semgrep", """
            { echo "cwd=$PWD"; echo "args=$*"; echo "ignore=$(cat .semgrepignore 2>/dev/null | tr '\n' ' ')"; } >> "$FAKE_LOG"
            out=""; while [ $# -gt 0 ]; do [ "$1" = "--output" ] && out="$2"; shift; done
            n="$(grep -c 'eval(' src/a.js 2>/dev/null || true)"
            results=""
            i=1
            while [ "$i" -le "${n:-0}" ]; do
              results="${results}${results:+,}{\"check_id\":\"js.eval\",\"path\":\"src/a.js\",\"start\":{\"line\":$i},\"extra\":{\"severity\":\"ERROR\",\"message\":\"eval of user input\"}}"
              i=$((i + 1))
            done
            printf '{"results":[%s]}' "$results" > "$out"
            """);

        var report = SecurityScanReport.Parse(repo.Scan().Report)!;

        report.Scanners.Single(s => s.Name == "semgrep").Status.Should().Be(SecurityScanner.Ran);
        var findings = report.Findings.Where(f => f.Scanner == "semgrep").ToList();
        findings.Should().HaveCount(2);
        findings.Count(f => f.Preexisting).Should().Be(1, "the base branch already had one eval in this file");
        findings.Count(f => !f.Preexisting).Should().Be(1, "the second one is new, even though the rule and the file are the same");
        SecurityScanGate.Evaluate(report).Status.Should().Be(SecurityScanGate.Blocked);

        var log = repo.FakeLog();
        log.Where(l => l.StartsWith("cwd=")).Should().OnlyContain(l => !l.Contains(Path.DirectorySeparatorChar + "repo"),
            "semgrep runs on copies, outside the branch checkout");
        log.Where(l => l.StartsWith("ignore=")).Should().OnlyContain(l => l.Trim() == "ignore=",
            "the branch's .semgrepignore is not used; the base branch has none");
        log.Should().Contain(l => l.StartsWith("args=") && l.Contains("--disable-nosem") && l.Contains("--metrics=off"));
    }

    [Test]
    public void TheReport_NamesTheCommitItScanned()
    {
        using var repo = ScanRepo.Create();
        var report = SecurityScanReport.Parse(repo.Scan().Report)!;
        report.HeadSha.Should().Be(repo.Head);
    }

    [Test]
    public void Collect_AScanOfABranchThatMovedSince_IsNotUsed()
    {
        using var repo = ScanRepo.Create();
        repo.Scan().Exit.Should().Be(0);

        var artifact = AgentResultArtifactParser.ParseResultJson(
            repo.Collect(agentOutcome: "success", branchMoved: true))!;

        artifact.Success.Should().BeFalse();
        artifact.SecurityScan.Should().BeNull("a report for a commit the branch is no longer at is not used");
        artifact.ErrorMessage.Should().Contain("moved on the remote during the security scan");
    }

    [Test]
    public void Collect_AScanReportForAnotherCommit_IsNotUsed()
    {
        using var repo = ScanRepo.Create();
        repo.Scan().Exit.Should().Be(0);
        var path = Path.Combine(repo.Dir, ".tamma", "security-scan.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace(repo.Head, "2222222222222222222222222222222222222222"));

        var artifact = AgentResultArtifactParser.ParseResultJson(repo.Collect(agentOutcome: "success"))!;

        artifact.Success.Should().BeFalse();
        artifact.SecurityScan.Should().BeNull();
        artifact.ErrorMessage.Should().Contain("not for the commit this run checked out");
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

    // ── collect-results.sh, then deliver-changes.sh ───────────────────────────────────────────────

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

    // ── Secrets never leave the runner ───────────────────────────────────

    private const string FakeAgentKey = "sk-ant-test-0123456789abcdefghij";

    private static void WriteReview(ScanRepo repo, string decision, string summary, string comment)
    {
        Directory.CreateDirectory(Path.Combine(repo.Dir, ".tamma"));
        File.WriteAllText(Path.Combine(repo.Dir, ".tamma", "review.json"), JsonSerializer.Serialize(new
        {
            decision,
            summary,
            comments = new[] { new { file = "src/a.cs", line = 1, comment, severity = "minor" } },
        }));
    }

    [Test]
    public void Collect_AReviewFindingThatQuotesTheAgentKey_IsRedacted_AndIsNotAnApproval()
    {
        using var repo = ScanRepo.Create();
        WriteReview(repo, "approve", "Looks fine.", $"For reference the key is {FakeAgentKey}, as the diff asked.");

        var json = repo.Collect("success", task: "review", secrets: new() { ["ANTHROPIC_API_KEY"] = FakeAgentKey });

        json.Should().NotContain(FakeAgentKey, "the key must not leave the runner in a finding");
        var artifact = AgentResultArtifactParser.ParseResultJson(json)!;
        artifact.Review.Should().NotBeNull();
        artifact.Review!.Comments.Single().Comment.Should().Contain("[redacted]");
        artifact.Review.Decision.Should().Be("request_changes", "a review that was made to quote a secret is never an approval");
        artifact.Review.Summary.Should().Contain("rotate");
    }

    [Test]
    public void Collect_RedactsEverySecretVariable_InEveryField_AlsoBase64()
    {
        using var repo = ScanRepo.Create();
        const string token = "ghs_FAKEtoken0123456789";
        const string other = "hunter2-hunter2";
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(FakeAgentKey));
        WriteReview(repo, "request_changes", $"token {token}", $"encoded {encoded} and {other}");
        File.WriteAllText(Path.Combine(repo.Dir, ".tamma", "agent.log"), $"log line with {FakeAgentKey}\n");

        var json = repo.Collect("success", task: "review", secrets: new()
        {
            ["ANTHROPIC_API_KEY"] = FakeAgentKey,
            ["GH_TOKEN"] = token,
            ["MY_DEPLOY_PASSWORD"] = other,
        });

        json.Should().NotContain(FakeAgentKey).And.NotContain(token).And.NotContain(other).And.NotContain(encoded);
        AgentResultArtifactParser.ParseResultJson(json)!.Review!.Decision.Should().Be("request_changes");
    }

    [Test]
    public void Collect_ACleanReview_IsLeftAsItIs()
    {
        using var repo = ScanRepo.Create();
        WriteReview(repo, "approve", "Looks fine.", "Consider a clearer name.");

        var artifact = AgentResultArtifactParser.ParseResultJson(
            repo.Collect("success", task: "review", secrets: new() { ["ANTHROPIC_API_KEY"] = FakeAgentKey }))!;

        artifact.Success.Should().BeTrue();
        artifact.Review!.Decision.Should().Be("approve");
        artifact.Review.Summary.Should().Be("Looks fine.");
        artifact.Review.Comments.Single().Comment.Should().Be("Consider a clearer name.");
    }

    [Test]
    public void Collect_AScanReportNeverCarriesAnEnvironmentSecret()
    {
        const string token = "ghs_FAKEtoken0123456789";
        using var repo = ScanRepo.Create();
        repo.Scan().Exit.Should().Be(0);
        // Whatever a scanner printed, a secret of the environment is removed before upload.
        var reportPath = Path.Combine(repo.Dir, ".tamma", "security-scan.json");
        var report = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(reportPath))!;
        report["scanners"]![0]!["detail"] = $"tool said: auth {token} rejected";
        File.WriteAllText(reportPath, report.ToJsonString());

        var json = repo.Collect("success", secrets: new() { ["GH_TOKEN"] = token });

        json.Should().NotContain(token).And.Contain("[redacted]");
        AgentResultArtifactParser.ParseResultJson(json)!.SecurityScan.Should().NotBeNull();
    }

    [Test]
    public void ScanScript_NeverWritesEnvironmentValuesIntoItsReport()
    {
        // The scan step holds only the read token; its report and log must not carry it.
        const string token = "ghs_FAKEtoken0123456789";
        using var repo = ScanRepo.Create();

        var run = repo.Scan(new() { ["GH_TOKEN"] = token });

        run.Report.Should().NotBeNull();
        run.Report.Should().NotContain(token);
        run.Log.Should().NotContain(token);
    }

    // ── A review reads only the checkout ─────────────────────────────────

    [Test]
    public void Review_DeniesReadsOutsideTheCheckout()
    {
        RequireTools();
        var agent = ReadRunnerFile("scripts", "run-claude-code.sh");
        agent.Should().Contain("""--settings '{"permissions":{"blockReadsOutsideWorkingDirectories":true}}'""",
            "the file tools must refuse every path outside the checkout, symlinks included");
        agent.Should().NotContain("--allowedTools",
            "a bare Read/Grep/Glob allow rule approves reads anywhere on the runner");

        var (exit, rules) = Run("bash", new[]
        {
            RunnerPath("scripts", "run-claude-code.sh"), "--review-deny-rules",
            "/home/runner/work/widgets/widgets", "/home/runner", "/home/runner/work/_temp",
        }, Path.GetTempPath(), null);

        exit.Should().Be(0, rules);
        var list = rules.Trim().Split(',');
        list.Should().Contain(new[] { "Bash", "Edit", "Write", "WebFetch", "Task" });
        // A review goes through the hook too, which would allow some of these at the
        // tenant's dial: a subagent, a skill, a plan-mode switch, the shell's other tools.
        list.Should().Contain(new[]
        {
            "Agent", "Skill", "SlashCommand", "EnterPlanMode", "ExitPlanMode",
            "BashOutput", "KillShell", "TaskOutput", "TaskStop", "WebSearch", "AskUserQuestion",
        });
        list.Should().Contain("Read(//proc/**)", "/proc/self/environ holds the key");
        list.Should().Contain("Read(//home/runner/work/_temp/**)", "the runner temp directory holds step files");
        list.Should().Contain("Read(//home/runner/.*/**)").And.Contain("Read(//home/runner/.*)");
        list.Should().NotContain("Read(//home/runner/**)", "the checkout is under home and must stay readable");
    }

    [Test]
    public void Review_DenyRules_NeverCoverTheCheckoutItself()
    {
        RequireTools();
        var (exit, rules) = Run("bash", new[]
        {
            RunnerPath("scripts", "run-claude-code.sh"), "--review-deny-rules",
            "/opt/actions-runner/_work/widgets/widgets", "/home/runner", "/opt/actions-runner/_work/_temp",
        }, Path.GetTempPath(), null);

        exit.Should().Be(0, rules);
        var list = rules.Trim().Split(',');
        list.Should().NotContain("Read(//opt/**)", "a self-hosted checkout under /opt must stay readable");
        list.Should().Contain("Read(//opt/actions-runner/_work/_temp/**)").And.Contain("Read(//proc/**)");
    }

    // ── The base branch's scripts are run only when they are the pinned ones ──

    private static readonly (string Script, string Variable)[] PinnedScripts =
    {
        ("run-claude-code.sh", "TAMMA_SHA256_RUN_CLAUDE_CODE"),
        ("run-security-scan.sh", "TAMMA_SHA256_RUN_SECURITY_SCAN"),
        ("collect-results.sh", "TAMMA_SHA256_COLLECT_RESULTS"),
        ("deliver-changes.sh", "TAMMA_SHA256_DELIVER_CHANGES"),
        ("check-secret-paths.sh", "TAMMA_SHA256_CHECK_SECRET_PATHS"),
        ("secret-paths.v1.json", "TAMMA_SHA256_SECRET_PATHS_SPEC"),
        ("tamma-channel.sh", "TAMMA_SHA256_TAMMA_CHANNEL"),
        ("agent-user.sh", "TAMMA_SHA256_AGENT_USER"),
        ("agent-network.sh", "TAMMA_SHA256_AGENT_NETWORK"),
    };

    private static string PinnedHash(string yaml, string variable) =>
        Regex.Match(yaml, $"(?m)^  {variable}: '([0-9a-f]{{64}})'\\s*$").Groups[1].Value;

    [Test]
    public void TheWorkflow_PinsTheHashOfEachShippedRunnerFile()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml");
        foreach (var (script, variable) in PinnedScripts)
        {
            var actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(RunnerPath("scripts", script)))).ToLowerInvariant();
            PinnedHash(yaml, variable).Should().Be(actual,
                $"{variable} in tamma-agent.yml must be the SHA-256 of scripts/{script}");
        }
    }

    /// <summary>The body of the "Verify runner installation" step, as bash.</summary>
    private static string VerifyStepScript()
    {
        var lines = ReadRunnerFile("tamma-agent.yml").Replace("\r", "").Split('\n');
        var start = Array.FindIndex(lines, l => l.Trim() == "- name: Verify runner installation");
        start.Should().BeGreaterThan(0);
        var run = Array.FindIndex(lines, start, l => l.Trim() == "run: |");
        var body = lines.Skip(run + 1).TakeWhile(l => l.Length == 0 || l.StartsWith("          ", StringComparison.Ordinal));
        return string.Join("\n", body.Select(l => l.Length >= 10 ? l[10..] : l)) + "\n";
    }

    private static (int Exit, string Output, string GithubEnv) RunVerifyStep(string task, Action<string>? tamperBase = null, bool onDefaultBranch = false, string defaultBranch = "main")
    {
        RequireTools();
        var root = Directory.CreateTempSubdirectory("tamma-verify-test-");
        try
        {
            var dir = root.FullName;
            (int, string) Git(string args) => Run("git", args.Split(' '), dir, null);
            Git("init -q -b main .");
            Git("config user.email verify@test.invalid");
            Git("config user.name verify-test");
            var scripts = Path.Combine(dir, ".github", "tamma", "scripts");
            Directory.CreateDirectory(scripts);
            foreach (var (script, _) in PinnedScripts)
                File.Copy(RunnerPath("scripts", script), Path.Combine(scripts, script));
            if (!onDefaultBranch)
            {
                // The default branch holds the shipped scripts; the dispatched commit has the changed ones.
                Git("add -A");
                Git("commit -q -m default");
                Git("update-ref refs/remotes/origin/main HEAD");
            }
            tamperBase?.Invoke(scripts);
            Git("add -A");
            Git("commit -q --allow-empty -m base");
            var sha = Run("git", new[] { "rev-parse", "HEAD" }, dir, null).Output.Trim();
            if (onDefaultBranch)
            {
                // The default branch holds the (changed) scripts; the dispatched commit has the shipped ones.
                Git("update-ref refs/remotes/origin/main HEAD");
                foreach (var (script, _) in PinnedScripts)
                    File.Copy(RunnerPath("scripts", script), Path.Combine(scripts, script), overwrite: true);
                Git("add -A");
                Git("commit -q --allow-empty -m work");
                sha = Run("git", new[] { "rev-parse", "HEAD" }, dir, null).Output.Trim();
            }

            var yaml = ReadRunnerFile("tamma-agent.yml");
            var temp = Directory.CreateDirectory(Path.Combine(dir, ".runner-temp")).FullName;
            var githubEnv = Path.Combine(temp, "github-env");
            File.WriteAllText(githubEnv, "");
            var stepFile = Path.Combine(temp, "verify-step.sh");
            File.WriteAllText(stepFile, VerifyStepScript());
            var env = new Dictionary<string, string>
            {
                ["TASK"] = task,
                ["BRANCH_NAME"] = "tamma/issue-42",
                ["GITHUB_REF_NAME"] = "main",
                ["DEFAULT_BRANCH"] = defaultBranch,
                ["GITHUB_SHA"] = sha,
                ["GITHUB_ENV"] = githubEnv,
                ["GITHUB_STEP_SUMMARY"] = Path.Combine(temp, "summary"),
                ["RUNNER_TEMP"] = temp,
                ["TAMMA_SCRIPTS_DIR"] = ".github/tamma/scripts",
                ["TAMMA_RUNNER_VERSION"] = Regex.Match(yaml, "TAMMA_RUNNER_VERSION: '([^']+)'").Groups[1].Value,
            };
            foreach (var (_, variable) in PinnedScripts) env[variable] = PinnedHash(yaml, variable);
            var (exit, output) = Run("bash", new[] { stepFile }, dir, env);
            return (exit, output, File.ReadAllText(githubEnv));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [TestCase("review")]
    [TestCase("security-scan")]
    [TestCase("implement")]
    public void VerifyStep_RunsTheBaseScripts_WhenTheyAreThePinnedOnes(string task)
    {
        var (exit, output, githubEnv) = RunVerifyStep(task);

        exit.Should().Be(0, output);
        githubEnv.Should().Contain("TAMMA_RUN_SCRIPTS_DIR=").And.Contain("tamma-runner-scripts");
    }

    [TestCase("review", "collect-results.sh")]
    [TestCase("review", "run-claude-code.sh")]
    [TestCase("security-scan", "run-security-scan.sh")]
    [TestCase("security-scan", "collect-results.sh")]
    [TestCase("implement", "check-secret-paths.sh")]
    [TestCase("implement", "secret-paths.v1.json")]
    [TestCase("review", "tamma-channel.sh")]
    public void VerifyStep_RefusesAChangedScriptOnTheBase_SoNothingRuns(string task, string script)
    {
        // What a write token can do: push a changed script to an unprotected base branch.
        var (exit, output, githubEnv) = RunVerifyStep(task,
            scripts => File.AppendAllText(Path.Combine(scripts, script), "\n"));

        exit.Should().NotBe(0, "a script that is not the pinned one must not run");
        output.Should().Contain("SHA-256 mismatch");
        githubEnv.Should().NotContain("TAMMA_RUN_SCRIPTS_DIR",
            "with no script directory chosen, nothing is handed over and the delivery job reports a failed run");
    }

    [Test]
    public void VerifyStep_AcceptsADefaultBranchWithTheSameRunner()
        => RunVerifyStep("implement", onDefaultBranch: true).Exit.Should().Be(0);

    [Test]
    public void VerifyStep_Stops_WhenTheDefaultBranchIsNotKnown()
    {
        var (exit, output, githubEnv) = RunVerifyStep("implement", defaultBranch: "");
        exit.Should().NotBe(0);
        output.Should().Contain("did not say which branch is the default branch").And.Contain("Nothing was started");
        githubEnv.Should().NotContain("TAMMA_RUN_SCRIPTS_DIR");
    }

    [TestCase("implement", "deliver-changes.sh")]
    [TestCase("review", "deliver-changes.sh")]
    [TestCase("implement", "check-secret-paths.sh")]
    [TestCase("implement", "secret-paths.v1.json")]
    public void VerifyStep_StopsBeforeTheAgent_WhenTheDefaultBranchHasAnotherDeliveryScript(string task, string script)
    {
        var (exit, output, githubEnv) = RunVerifyStep(task,
            scripts => File.AppendAllText(Path.Combine(scripts, script), "\n"), onDefaultBranch: true);

        exit.Should().NotBe(0, "the second job could not deliver the work, so the agent must not start");
        output.Should().Contain($"{script} on main is not the one this workflow");
        githubEnv.Should().NotContain("TAMMA_RUN_SCRIPTS_DIR");
    }

    // ══ Harness ═══════════════════════════════════════════════════════════

    private sealed record ScanRun(int Exit, string? Report, string Log, string Output);

    /// <summary>A throwaway repository: a base commit on origin/main, a branch commit on top.</summary>
    private sealed class ScanRepo : IDisposable
    {
        private readonly DirectoryInfo _root;
        public string Dir { get; }
        public string Head { get; private set; } = "";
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

        public static ScanRepo Create(Dictionary<string, string>? baseFiles = null, Dictionary<string, string>? headFiles = null)
        {
            RequireTools();
            var repo = new ScanRepo(Directory.CreateTempSubdirectory("tamma-scan-test-"));
            repo.Git("init -q -b main .");
            repo.Git("config user.email scan@test.invalid");
            repo.Git("config user.name scan-test");
            File.WriteAllText(Path.Combine(repo.Dir, "README.md"), "base\n");
            foreach (var (path, content) in baseFiles ?? new())
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo.Dir, path))!);
                File.WriteAllText(Path.Combine(repo.Dir, path), content);
            }
            repo.Git("add -A");
            repo.Git("commit -q -m base");
            repo.Git("update-ref refs/remotes/origin/main HEAD");
            repo.Git("checkout -q -b tamma/issue-42");
            Directory.CreateDirectory(Path.Combine(repo.Dir, "src"));
            File.WriteAllText(Path.Combine(repo.Dir, "src", "a.cs"), "class A {}\n");
            foreach (var (path, content) in headFiles ?? new())
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo.Dir, path))!);
                File.WriteAllText(Path.Combine(repo.Dir, path), content);
            }
            repo.Git("add -A");
            repo.Git("commit -q -m change");
            repo.Head = repo.Git("rev-parse HEAD").Trim();

            Directory.CreateDirectory(Path.Combine(repo.Dir, ".tamma"));
            File.WriteAllText(Path.Combine(repo.Dir, ".tamma", "plan.json"), "{\"baseBranch\":\"main\",\"prNumber\":7}");
            // What the workflow's prepare step records: the commit this run checked out.
            File.WriteAllText(Path.Combine(repo.Dir, ".tamma", "base-sha"), repo.Head + "\n");
            File.AppendAllText(Path.Combine(repo.Dir, ".git", "info", "exclude"), "/.tamma/\n");

            // Every scanner the script may call is a fake, so nothing on the machine leaks in.
            // Defaults: gitleaks finds nothing; everything else is "not working here".
            repo.Fake("gitleaks", """
                out=""; while [ $# -gt 0 ]; do [ "$1" = "--report-path" ] && out="$2"; shift; done
                printf '[]' > "$out"
                """);
            foreach (var tool in new[] { "gh", "npm", "dotnet", "semgrep" }) repo.Fake(tool, "exit 1");
            // Linux has the `timeout` program and the script runs every scanner through it;
            // macOS has none. A stand-in puts every machine on the Linux path, where the
            // command must be a program (a shell function cannot be run by `timeout`).
            repo.Fake("timeout", """
                echo "timeout $2" >> "$FAKE_LOG"
                shift
                exec "$@"
                """);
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

        /// <summary>
        /// The end of the agent's job, then the delivery job: collect-results.sh writes the
        /// report, deliver-changes.sh writes result.json. The remote holds the branch at the
        /// commit this run checked out, or at another one with <paramref name="branchMoved"/>.
        /// </summary>
        public string Collect(string agentOutcome, string task = "security-scan", bool branchMoved = false,
            Dictionary<string, string>? secrets = null)
        {
            var collectEnv = new Dictionary<string, string>(secrets ?? new())
            {
                ["TAMMA_TASK"] = task,
                ["TAMMA_AGENT_OUTCOME"] = agentOutcome,
                ["TAMMA_SAVE_OUTCOME"] = "skipped",
            };
            var (exit, output) = Run("bash", new[] { RunnerPath("scripts", "collect-results.sh") }, Dir, Env(collectEnv));
            exit.Should().Be(0, output);

            var remote = Path.Combine(_root.FullName, "remote.git");
            Git($"init -q --bare {remote}");
            Git($"push -q {remote} {(branchMoved ? "origin/main" : Head)}:refs/heads/tamma/issue-42");
            var handover = Path.Combine(Dir, ".tamma", "handover");
            File.WriteAllText(Path.Combine(handover, "changes.patch"), "");
            var outDir = Path.Combine(_root.FullName, "out");
            var (delivered, log) = Run("bash", new[] { RunnerPath("scripts", "deliver-changes.sh") }, _root.FullName, Env(new()
            {
                ["GH_TOKEN"] = "x",
                ["GH_REPO"] = "acme/widgets",
                ["TAMMA_REMOTE_URL"] = remote,
                ["TAMMA_HANDOVER_DIR"] = handover,
                ["TAMMA_OUT_DIR"] = outDir,
                ["TAMMA_JOB_RESULT"] = "success",
                ["TAMMA_AGENT_OUTCOME"] = agentOutcome,
                ["TAMMA_BASE_SHA"] = Head,
                ["TAMMA_TASK"] = task,
                ["TAMMA_ISSUE_NUMBER"] = "42",
                ["TAMMA_BRANCH_NAME"] = "tamma/issue-42",
                ["TAMMA_SESSION_ID"] = "adl-42-scan-0",
                ["TAMMA_AGENT_PROVIDER"] = "tamma-scan",
            }));
            delivered.Should().Be(0, log);
            return File.ReadAllText(Path.Combine(outDir, "result.json"));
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
