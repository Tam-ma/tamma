using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Debug;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Tests.Debug;

/// <summary>
/// Story D15-8 — real temporary git repository tests proving that
/// <see cref="CollectGitHistoryActivity"/> and <see cref="CollectRelevantCodeActivity"/>
/// return real commits, real <c>git blame</c> entries, and real bounded <c>file:line</c>
/// code snippets (zero simulated blame / placeholder snippets), and that path traversal,
/// escaping symlinks, secret files, and invalid/missing git refs fail closed cleanly.
/// </summary>
[TestFixture]
public class DebugRealGitAndCodeReadsTests
{
    private string _sandboxDir = null!;
    private string _repoDir = null!;
    private string _outsideFile = null!;
    private string _outsideDir = null!;
    private string _commit1Sha = null!;
    private string _commit2Sha = null!;
    private string _featureCommitSha = null!;
    private string _defaultBranch = null!;

    [SetUp]
    public void SetUp()
    {
        _sandboxDir = Path.Combine(
            Path.GetTempPath(),
            $"tamma-d15-8-debug-test-{Guid.NewGuid():N}");
        _repoDir = Path.Combine(_sandboxDir, "repo");
        _outsideDir = Path.Combine(_sandboxDir, "outside");
        Directory.CreateDirectory(_repoDir);
        Directory.CreateDirectory(_outsideDir);

        _outsideFile = Path.Combine(_sandboxDir, "outside-secret.txt");
        File.WriteAllText(_outsideFile, "TOP_SECRET_OUTSIDE_CONTENT\nDO_NOT_LEAK\n");
        File.WriteAllText(
            Path.Combine(_outsideDir, "escaped.txt"),
            "ESCAPED_DIR_SECRET_CONTENT\n");

        RunGit(_repoDir, "init");
        RunGit(_repoDir, "config", "user.name", "Alice Debugger");
        RunGit(_repoDir, "config", "user.email", "alice@example.com");

        // Commit 1: initial calculator + test + long file
        Directory.CreateDirectory(Path.Combine(_repoDir, "src"));
        Directory.CreateDirectory(Path.Combine(_repoDir, "tests"));

        File.WriteAllText(
            Path.Combine(_repoDir, "src", "Calculator.cs"),
            string.Join('\n',
                "namespace Demo;",
                "public class Calculator",
                "{",
                "    public int Divide(int a, int b)",
                "    {",
                "        return a / b;",
                "    }",
                "}") + "\n");

        File.WriteAllText(
            Path.Combine(_repoDir, "tests", "CalculatorTests.cs"),
            string.Join('\n',
                "namespace Demo.Tests;",
                "public class CalculatorTests",
                "{",
                "    public void Divide_ByZero_Throws() { }",
                "}") + "\n");

        var longLines = Enumerable.Range(1, 150)
            .Select(i => $"// line {i}: marker_{i:D3}")
            .ToArray();
        File.WriteAllText(
            Path.Combine(_repoDir, "src", "LongFile.cs"),
            string.Join('\n', longLines) + "\n");

        RunGit(_repoDir, "add", ".");
        RunGit(_repoDir, "commit", "-m", "feat: add initial Calculator");
        _commit1Sha = RunGit(_repoDir, "rev-parse", "HEAD").Trim();
        _defaultBranch = RunGit(_repoDir, "rev-parse", "--abbrev-ref", "HEAD").Trim();

        // Commit 2: second author modifies Calculator.cs line 6
        RunGit(_repoDir, "config", "user.name", "Bob Maintainer");
        RunGit(_repoDir, "config", "user.email", "bob@example.com");
        File.WriteAllText(
            Path.Combine(_repoDir, "src", "Calculator.cs"),
            string.Join('\n',
                "namespace Demo;",
                "public class Calculator",
                "{",
                "    public int Divide(int a, int b)",
                "    {",
                "        if (b == 0) throw new DivideByZeroException(\"b was zero\");",
                "        return a / b;",
                "    }",
                "}") + "\n");
        RunGit(_repoDir, "add", "src/Calculator.cs");
        RunGit(_repoDir, "commit", "-m", "fix: guard zero divisor in Calculator");
        _commit2Sha = RunGit(_repoDir, "rev-parse", "HEAD").Trim();

        // Feature branch with a branch-only file and commit, then switch back to default branch
        RunGit(_repoDir, "checkout", "-b", "feat/branch-only");
        File.WriteAllText(
            Path.Combine(_repoDir, "src", "BranchOnly.cs"),
            "namespace Demo;\npublic static class BranchOnly { public const int Answer = 42; }\n");
        RunGit(_repoDir, "add", "src/BranchOnly.cs");
        RunGit(_repoDir, "commit", "-m", "feat: add BranchOnly helper");
        _featureCommitSha = RunGit(_repoDir, "rev-parse", "HEAD").Trim();
        RunGit(_repoDir, "checkout", _defaultBranch);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_sandboxDir))
                Directory.Delete(_sandboxDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp repo
        }
    }

    // =========================================================================
    // CollectGitHistoryActivity — Real git log & git blame
    // =========================================================================

    [Test]
    public async Task CollectGitHistory_RealRepo_ReturnsRealCommitsAndRealBlame_NoSimulatedStrings()
    {
        var activity = new CollectGitHistoryActivity();

        var result = await activity.CollectAsync(
            repositoryUrl: _repoDir,
            branchName: _defaultBranch,
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: _repoDir,
            relevantFiles: new[] { "src/Calculator.cs:6" },
            correlationId: "corr-1",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        var short1 = _commit1Sha[..7];
        var short2 = _commit2Sha[..7];

        result.RecentCommits.Should().HaveCount(2);
        result.RecentCommits[0].Should().Contain(short2);
        result.RecentCommits[0].Should().Contain("Bob Maintainer");
        result.RecentCommits[0].Should().Contain("fix: guard zero divisor in Calculator");
        result.RecentCommits[1].Should().Contain(short1);
        result.RecentCommits[1].Should().Contain("Alice Debugger");
        result.RecentCommits[1].Should().Contain("feat: add initial Calculator");

        result.DiffSummary.Should().StartWith("2 commits,");
        result.DiffSummary.Should().Contain("src/Calculator.cs");

        result.BlameInfo.Should().NotBeEmpty();
        result.BlameInfo.Should().Contain(line =>
            line.Contains("src/Calculator.cs:6", StringComparison.Ordinal)
            && line.Contains(short2, StringComparison.Ordinal)
            && line.Contains("Bob Maintainer", StringComparison.Ordinal)
            && line.Contains("DivideByZeroException", StringComparison.Ordinal));
        result.BlameInfo.Should().Contain(line =>
            line.Contains("src/Calculator.cs:1", StringComparison.Ordinal)
            && line.Contains(short1, StringComparison.Ordinal)
            && line.Contains("Alice Debugger", StringComparison.Ordinal));

        // Zero simulated blame strings.
        result.BlameInfo.Should().NotContain(l => l.Contains("last modified", StringComparison.OrdinalIgnoreCase));
        result.BlameInfo.Should().NotContain(l => l.Contains("simulated", StringComparison.OrdinalIgnoreCase));
    }

    [Test]
    public async Task CollectGitHistory_NonCheckedOutBranch_ReadsExactBranchCommitsAndBlame()
    {
        var activity = new CollectGitHistoryActivity();

        var result = await activity.CollectAsync(
            repositoryUrl: _repoDir,
            branchName: "feat/branch-only",
            mode: "BugInvestigation",
            tenantId: null,
            workspaceRoot: _repoDir,
            relevantFiles: new[] { "src/BranchOnly.cs" },
            correlationId: "corr-branch",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        var shortFeature = _featureCommitSha[..7];

        result.RecentCommits.Should().HaveCount(3);
        result.RecentCommits[0].Should().Contain(shortFeature);
        result.RecentCommits[0].Should().Contain("feat: add BranchOnly helper");
        result.BlameInfo.Should().Contain(line =>
            line.Contains("src/BranchOnly.cs:2", StringComparison.Ordinal)
            && line.Contains(shortFeature, StringComparison.Ordinal)
            && line.Contains("Answer = 42", StringComparison.Ordinal));
    }

    [TestCase("does-not-exist-branch")]
    [TestCase("--exec=evil")]
    [TestCase("main..HEAD")]
    [TestCase("HEAD@{0}")]
    [TestCase("HEAD:src/Calculator.cs")]
    [TestCase("../refs/heads/main")]
    public async Task CollectGitHistory_InvalidOrMissingRef_FailsClosedCleanly(string badRef)
    {
        var activity = new CollectGitHistoryActivity();

        var result = await activity.CollectAsync(
            repositoryUrl: _repoDir,
            branchName: badRef,
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: _repoDir,
            relevantFiles: new[] { "src/Calculator.cs" },
            correlationId: "corr-bad-ref",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        result.RecentCommits.Should().BeEmpty();
        result.BlameInfo.Should().BeEmpty();
        result.DiffSummary.Should().StartWith("Git history collection failed:");
    }

    [Test]
    public async Task CollectGitHistory_PathTraversalAndSymlinkEscapeAndSecretFiles_RefusedInBlame()
    {
        // Create an escaping file symlink and a secret .env file inside the repo.
        var evilLink = Path.Combine(_repoDir, "src", "evil-link.txt");
        File.CreateSymbolicLink(evilLink, _outsideFile);

        var envFile = Path.Combine(_repoDir, ".env");
        File.WriteAllText(envFile, "API_KEY=super-secret-value\n");
        RunGit(_repoDir, "add", "-f", ".env");
        RunGit(_repoDir, "commit", "-m", "chore: add env for secret-guard test");

        var activity = new CollectGitHistoryActivity();
        var result = await activity.CollectAsync(
            repositoryUrl: _repoDir,
            branchName: _defaultBranch,
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: _repoDir,
            relevantFiles: new[]
            {
                "../outside-secret.txt",
                "src/../../outside-secret.txt",
                _outsideFile,
                "src/evil-link.txt",
                ".env",
                ".git/config"
            },
            correlationId: "corr-traversal",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        result.BlameInfo.Should().NotContain(l => l.Contains("TOP_SECRET_OUTSIDE_CONTENT", StringComparison.Ordinal));
        result.BlameInfo.Should().NotContain(l => l.Contains("super-secret-value", StringComparison.Ordinal));
        result.BlameInfo.Should().NotContain(l => l.Contains("outside-secret.txt", StringComparison.Ordinal));
        result.BlameInfo.Should().NotContain(l => l.Contains(".env:", StringComparison.Ordinal));
        result.BlameInfo.Should().NotContain(l => l.Contains(".git/config", StringComparison.Ordinal));
    }

    [Test]
    public async Task CollectGitHistory_NonExistentWorkspaceRoot_FailsClosed()
    {
        var activity = new CollectGitHistoryActivity();
        var missingPath = Path.Combine(_sandboxDir, "does-not-exist");

        var result = await activity.CollectAsync(
            repositoryUrl: "owner/repo",
            branchName: "main",
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: missingPath,
            relevantFiles: null,
            correlationId: "corr-missing-ws",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        result.RecentCommits.Should().BeEmpty();
        result.BlameInfo.Should().BeEmpty();
        result.DiffSummary.Should().StartWith("Git history collection failed:");
    }

    [Test]
    public async Task CollectGitHistory_RemoteMediationWithoutLocalCheckout_NeverFabricatesSimulatedBlame()
    {
        var apiClientMock = new Mock<TammaApiClient>(
            new HttpClient(), NullLogger<TammaApiClient>.Instance, null!, null!);

        apiClientMock
            .Setup(c => c.GetCommitsAsync(
                "acme/widget", "main", It.IsAny<DateTime?>(), "corr-remote", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitCallResponse
            {
                Success = true,
                Commits = new List<GitCommitSummaryDto>
                {
                    new()
                    {
                        Sha = "1234567890abcdef1234567890abcdef12345678",
                        Author = "Remote Dev",
                        Message = "fix: real remote commit",
                        Timestamp = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc),
                        Additions = 4,
                        Deletions = 1,
                        Files = new[] { "src/App.cs" }
                    }
                }
            });

        var activity = new CollectGitHistoryActivity(
            NullLogger<CollectGitHistoryActivity>.Instance,
            apiClientMock.Object);

        var result = await activity.CollectAsync(
            repositoryUrl: "acme/widget",
            branchName: "main",
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: null,
            relevantFiles: null,
            correlationId: "corr-remote",
            apiClient: apiClientMock.Object,
            configuration: null,
            ct: CancellationToken.None);

        result.RecentCommits.Should().ContainSingle()
            .Which.Should().Contain("[1234567]").And.Contain("fix: real remote commit");
        result.BlameInfo.Should().BeEmpty("no local checkout exists, so simulated blame must never be fabricated");
    }

    // =========================================================================
    // CollectRelevantCodeActivity — Real bounded file reads & containment
    // =========================================================================

    [Test]
    public async Task CollectRelevantCode_RealRepo_ReturnsRealFileLineSnippets_NoPlaceholderText()
    {
        var activity = new CollectRelevantCodeActivity();

        var result = await activity.CollectAsync(
            relevantFiles: new[] { "src/Calculator.cs" },
            repositoryUrl: _repoDir,
            branchName: _defaultBranch,
            mode: "TddFailure",
            tenantId: null,
            workspaceRoot: _repoDir,
            maxLinesPerFile: 100,
            correlationId: "corr-code-1",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        result.FilePaths.Should().Contain("src/Calculator.cs");
        result.RecentChanges.Should().Contain(c => c.Contains("src/Calculator.cs", StringComparison.Ordinal));

        // TddFailure prioritizes non-test files ahead of test files.
        var calcIndex = result.FilePaths.IndexOf("src/Calculator.cs");
        var testIndex = result.FilePaths.IndexOf("tests/CalculatorTests.cs");
        calcIndex.Should().BeGreaterThanOrEqualTo(0);
        testIndex.Should().BeGreaterThan(calcIndex);

        var calcSnippet = result.Snippets.Single(s => s.FilePath == "src/Calculator.cs");
        calcSnippet.StartLine.Should().Be(1);
        calcSnippet.EndLine.Should().Be(9);
        calcSnippet.Content.Should().Contain("src/Calculator.cs:1: namespace Demo;");
        calcSnippet.Content.Should().Contain("src/Calculator.cs:6:         if (b == 0) throw new DivideByZeroException(\"b was zero\");");

        // Zero placeholder strings anywhere.
        result.Snippets.Should().NotContain(s =>
            s.Content.Contains("retrieved via GitHub API", StringComparison.OrdinalIgnoreCase)
            || s.Content.Contains("// Content of ", StringComparison.OrdinalIgnoreCase));
    }

    [Test]
    public async Task CollectRelevantCode_BoundedLineRangeAndMaxLines_AreEnforced()
    {
        var activity = new CollectRelevantCodeActivity();

        var result = await activity.CollectAsync(
            relevantFiles: new[] { "src/LongFile.cs:20-35" },
            repositoryUrl: _repoDir,
            branchName: _defaultBranch,
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: _repoDir,
            maxLinesPerFile: 10,
            correlationId: "corr-bounds",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        var snippet = result.Snippets.Single(s => s.FilePath == "src/LongFile.cs");
        snippet.StartLine.Should().Be(20);
        snippet.EndLine.Should().Be(29, "range 20-35 is clamped to maxLinesPerFile = 10");
        snippet.Content.Should().Contain("src/LongFile.cs:20: // line 20: marker_020");
        snippet.Content.Should().Contain("src/LongFile.cs:29: // line 29: marker_029");
        snippet.Content.Should().NotContain("marker_030");
    }

    [Test]
    public async Task CollectRelevantCode_NonCheckedOutBranch_ReadsBlobFromExactRef()
    {
        var activity = new CollectRelevantCodeActivity();

        var result = await activity.CollectAsync(
            relevantFiles: new[] { "src/BranchOnly.cs" },
            repositoryUrl: _repoDir,
            branchName: "feat/branch-only",
            mode: "BugInvestigation",
            tenantId: null,
            workspaceRoot: _repoDir,
            maxLinesPerFile: 50,
            correlationId: "corr-branch-code",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        var snippet = result.Snippets.Single(s => s.FilePath == "src/BranchOnly.cs");
        snippet.StartLine.Should().Be(1);
        snippet.EndLine.Should().Be(2);
        snippet.Content.Should().Contain("src/BranchOnly.cs:2: public static class BranchOnly { public const int Answer = 42; }");
    }

    [Test]
    public async Task CollectRelevantCode_PathTraversalSymlinkEscapeAndSecrets_FailClosedCleanly()
    {
        // File symlink escaping root
        File.CreateSymbolicLink(Path.Combine(_repoDir, "src", "escape-file.txt"), _outsideFile);
        // Intermediate directory symlink escaping root
        File.CreateSymbolicLink(Path.Combine(_repoDir, "src", "escape-dir"), _outsideDir);
        // Secret file inside root
        File.WriteAllText(Path.Combine(_repoDir, ".env"), "DB_PASSWORD=top-secret-password\n");
        // Binary file inside root
        File.WriteAllBytes(Path.Combine(_repoDir, "src", "binary.bin"), new byte[] { 0x41, 0x00, 0x42, 0x43 });

        var activity = new CollectRelevantCodeActivity();

        var result = await activity.CollectAsync(
            relevantFiles: new[]
            {
                "../outside-secret.txt",
                "src/../../outside-secret.txt",
                _outsideFile,
                "src/escape-file.txt",
                "src/escape-dir/escaped.txt",
                ".env",
                ".git/config",
                "src/binary.bin"
            },
            repositoryUrl: _repoDir,
            branchName: _defaultBranch,
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: _repoDir,
            maxLinesPerFile: 50,
            correlationId: "corr-sec",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        result.Snippets.Should().NotContain(s =>
            s.Content.Contains("TOP_SECRET_OUTSIDE_CONTENT", StringComparison.Ordinal)
            || s.Content.Contains("ESCAPED_DIR_SECRET_CONTENT", StringComparison.Ordinal)
            || s.Content.Contains("top-secret-password", StringComparison.Ordinal));

        result.FilePaths.Should().NotContain(p =>
            p.Contains("outside-secret.txt", StringComparison.Ordinal)
            || p.Contains("escape-file.txt", StringComparison.Ordinal)
            || p.Contains("escape-dir", StringComparison.Ordinal)
            || p.Equals(".env", StringComparison.OrdinalIgnoreCase)
            || p.Contains(".git", StringComparison.OrdinalIgnoreCase)
            || p.Contains("binary.bin", StringComparison.OrdinalIgnoreCase));
    }

    [TestCase("missing-branch-ref")]
    [TestCase("--upload-pack=evil")]
    [TestCase("HEAD..main")]
    public async Task CollectRelevantCode_InvalidOrMissingRef_FailsClosedCleanly(string badRef)
    {
        var activity = new CollectRelevantCodeActivity();

        var result = await activity.CollectAsync(
            relevantFiles: new[] { "src/Calculator.cs" },
            repositoryUrl: _repoDir,
            branchName: badRef,
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: _repoDir,
            maxLinesPerFile: 50,
            correlationId: "corr-bad-ref-code",
            apiClient: null,
            configuration: null,
            ct: CancellationToken.None);

        result.FilePaths.Should().BeEmpty();
        result.Snippets.Should().BeEmpty();
        result.RecentChanges.Should().BeEmpty();
    }

    [Test]
    public async Task CollectRelevantCode_RemoteMediationWithoutLocalWorkspace_ReturnsZeroPlaceholderSnippets()
    {
        var apiClientMock = new Mock<TammaApiClient>(
            new HttpClient(), NullLogger<TammaApiClient>.Instance, null!, null!);

        apiClientMock
            .Setup(c => c.GetFileChangesAsync(
                "acme/widget", "main", "corr-remote-code", null, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new GitCallResponse
            {
                Success = true,
                FileChanges = new List<GitFileChangeDto>
                {
                    new() { FilePath = "src/Service.cs", ChangeType = "modified", Additions = 12, Deletions = 3 },
                    new() { FilePath = "../escape.cs", ChangeType = "modified", Additions = 1, Deletions = 0 }
                }
            });

        var activity = new CollectRelevantCodeActivity(
            NullLogger<CollectRelevantCodeActivity>.Instance,
            apiClientMock.Object);

        var result = await activity.CollectAsync(
            relevantFiles: new[] { "src/Service.cs", "../../etc/passwd" },
            repositoryUrl: "acme/widget",
            branchName: "main",
            mode: "RuntimeError",
            tenantId: null,
            workspaceRoot: null,
            maxLinesPerFile: 50,
            correlationId: "corr-remote-code",
            apiClient: apiClientMock.Object,
            configuration: null,
            ct: CancellationToken.None);

        result.FilePaths.Should().Equal("src/Service.cs");
        result.RecentChanges.Should().Contain(c => c.Contains("src/Service.cs", StringComparison.Ordinal));
        result.Snippets.Should().BeEmpty("placeholder snippets must never be fabricated without a real file read");
    }

    // =========================================================================
    // Test git helper (argument array only — no shell interpolation)
    // =========================================================================

    private static string RunGit(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}");
        return stdout;
    }
}
