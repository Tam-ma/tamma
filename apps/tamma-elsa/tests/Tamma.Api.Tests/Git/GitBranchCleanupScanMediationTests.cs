using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Git;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.Git;

/// <summary>
/// branch-cleanup — the scan read on <see cref="GitMediationService"/>: lists only Tamma
/// branches, skips reads for protected/default branches, marks a branch incomplete when a
/// read fails, and writes one event with counts only.
/// </summary>
[TestFixture]
public class GitBranchCleanupScanMediationTests
{
    private const string SecretToken = "ghp-EXTRA-SECRET-DO-NOT-LEAK-1234567890";
    private const string Repo = "acme/widgets";

    private Mock<IGitRepoAuthorizer> _authorizer = null!;
    private Mock<IPlatformResolver> _resolver = null!;
    private Mock<IGitPlatformClient> _client = null!;
    private RecordingRepo _events = null!;
    private GitMediationService _sut = null!;
    private readonly Guid _tenant = Guid.NewGuid();

    [SetUp]
    public void SetUp()
    {
        _authorizer = new Mock<IGitRepoAuthorizer>(MockBehavior.Strict);
        _resolver = new Mock<IPlatformResolver>(MockBehavior.Strict);
        _client = new Mock<IGitPlatformClient>(MockBehavior.Loose);
        _events = new RecordingRepo();
        _sut = new GitMediationService(
            _authorizer.Object, _resolver.Object, _events, NullLogger<GitMediationService>.Instance);
    }

    private void Allow() => _authorizer
        .Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(GitRepoAuthorization.Allow());

    private void Deny() => _authorizer
        .Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(GitRepoAuthorization.Deny("not authorized"));

    private sealed class FakeDriver : IGitPlatformDriver
    {
        public FakeDriver(IGitPlatformClient client) => Client = client;
        public PlatformKind Kind => PlatformKind.GitHub;
        public IGitPlatformClient Client { get; }
        public IGitPlatformActionsClient? Actions => null;
        public IReadOnlySet<PlatformCapability> Capabilities { get; } = new HashSet<PlatformCapability>();
    }

    private void ResolveDriver() => _resolver
        .Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(new MediationDriverResolution(
            new FakeDriver(_client.Object), MediationCredentialSource.TenantInstallation));

    private void NoDriver() => _resolver
        .Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync((MediationDriverResolution?)null);

    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private void RepoAndBranches(params Branch[] branches)
    {
        _client.Setup(c => c.GetRepoAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Repo>.FromOk(new Repo("github.com", "acme", "widgets", "main", false, null, "", "")));
        _client.Setup(c => c.ListRepoBranchesAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Branch>>.FromOk(branches));
    }

    private static PullRequest Pr(string branch, PullRequestState state, DateTimeOffset updated)
        => new("1", "t", null, branch, "main", state, false, "", "tamma-agent[bot]", T0, updated);

