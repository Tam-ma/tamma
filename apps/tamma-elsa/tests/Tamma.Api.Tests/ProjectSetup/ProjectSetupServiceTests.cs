using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Git;
using Tamma.Api.Services.ProjectSetup;
using Tamma.Api.Services.Runner;
using Tamma.Api.Tests.AgentDispatch;
using Tamma.Core.ProjectSetup;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;
using CreateBranchRequest = Tamma.Platforms.Abstractions.Models.CreateBranchRequest;

namespace Tamma.Api.Tests.ProjectSetup;

/// <summary>project-setup — <see cref="ProjectSetupService"/> over a Moq'd platform client:
/// the scan, and one bootstrap pull request with the merged config and the runner files that
/// are absent or drifted (never a locally edited one, never the default branch).</summary>
[TestFixture]
public class ProjectSetupServiceTests
{
    private const string Version = "1.0.0";
    private const string Wf = ".github/workflows/tamma-agent.yml";
    private const string Script = ".github/tamma/scripts/a.sh";
    private const string Branch = "tamma/project-setup";
    private readonly Guid _tenant = Guid.NewGuid();

    private Mock<IGitRepoAuthorizer> _authorizer = null!;
    private Mock<IPlatformResolver> _resolver = null!;
    private Mock<IGitPlatformClient> _client = null!;
    private Dictionary<(string Path, string Ref), byte[]> _files = null!;
    private List<CommitFilesRequest> _commits = null!;
    private FakePlatformDriver _driver = null!;
    private FakeTemplate _template = null!;
    private ProjectSetupService _sut = null!;

    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);
    private static string Marked(string version, string body) => $"#!/usr/bin/env bash\n# tamma-runner-version: {version}\n{body}\n";

    private sealed class FakeTemplate : IRunnerTemplate
    {
        public string Version { get; init; } = ProjectSetupServiceTests.Version;
        public IReadOnlyList<RunnerTemplateFile> Files { get; init; } = [];
    }

    private static ProjectBootstrapRequest Answer(string text = "Use gofmt.") => new("go", text, ["local", "prod"]);

    [SetUp]
    public void SetUp()
    {
        _template = new FakeTemplate
        {
            Files =
            [
                new RunnerTemplateFile(Wf, Bytes(Marked(Version, "name: tamma")), Executable: false),
                new RunnerTemplateFile(Script, Bytes(Marked(Version, "echo a")), Executable: true),
            ],
        };

        _authorizer = new Mock<IGitRepoAuthorizer>(MockBehavior.Strict);
        _authorizer.Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitRepoAuthorization.Allow());

        _client = new Mock<IGitPlatformClient>(MockBehavior.Loose);
        _client.Setup(c => c.GetRepoAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Repo>.FromOk(new Repo("github.com", "acme", "widgets", "main", true, null, "", "")));
        _client.Setup(c => c.ListDirectoryAsync("acme", "widgets", "", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<RepoEntry>>.FromOk(
                [new RepoEntry("go.mod", "go.mod", "file"), new RepoEntry("cmd", "cmd", "dir")]));

        _files = new Dictionary<(string, string), byte[]>();
        _client.Setup(c => c.GetFileContentAsync(It.IsAny<GetFileContentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GetFileContentRequest r, CancellationToken _) =>
                _files.TryGetValue((r.Path, r.Ref), out var b)
                    ? PlatformResult<byte[]>.FromOk(b)
                    : PlatformResult<byte[]>.FromError(new PlatformError.NotFound()));

        _client.Setup(c => c.GetBranchAsync("acme", "widgets", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromError(new PlatformError.NotFound()));
        _client.Setup(c => c.GetBranchAsync("acme", "widgets", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch("main", "tipsha", true)));
        _client.Setup(c => c.CreateBranchAsync(It.IsAny<CreateBranchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch(Branch, "tipsha", false)));
        _commits = [];
        _client.Setup(c => c.CommitFilesAsync(It.IsAny<CommitFilesRequest>(), It.IsAny<CancellationToken>()))
            .Callback<CommitFilesRequest, CancellationToken>((r, _) => _commits.Add(r))
            .ReturnsAsync(PlatformResult<FileCommit>.FromOk(new FileCommit("newsha", null)));
        _client.Setup(c => c.ListOpenPullRequestsForBranchAsync("acme", "widgets", Branch, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PullRequest>>.FromOk([]));
        _client.Setup(c => c.OpenPullRequestAsync(It.IsAny<OpenPullRequestRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<PullRequest>.FromOk(Pr("12")));

        _driver = new FakePlatformDriver(_client.Object)
        {
            Capabilities = new HashSet<PlatformCapability> { PlatformCapability.Actions, PlatformCapability.FileWrites },
        };
        _resolver = new Mock<IPlatformResolver>(MockBehavior.Loose);
        _resolver.Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediationDriverResolution(_driver, MediationCredentialSource.TenantInstallation));

        _sut = new ProjectSetupService(_authorizer.Object, _resolver.Object, Mock.Of<IInstallationRepository>(), _template,
            NullLogger<ProjectSetupService>.Instance);
    }

    private static PullRequest Pr(string number) => new(
        number, "Set up Tamma", null, Branch, "main", PullRequestState.Open, false,
        $"https://github.com/acme/widgets/pull/{number}", "tamma[bot]", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private void InstallCurrentRunner()
    {
        foreach (var f in _template.Files) _files[(f.RepoPath, "main")] = f.Content;
    }

    private void VerifyNoWrites()
    {
        _client.Verify(c => c.CreateBranchAsync(It.IsAny<CreateBranchRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.CommitFilesAsync(It.IsAny<CommitFilesRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.OpenPullRequestAsync(It.IsAny<OpenPullRequestRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Scan_reports_the_root_files_the_existing_choices_and_the_runner_state()
    {
        _files[(ProjectConfig.Path, "main")] = Bytes("""{ "conventionTemplate": "go", "environments": ["local","staging"] }""");

        var result = await _sut.ScanAsync(_tenant, "acme/widgets");

        result.Success.Should().BeTrue();
        result.DefaultBranch.Should().Be("main");
        result.RootFiles.Should().Equal("go.mod", "cmd");
        result.ConfigExists.Should().BeTrue();
        result.CurrentTemplate.Should().Be("go");
        result.CurrentEnvironments.Should().Equal("local", "staging");
        result.RunnerState.Should().Be("absent");
        StackDetector.Suggest(result.RootFiles).Should().Be("go");
    }

    [Test]
    public async Task Scan_without_a_directory_listing_still_answers_with_no_files()
    {
        _client.Setup(c => c.ListDirectoryAsync("acme", "widgets", "", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<RepoEntry>>.FromError(new PlatformError.InvalidRequest("capability_unsupported", "no")));

        var result = await _sut.ScanAsync(_tenant, "acme/widgets");

        result.Success.Should().BeTrue();
        result.RootFiles.Should().BeEmpty();
    }

    [Test]
    public async Task An_unauthorized_repo_is_refused_before_any_platform_call()
    {
        _authorizer.Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitRepoAuthorization.Deny("not yours"));

        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(ProjectSetupFailureCodes.RepoNotAuthorized);
        _client.Verify(c => c.GetRepoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Bootstrap_opens_one_pr_with_the_config_and_the_runner_set()
    {
        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.Success.Should().BeTrue();
        result.Outcome.Should().Be(ProjectBootstrapOutcomes.Opened);
        result.PullRequestNumber.Should().Be(12);
        result.Files.Should().BeEquivalentTo(ProjectConfig.Path, Wf, Script);

        var commit = _commits.Should().ContainSingle().Subject;
        commit.Branch.Should().Be(Branch, "setup never writes the default branch");
        var config = commit.Files.Single(f => f.Path == ProjectConfig.Path);
        using var doc = JsonDocument.Parse(config.Content);
        doc.RootElement.GetProperty("conventions").GetString().Should().Be("Use gofmt.");
        doc.RootElement.GetProperty("conventionTemplate").GetString().Should().Be("go");
        commit.Files.Single(f => f.Path == Script).Executable.Should().BeTrue();
        _client.Verify(c => c.OpenPullRequestAsync(
            It.Is<OpenPullRequestRequest>(r => r.SourceBranch == Branch && r.TargetBranch == "main"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task Bootstrap_keeps_a_locally_edited_runner_and_reports_it()
    {
        InstallCurrentRunner();
        _files[(Script, "main")] = Bytes(Marked(Version, "echo edited"));

        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.Outcome.Should().Be(ProjectBootstrapOutcomes.Opened);
        result.Files.Should().Equal(ProjectConfig.Path);
        result.KeptFiles.Should().Equal(Script);
    }

    [Test]
    public async Task Bootstrap_upgrades_a_runner_at_another_version()
    {
        InstallCurrentRunner();
        _files[(Wf, "main")] = Bytes(Marked("0.9.0", "name: tamma"));

        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.Files.Should().BeEquivalentTo(ProjectConfig.Path, Wf);
    }

    [Test]
    public async Task Bootstrap_writes_nothing_when_config_and_runner_already_match()
    {
        InstallCurrentRunner();
        _files[(ProjectConfig.Path, "main")] = Bytes(ProjectConfig.Merge(null, "Use gofmt.", "go", ["local", "prod"])!);

        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.Success.Should().BeTrue();
        result.Outcome.Should().Be(ProjectBootstrapOutcomes.Unchanged);
        VerifyNoWrites();
    }

    [Test]
    public async Task Bootstrap_refuses_to_overwrite_a_config_that_is_not_json()
    {
        _files[(ProjectConfig.Path, "main")] = Bytes("conventions: yaml?");

        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(ProjectSetupFailureCodes.InvalidConfig);
        VerifyNoWrites();
    }

    [Test]
    public async Task Bootstrap_refuses_an_empty_answer()
    {
        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer(text: " "));

        result.FailureCode.Should().Be(ProjectSetupFailureCodes.InvalidRequest);
        VerifyNoWrites();
    }

    [Test]
    public async Task Bootstrap_reuses_the_open_pr_on_a_rerun()
    {
        _client.Setup(c => c.GetBranchAsync("acme", "widgets", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch(Branch, "old", false)));
        _client.Setup(c => c.ListOpenPullRequestsForBranchAsync("acme", "widgets", Branch, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PullRequest>>.FromOk([Pr("9")]));

        // A reviewer added a key on the open pull request; the re-run keeps it.
        _files[(ProjectConfig.Path, Branch)] = Bytes("""{ "conventions": "old", "release": { "tag": "v*" } }""");

        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.PullRequestNumber.Should().Be(9);
        var commit = _commits.Should().ContainSingle().Subject;
        using var doc = JsonDocument.Parse(commit.Files.Single(f => f.Path == ProjectConfig.Path).Content);
        doc.RootElement.GetProperty("release").GetProperty("tag").GetString().Should().Be("v*");
        doc.RootElement.GetProperty("conventions").GetString().Should().Be("Use gofmt.");
        _client.Verify(c => c.CreateBranchAsync(It.IsAny<CreateBranchRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.OpenPullRequestAsync(It.IsAny<OpenPullRequestRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Bootstrap_installs_the_shipped_runner_and_its_pinned_hashes_match_the_scripts()
    {
        var shipped = new EmbeddedRunnerTemplate();
        var sut = new ProjectSetupService(_authorizer.Object, _resolver.Object, Mock.Of<IInstallationRepository>(), shipped,
            NullLogger<ProjectSetupService>.Instance);

        var result = await sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.Outcome.Should().Be(ProjectBootstrapOutcomes.Opened);
        var commit = _commits.Should().ContainSingle().Subject;
        foreach (var file in shipped.Files)
        {
            var written = commit.Files.Single(f => f.Path == file.RepoPath);
            written.Content.Should().Equal(file.Content, $"{file.RepoPath} is the shipped bytes");
            if (!file.RepoPath.EndsWith(".json", StringComparison.Ordinal))
                RunnerVersionMarker.Parse(written.Content).Should().Be(shipped.Version, file.RepoPath);
        }

        // The workflow verifies each script against the SHA-256 it pins; the committed set must pass that check.
        var workflow = Encoding.UTF8.GetString(commit.Files.Single(f => f.Path.StartsWith(".github/workflows/", StringComparison.Ordinal)).Content);
        var pins = System.Text.RegularExpressions.Regex.Matches(workflow, @"TAMMA_SHA256_\w+:\s*'([0-9a-f]{64})'")
            .Select(m => m.Groups[1].Value).ToHashSet();
        var scripts = commit.Files.Where(f => f.Path.StartsWith(".github/tamma/scripts/", StringComparison.Ordinal))
            .Select(f => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f.Content)).ToLowerInvariant())
            .ToHashSet();
        pins.Should().NotBeEmpty().And.BeEquivalentTo(scripts);
    }

    [Test]
    public async Task Bootstrap_never_deletes_a_setup_branch_without_an_open_pr()
    {
        _client.Setup(c => c.GetBranchAsync("acme", "widgets", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Branch>.FromOk(new Branch(Branch, "someone-elses-work", false)));

        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.Success.Should().BeFalse();
        result.FailureCode.Should().Be(ProjectSetupFailureCodes.SetupBranchExists);
        _client.Verify(c => c.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyNoWrites();
    }

    [Test]
    public async Task A_platform_without_file_writes_is_unsupported()
    {
        var readOnly = new FakePlatformDriver(_client.Object)
        {
            Capabilities = new HashSet<PlatformCapability> { PlatformCapability.Actions },
        };
        _resolver.Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediationDriverResolution(readOnly, MediationCredentialSource.TenantInstallation));

        var result = await _sut.BootstrapAsync(_tenant, "acme/widgets", Answer());

        result.FailureCode.Should().Be(ProjectSetupFailureCodes.PlatformUnsupported);
        VerifyNoWrites();
    }
}
