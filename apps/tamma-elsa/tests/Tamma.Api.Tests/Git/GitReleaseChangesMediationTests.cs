using System.Collections.Concurrent;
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
/// release flow — the release-changes read on <see cref="GitMediationService"/>: last release,
/// commits since it, open release-blocker issues, and one event with counts.
/// </summary>
[TestFixture]
public class GitReleaseChangesMediationTests
{
    private const string Repo = "acme/widgets";
    private static readonly DateTimeOffset Published = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);

    private Mock<IGitRepoAuthorizer> _authorizer = null!;
    private Mock<IPlatformResolver> _resolver = null!;
    private Mock<IGitPlatformClient> _client = null!;
    private Mock<Tamma.Api.Services.CiHealth.ICiMergeHold> _hold = null!;
    private RecordingRepo _events = null!;
    private GitMediationService _sut = null!;
    private readonly Guid _tenant = Guid.NewGuid();

    [SetUp]
    public void SetUp()
    {
        _authorizer = new Mock<IGitRepoAuthorizer>(MockBehavior.Strict);
        _resolver = new Mock<IPlatformResolver>(MockBehavior.Strict);
        _client = new Mock<IGitPlatformClient>(MockBehavior.Loose);
        _hold = new Mock<Tamma.Api.Services.CiHealth.ICiMergeHold>();
        _events = new RecordingRepo();
        _sut = new GitMediationService(
            _authorizer.Object, _resolver.Object, _events, NullLogger<GitMediationService>.Instance, mergeHold: _hold.Object);
    }

    private void Allow() => _authorizer
        .Setup(a => a.AuthorizeAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
        .ReturnsAsync(GitRepoAuthorization.Allow());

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
        .ReturnsAsync(new MediationDriverResolution(new FakeDriver(_client.Object), MediationCredentialSource.TenantInstallation));

    private void Blockers(params Issue[] issues) => _client
        .Setup(c => c.ListIssuesAsync(It.Is<ListIssuesRequest>(r => r.Labels!.Contains("tamma:release-blocker") && r.State == "open"), It.IsAny<CancellationToken>()))
        .ReturnsAsync(PlatformResult<IReadOnlyList<Issue>>.FromOk(issues));

    [Test]
    public async Task Read_ReturnsTagCommitsSinceAndBlockers_WithOneEvent()
    {
        Allow();
        ResolveDriver();
        _client.Setup(c => c.GetLatestReleaseAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Release>.FromOk(new Release("1", "v1.2.0", "v1.2.0", "u", false, false, Published)));
        _client.Setup(c => c.ListCommitsAsync(It.Is<ListCommitsRequest>(r => r.Ref == "develop" && r.Since == Published), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Commit>>.FromOk(new[] { new Commit("c1", "feat: a", "dev", Published.AddDays(1)) }));
        Blockers(new Issue("7", "Login broken", null, IssueState.Open, "u", new[] { "tamma:release-blocker" }));
        _hold.Setup(h => h.IsHeldAsync(_tenant, Repo, 0, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await _sut.GetReleaseChangesAsync(_tenant, Repo, "develop", "corr-r");

        result.Success.Should().BeTrue();
        result.LastReleaseTag.Should().Be("v1.2.0");
        result.Commits.Should().ContainSingle().Which.Message.Should().Be("feat: a");
        result.ReleaseBlockers.Should().Equal("#7 Login broken", "CI on the main branch is red");
        var evt = _events.Appended.Should().ContainSingle().Which;
        evt.Type.Should().Be(GitEventTypes.ReleaseChangesReadSuccess);
        evt.Data.Should().Contain("commitCount").And.Contain("blockerCount");
    }

    [Test]
    public async Task Read_NoReleaseYet_ListsAllCommits()
    {
        Allow();
        ResolveDriver();
        _client.Setup(c => c.GetLatestReleaseAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Release>.FromError(new PlatformError.NotFound()));
        _client.Setup(c => c.ListCommitsAsync(It.Is<ListCommitsRequest>(r => r.Ref == "main" && r.Since == null), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Commit>>.FromOk(new[] { new Commit("c1", "init", "dev", Published) }));
        Blockers();

        var result = await _sut.GetReleaseChangesAsync(_tenant, Repo, "", "corr-r");

        result.Success.Should().BeTrue();
        result.LastReleaseTag.Should().BeEmpty();
        result.Commits.Should().HaveCount(1);
        result.ReleaseBlockers.Should().BeEmpty();
    }

    [Test]
    public async Task Read_BlockerListFails_FailsClosed()
    {
        Allow();
        ResolveDriver();
        _client.Setup(c => c.GetLatestReleaseAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Release>.FromError(new PlatformError.NotFound()));
        _client.Setup(c => c.ListCommitsAsync(It.IsAny<ListCommitsRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Commit>>.FromOk(Array.Empty<Commit>()));
        _client.Setup(c => c.ListIssuesAsync(It.IsAny<ListIssuesRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<IReadOnlyList<Issue>>.FromServiceUnavailable());

        var result = await _sut.GetReleaseChangesAsync(_tenant, Repo, "main", "corr-r");

        result.Success.Should().BeFalse();
        _events.Appended.Should().ContainSingle().Which.Type.Should().Be(GitEventTypes.ReleaseChangesReadFailed);
    }

    [Test]
    public async Task Read_LatestReleaseUnavailable_FailsClosed()
    {
        Allow();
        ResolveDriver();
        _client.Setup(c => c.GetLatestReleaseAsync("acme", "widgets", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<Release>.FromServiceUnavailable());

        var result = await _sut.GetReleaseChangesAsync(_tenant, Repo, "main", "corr-r");

        result.Success.Should().BeFalse();
        _client.Verify(c => c.ListCommitsAsync(It.IsAny<ListCommitsRequest>(), It.IsAny<CancellationToken>()), Times.Never);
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