    [Test]
    public async Task Scan_ListsOnlyTammaBranches_WithFacts_OneCountsOnlyEvent()
    {
        Allow();
        ResolveDriver();
        RepoAndBranches(
            new Branch("main", "s0", true),
            new Branch("feature/x", "s1", false),
            new Branch("tamma/1-a", "s2", false),
            new Branch("adl/2-b", "s3", false),
            new Branch("tamma/3-locked", "s4", true));
        _client.Setup(c => c.ListPullRequestsForBranchAsync("acme", "widgets", "tamma/1-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PullRequest>>.FromOk(new[] { Pr("tamma/1-a", PullRequestState.Merged, T0) }));
        _client.Setup(c => c.ListBranchOnlyCommitsAsync("acme", "widgets", "tamma/1-a", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Commit>>.FromOk(new[] { new Commit("c1", "m", "tamma-agent[bot]", T0) }));
        _client.Setup(c => c.ListCommitsAsync(It.Is<ListCommitsRequest>(r => r.Ref == "tamma/1-a"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Commit>>.FromOk(new[] { new Commit("c1", "m", "tamma-agent[bot]", T0) }));
        // adl/2-b: the PR read fails → incomplete.
        _client.Setup(c => c.ListPullRequestsForBranchAsync("acme", "widgets", "adl/2-b", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<PullRequest>>.FromServiceUnavailable());
        _client.Setup(c => c.ListBranchOnlyCommitsAsync("acme", "widgets", "adl/2-b", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Commit>>.FromOk(Array.Empty<Commit>()));
        _client.Setup(c => c.ListCommitsAsync(It.Is<ListCommitsRequest>(r => r.Ref == "adl/2-b"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Commit>>.FromOk(new[] { new Commit("c2", "m", "x", T0) }));

        var result = await _sut.ScanBranchesForCleanupAsync(_tenant, Repo, "corr-s");

        result.Success.Should().BeTrue();
        result.CleanupBranches!.Select(b => b.Name).Should().BeEquivalentTo("tamma/1-a", "adl/2-b", "tamma/3-locked");

        var a = result.CleanupBranches!.Single(b => b.Name == "tamma/1-a");
        a.FactsComplete.Should().BeTrue();
        a.PullRequests.Should().ContainSingle().Which.State.Should().Be("merged");
        a.CommitAuthors.Should().Equal("tamma-agent[bot]");
        a.LastCommitAt.Should().Be(T0.UtcDateTime);

        result.CleanupBranches!.Single(b => b.Name == "adl/2-b").FactsComplete.Should().BeFalse();

        var locked = result.CleanupBranches!.Single(b => b.Name == "tamma/3-locked");
        locked.Protected.Should().BeTrue();
        _client.Verify(c => c.ListPullRequestsForBranchAsync("acme", "widgets", "tamma/3-locked", It.IsAny<CancellationToken>()), Times.Never);

        var evt = _events.Appended.Should().ContainSingle().Which;
        evt.Type.Should().Be(GitEventTypes.BranchCleanupScanSuccess);
        (evt.Data + evt.Tags).Should()
            .NotContain("tamma/1-a").And.NotContain("adl/2-b").And.NotContain("tamma/3-locked");
        evt.Data.Should().Contain("branchCount").And.Contain("incompleteCount");
    }

    [Test]
    public async Task Scan_BranchListFails_FailsWithOneEvent()
    {
        Allow();
        ResolveDriver();
        _client.Setup(c => c.GetRepoAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Repo>.FromOk(new Repo("github.com", "acme", "widgets", "main", false, null, "", "")));
        _client.Setup(c => c.ListRepoBranchesAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Branch>>.FromServiceUnavailable());

        var result = await _sut.ScanBranchesForCleanupAsync(_tenant, Repo, "corr-s");

        result.Success.Should().BeFalse();
        result.CleanupBranches.Should().BeNull();
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(GitEventTypes.BranchCleanupScanFailed);
    }

    [Test]
    public async Task Scan_GuardDenied_PlatformNeverCalled()
    {
        Deny();

        var result = await _sut.ScanBranchesForCleanupAsync(_tenant, Repo, "corr-s");

        result.FailureCode.Should().Be(GitFailureCodes.RepoNotAuthorized);
        _client.VerifyNoOtherCalls();
    }

    private sealed class RecordingRepo : IEventRepository
    {
        public ConcurrentBag<DomainEvent> Appended { get; } = new();
        public Task<DomainEvent> AppendAsync(DomainEvent evt) { Appended.Add(evt); return Task.FromResult(evt); }
        public Task<DomainEvent?> GetByIdAsync(Guid id) => Task.FromResult<DomainEvent?>(null);
        public Task<List<DomainEvent>> QueryAsync(Guid? tenantId, string? type, int? issueNumber, int limit) => Task.FromResult(new List<DomainEvent>());
        public Task<DomainEvent?> GetLastByTypeAsync(Guid tenantId, string type) => Task.FromResult<DomainEvent?>(null);
        public Task ClearAsync(Guid tenantId) => Task.CompletedTask;
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> QueryWithPaginationAsync(Guid? tenantId, string? type, int? issueNumber, int limit, int offset)
            => Task.FromResult(((IReadOnlyList<DomainEvent>)new List<DomainEvent>(), 0));
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> ListByTenantAsync(Guid tenantId, string? typePrefix, int limit, int offset)
            => Task.FromResult(((IReadOnlyList<DomainEvent>)new List<DomainEvent>(), 0));
    }
}
