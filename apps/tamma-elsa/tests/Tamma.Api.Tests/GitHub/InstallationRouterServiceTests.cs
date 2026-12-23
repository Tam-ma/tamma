using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.GitHub;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;


namespace Tamma.Api.Tests.GitHub;

/// <summary>
/// Unit tests for <see cref="InstallationRouterService"/>, covering both the
/// OAuth callback path (user return from the install flow) and the webhook
/// dispatch path (installation + installation_repositories events).
/// </summary>
[TestFixture]
public class InstallationRouterServiceTests
{
    private Mock<IInstallationRepository> _installRepo = null!;
    private Mock<IEventRepository> _eventRepo = null!;
    private Mock<ITenantRepository> _tenantRepo = null!;
    private Mock<IUserRepository> _userRepo = null!;
    private Mock<IApiKeyRepository> _apiKeyRepo = null!;
    private Mock<Tamma.Platforms.GitHub.IGitHubAppInstallationReader> _gitHubApp = null!;
    private Mock<IInstallationSecretsPusher> _provisioner = null!;
    private Mock<ILogger<InstallationRouterService>> _logger = null!;
    private InstallationRouterService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _installRepo = new Mock<IInstallationRepository>();
        _eventRepo = new Mock<IEventRepository>();
        _tenantRepo = new Mock<ITenantRepository>();
        _userRepo = new Mock<IUserRepository>();
        _apiKeyRepo = new Mock<IApiKeyRepository>();
        _gitHubApp = new Mock<Tamma.Platforms.GitHub.IGitHubAppInstallationReader>();
        _provisioner = new Mock<IInstallationSecretsPusher>();
        _logger = new Mock<ILogger<InstallationRouterService>>();

        // Default: GitHub App client is unwired (Null behaviour) and the
        // provisioner returns no work so the callback unit tests focus on
        // tenant linking semantics. Findings 007 + 008 + 013 are exercised
        // separately via integration tests.
        _gitHubApp
            .Setup(c => c.GetInstallationAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Tamma.Platforms.GitHub.GitHubAppReadResult<Tamma.Platforms.GitHub.GitHubAppInstallationDetails>.NotConfigured());
        _gitHubApp
            .Setup(c => c.ListInstallationReposAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Tamma.Platforms.GitHub.GitHubAppReadResult<IReadOnlyList<Tamma.Platforms.GitHub.GitHubAppInstallationRepo>>.NotConfigured());
        _provisioner
            .Setup(p => p.PushAsync(
                It.IsAny<Guid>(),
                It.IsAny<IReadOnlyList<(string, string)>>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<SecretProvisionResult>)Array.Empty<SecretProvisionResult>());
        _apiKeyRepo
            .Setup(r => r.ListByOwnerAsync(It.IsAny<string>()))
            .ReturnsAsync(new List<ApiKey>());
        _apiKeyRepo
            .Setup(r => r.CreateAsync(It.IsAny<ApiKey>()))
            .ReturnsAsync((ApiKey k) => { k.Id = Guid.NewGuid(); return k; });
        _installRepo
            .Setup(r => r.ListReposAsync(It.IsAny<Guid>()))
            .ReturnsAsync(new List<GitHubInstallationRepo>());

        // The webhook said who installed it; the callback tests' people have that id.
        _installRepo.Setup(r => r.GetInstalledByAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(501);

        _service = new InstallationRouterService(
            _installRepo.Object,
            _eventRepo.Object,
            _tenantRepo.Object,
            _userRepo.Object,
            new MemoryCache(new MemoryCacheOptions()),
            _gitHubApp.Object,
            _provisioner.Object,
            _apiKeyRepo.Object,
            _logger.Object);
    }

    // ─── Registered repositories ──────────────────────────────────────────────

    private (InstallationRouterService Service, List<(string Id, string Name, string? Former)> Connected, List<string> Order) WithRegistry(
        GitHubInstallation install, HashSet<string>? failing = null)
    {
        List<(string, string, string?)> connected = [];
        List<string> order = [];
        var repos = new Mock<IRepoAccessRepository>();
        repos.Setup(r => r.ConnectRepoAsync(install.TenantId ?? Guid.Empty, "github", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<RepoNameSource>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string _, string id, string name, string? former, RepoNameSource _, CancellationToken _) =>
            {
                if (failing?.Contains(id) == true) throw new InvalidOperationException("the database is away");
                connected.Add((id, name, former));
                order.Add("register");
                return new RepoConnection(new RegisteredRepo { RepoFullName = name }, true, null);
            });
        _installRepo.Setup(r => r.GetByInstallationIdAsync(install.InstallationId)).ReturnsAsync(install);
        _installRepo.Setup(r => r.UpsertAsync(It.IsAny<GitHubInstallation>())).ReturnsAsync(install);
        _installRepo.Setup(r => r.ListReposAsync(install.Id)).ReturnsAsync(install.Repos.ToList());
        _installRepo.Setup(r => r.AddRepoAsync(install.Id, It.IsAny<long>(), It.IsAny<string>())).Callback(() => order.Add("list")).Returns(Task.CompletedTask);
        _installRepo.Setup(r => r.RenameRepoAsync(install.Id, It.IsAny<long>(), It.IsAny<string>())).Callback(() => order.Add("list")).Returns(Task.CompletedTask);
        var access = new Tamma.Api.Services.Access.RepoAccessService(
            repos.Object, new Tamma.Api.Services.Access.UserRepoScopeCache(TimeProvider.System), _eventRepo.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Tamma.Api.Services.Access.RepoAccessService>.Instance);
        return (new InstallationRouterService(
            _installRepo.Object, _eventRepo.Object, _tenantRepo.Object, _userRepo.Object, new MemoryCache(new MemoryCacheOptions()),
            _gitHubApp.Object, _provisioner.Object, _apiKeyRepo.Object, _logger.Object, repoAccess: access), connected, order);
    }

    private static GitHubInstallation Linked(Guid? tenantId, params (long Id, string Name)[] repos) => new()
    {
        Id = Guid.NewGuid(), InstallationId = 77, TenantId = tenantId, AccountLogin = "acme",
        Repos = repos.Select(r => new GitHubInstallationRepo { RepoId = r.Id, RepoFullName = r.Name, IsActive = true }).ToList(),
    };

    [TestCase("installation", "created", "repositories")]
    [TestCase("installation_repositories", "added", "repositories_added")]
    public async Task Connected_repositories_are_registered_before_the_installation_lists_them(string type, string action, string property)
    {
        var (service, connected, order) = WithRegistry(Linked(Guid.NewGuid(), (1, "acme/old")));

        await service.HandleWebhookAsync(type, JsonDocument.Parse($$"""
            {"action":"{{action}}","installation":{"id":77},"{{property}}":[{"id":1,"full_name":"acme/new"},{"id":2,"full_name":"acme/api"}]}
            """).RootElement);

        connected.Should().Equal(("1", "acme/new", "acme/old"), ("2", "acme/api", null));
        order.Should().Equal("register", "register", "list", "list");
        _eventRepo.Verify(e => e.AppendAsync(It.Is<DomainEvent>(d => d.Type == "REPO.REGISTERED.SUCCESS" && !d.Tags.Contains("userId"))), Times.Exactly(2));
    }

    [Test]
    public async Task A_failed_registration_leaves_the_rest_connected_and_a_redelivery_registers_it()
    {
        var install = Linked(Guid.NewGuid());
        HashSet<string> failing = ["1"];
        var (service, connected, _) = WithRegistry(install, failing);
        var payload = JsonDocument.Parse("""
            {"action":"added","installation":{"id":77},"repositories_added":[{"id":1,"full_name":"acme/web"},{"id":2,"full_name":"acme/api"}]}
            """).RootElement;

        await service.HandleWebhookAsync("installation_repositories", payload);

        connected.Should().Equal(("2", "acme/api", null));
        _installRepo.Verify(r => r.AddRepoAsync(install.Id, 1, "acme/web"), Times.Once);
        _installRepo.Verify(r => r.AddRepoAsync(install.Id, 2, "acme/api"), Times.Once);
        _eventRepo.Verify(e => e.AppendAsync(It.Is<DomainEvent>(d => d.Type == "INSTALLATION_REPOSITORIES.ADDED.SUCCESS")), Times.Once);

        failing.Clear();
        await service.HandleWebhookAsync("installation_repositories", payload);

        connected.Should().Contain(("1", "acme/web", null));
    }

    [Test]
    public async Task A_failed_registration_does_not_stop_the_callback()
    {
        var (tenantId, userId) = (Guid.NewGuid(), Guid.NewGuid());
        var install = Linked(tenantId, (1, "acme/web"), (2, "acme/api"));
        _userRepo.Setup(r => r.GetByIdAsync(userId)).ReturnsAsync(new User { Id = userId, Email = "a@example.com", TenantId = tenantId, GitHubId = 501 });
        _tenantRepo.Setup(r => r.GetByIdAsync(tenantId)).ReturnsAsync(new Tenant { Id = tenantId, Name = "Acme", Slug = "acme" });
        var (service, connected, _) = WithRegistry(install, ["1"]);

        (await service.HandleCallbackAsync(77, null, userId, tenantId)).Success.Should().BeTrue();

        connected.Select(c => c.Id).Should().Equal("2");
        _apiKeyRepo.Verify(r => r.CreateAsync(It.IsAny<ApiKey>()), Times.Once);
        _eventRepo.Verify(e => e.AppendAsync(It.Is<DomainEvent>(d => d.Type == "INSTALLATION.LINKED.SUCCESS")), Times.Once);
    }

    [Test]
    public async Task An_installation_without_an_organization_registers_when_the_callback_links_it()
    {
        var install = Linked(null, (1, "acme/api"));
        var (service, connected, _) = WithRegistry(install);
        await service.HandleWebhookAsync("installation_repositories", JsonDocument.Parse("""
            {"action":"added","installation":{"id":77},"repositories_added":[{"id":1,"full_name":"acme/api"}]}
            """).RootElement);
        connected.Should().BeEmpty();

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        install.TenantId = tenantId;
        _userRepo.Setup(r => r.GetByIdAsync(userId)).ReturnsAsync(new User { Id = userId, Email = "a@example.com", TenantId = tenantId, GitHubId = 501 });
        _tenantRepo.Setup(r => r.GetByIdAsync(tenantId)).ReturnsAsync(new Tenant { Id = tenantId, Name = "Acme", Slug = "acme" });
        (service, connected, _) = WithRegistry(install);

        (await service.HandleCallbackAsync(77, null, userId, tenantId)).Success.Should().BeTrue();

        connected.Should().Equal(("1", "acme/api", "acme/api"));
    }

    [TestCase("renamed", """{"repository":{"name":{"from":"old"}}}""", "acme/new", "acme/old")]
    [TestCase("transferred", """{"owner":{"from":{"organization":{"login":"before"}}}}""", "acme/new", "before/new")]
    [TestCase("transferred", """{"owner":{"from":{"user":{"login":"someone"}}}}""", "acme/new", "someone/new")]
    public async Task A_renamed_or_transferred_repository_is_followed_by_its_id(string action, string changes, string name, string former)
    {
        var install = Linked(Guid.NewGuid(), (1, "acme/listed"));
        var (service, connected, order) = WithRegistry(install);

        var result = await service.HandleWebhookAsync("repository", JsonDocument.Parse(
            $$"""{"action":"{{action}}","installation":{"id":77},"changes":{{changes}},"repository":{"id":1,"full_name":"{{name}}"} }""").RootElement);

        result.Skipped.Should().BeFalse();
        connected.Should().Equal(("1", name, former));
        order.Should().Equal("register", "list");
        _installRepo.Verify(r => r.RenameRepoAsync(install.Id, 1, name), Times.Once);
        (await service.HandleWebhookAsync("repository", JsonDocument.Parse(
            """{"action":"edited","installation":{"id":77},"repository":{"id":1,"full_name":"acme/new"}}""").RootElement)).Skipped.Should().BeTrue();
    }

    private static JsonElement IssuesWebhook(string fullName) => JsonDocument.Parse(
        $$$"""{"action":"opened","installation":{"id":77},"issue":{"number":5},"repository":{"id":1,"full_name":"{{{fullName}}}"}}""").RootElement;

    /// <summary>The router over the real registry, with a restricted repository that one person may read.</summary>
    private async Task<(InstallationRouterService Service, ControlPlaneDbContext Db, GitHubInstallation Install, Guid RepoId)> WithRestrictedRepoAsync()
    {
        var install = Linked(Guid.NewGuid(), (1, "acme/old"));
        var db = new ControlPlaneDbContext(new DbContextOptionsBuilder<ControlPlaneDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var repo = new RegisteredRepo
        {
            Id = Guid.NewGuid(), TenantId = install.TenantId!.Value, PlatformKind = "github", RepoFullName = "acme/old", ExternalId = "1", Visibility = "restricted",
        };
        db.RegisteredRepos.Add(repo);
        db.RepoAccessGrants.Add(new RepoAccessGrant { Id = Guid.NewGuid(), RepositoryId = repo.Id, UserId = Guid.NewGuid(), AccessLevel = "read" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        _installRepo.Setup(r => r.GetByInstallationIdAsync(77)).ReturnsAsync(install);
        _installRepo.Setup(r => r.RenameRepoAsync(install.Id, 1, It.IsAny<string>()))
            .Callback((Guid _, long _, string name) => install.Repos.Single().RepoFullName = name).Returns(Task.CompletedTask);
        var access = new Tamma.Api.Services.Access.RepoAccessService(
            new RepoAccessRepository(db), new Tamma.Api.Services.Access.UserRepoScopeCache(TimeProvider.System), _eventRepo.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Tamma.Api.Services.Access.RepoAccessService>.Instance);
        return (new InstallationRouterService(
            _installRepo.Object, _eventRepo.Object, _tenantRepo.Object, _userRepo.Object, new MemoryCache(new MemoryCacheOptions()),
            _gitHubApp.Object, _provisioner.Object, _apiKeyRepo.Object, _logger.Object, repoAccess: access), db, install, repo.Id);
    }

    [Test]
    public async Task A_rename_noticed_through_an_issues_webhook_keeps_visibility_and_grants()
    {
        var (service, db, install, repoId) = await WithRestrictedRepoAsync();

        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/new"));

        var row = await db.RegisteredRepos.AsNoTracking().Include(r => r.Grants).SingleAsync();
        (row.Id, row.RepoFullName, row.Visibility).Should().Be((repoId, "acme/new", "restricted"));
        row.OtherNames.Should().Equal("acme/old");
        row.Grants.Should().ContainSingle().Which.AccessLevel.Should().Be("read");
        install.Repos.Single().RepoFullName.Should().Be("acme/new");
        _eventRepo.Verify(e => e.AppendAsync(It.Is<DomainEvent>(d => d.Type == "REPO.RENAMED.SUCCESS")), Times.Once);
    }

    [Test]
    public async Task A_late_webhook_with_the_old_name_changes_nothing()
    {
        var (service, db, install, _) = await WithRestrictedRepoAsync();
        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/new"));

        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/old"));
        await service.FollowRepositoriesAsync("issues", IssuesWebhook("Acme/New"));
        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/old"));

        var row = await db.RegisteredRepos.AsNoTracking().SingleAsync();
        row.RepoFullName.Should().BeEquivalentTo("acme/new");
        row.OtherNames.Should().Equal("acme/old");
        install.Repos.Single().RepoFullName.Should().BeEquivalentTo("acme/new");
        _eventRepo.Verify(e => e.AppendAsync(It.Is<DomainEvent>(d => d.Type == "REPO.RENAMED.SUCCESS")), Times.Once);
    }

    [Test]
    public async Task GitHubs_own_rename_event_can_bring_a_former_name_back()
    {
        var (service, db, _, _) = await WithRestrictedRepoAsync();
        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/new"));

        await service.HandleWebhookAsync("repository", JsonDocument.Parse(
            """{"action":"renamed","installation":{"id":77},"changes":{"repository":{"name":{"from":"new"}}},"repository":{"id":1,"full_name":"acme/old"}}""").RootElement);

        var row = await db.RegisteredRepos.AsNoTracking().SingleAsync();
        (row.RepoFullName, row.Visibility).Should().Be(("acme/old", "restricted"));
        row.OtherNames.Should().Equal("acme/new");
    }

    [Test]
    public async Task A_webhook_verified_for_another_organization_changes_nothing()
    {
        var (service, db, install, _) = await WithRestrictedRepoAsync();

        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/new"), Guid.NewGuid());
        (await db.RegisteredRepos.AsNoTracking().SingleAsync()).RepoFullName.Should().Be("acme/old");

        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/new"), install.TenantId);
        (await db.RegisteredRepos.AsNoTracking().SingleAsync()).RepoFullName.Should().Be("acme/new");
    }

    [Test]
    public async Task A_rename_that_could_not_be_saved_is_tried_again_from_the_same_name()
    {
        var install = Linked(Guid.NewGuid(), (1, "acme/old"));
        HashSet<string> failing = ["1"];
        var (service, connected, _) = WithRegistry(install, failing);

        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/new"));
        _installRepo.Verify(r => r.RenameRepoAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<string>()), Times.Never);

        failing.Clear();
        await service.FollowRepositoriesAsync("issues", IssuesWebhook("acme/new"));

        connected.Should().Equal(("1", "acme/new", "acme/old"));
        _installRepo.Verify(r => r.RenameRepoAsync(install.Id, 1, "acme/new"), Times.Once);
    }

    [Test]
    public async Task A_renamed_account_renames_all_its_repositories()
    {
        var (service, connected, _) = WithRegistry(Linked(Guid.NewGuid(), (1, "acme/api"), (2, "acme/web")));

        await service.HandleWebhookAsync("installation_target", JsonDocument.Parse(
            """{"action":"renamed","installation":{"id":77},"account":{"login":"acme-inc"},"changes":{"login":{"from":"acme"}}}""").RootElement);

        connected.Should().Equal(("1", "acme-inc/api", "acme/api"), ("2", "acme-inc/web", "acme/web"));
    }

    // ─── HandleCallbackAsync ──────────────────────────────────────────────────

    [Test]
    public async Task HandleCallbackAsync_HappyPath_PersistsInstallationAndEmitsEvent()
    {
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        _userRepo.Setup(r => r.GetByIdAsync(userId))
            .ReturnsAsync(new User
            {
                Id = userId,
                Email = "test@example.com",
                TenantId = tenantId,
                GitHubId = 501,
            });

        _tenantRepo.Setup(r => r.GetByIdAsync(tenantId))
            .ReturnsAsync(new Tenant { Id = tenantId, Name = "Acme", Slug = "acme" });

        _installRepo.Setup(r => r.GetByInstallationIdAsync(12345L))
            .ReturnsAsync(new GitHubInstallation { Id = Guid.NewGuid(), InstallationId = 12345L, AccountLogin = "acme" });

        _installRepo.Setup(r => r.UpsertAsync(It.IsAny<GitHubInstallation>()))
            .ReturnsAsync((GitHubInstallation i) => i);

        var result = await _service.HandleCallbackAsync(12345L, null, userId, tenantId);

        result.Success.Should().BeTrue();
        result.TenantId.Should().Be(tenantId);
        result.InstallationId.Should().Be(12345L);

        _installRepo.Verify(r => r.UpsertAsync(It.Is<GitHubInstallation>(
            i => i.InstallationId == 12345L && i.TenantId == tenantId)),
            Times.Once);
        _eventRepo.Verify(r => r.AppendAsync(It.Is<DomainEvent>(
            e => e.Type == "INSTALLATION.LINKED.SUCCESS")),
            Times.Once);
    }

    [Test]
    public async Task HandleCallbackAsync_StoresTheKeyPrefixTheAuthHandlerLooksUp()
    {
        // 2026-08-18 — the issued key's api_keys.KeyPrefix must equal
        // ApiKeyHasher.Prefix(plaintext): ApiKeyAuthHandler.ResolveByVerify
        // filters candidates on KeyPrefix EQUALITY against that value, and it
        // is the ONLY route left once the row's first successful auth rehashes
        // it to per-key-salted Argon2. Storing a 16-char slice made every
        // GitHub-App installation key work once and 401 forever after.
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        _userRepo.Setup(r => r.GetByIdAsync(userId))
            .ReturnsAsync(new User { Id = userId, Email = "t@example.com", TenantId = tenantId, GitHubId = 501 });
        _tenantRepo.Setup(r => r.GetByIdAsync(tenantId))
            .ReturnsAsync(new Tenant { Id = tenantId, Name = "Acme", Slug = "acme" });
        _installRepo.Setup(r => r.GetByInstallationIdAsync(12345L))
            .ReturnsAsync(new GitHubInstallation { Id = Guid.NewGuid(), InstallationId = 12345L, AccountLogin = "acme" });
        _installRepo.Setup(r => r.UpsertAsync(It.IsAny<GitHubInstallation>()))
            .ReturnsAsync((GitHubInstallation i) => i);

        ApiKey? stored = null;
        _apiKeyRepo.Setup(r => r.CreateAsync(It.IsAny<ApiKey>()))
            .ReturnsAsync((ApiKey k) => { k.Id = Guid.NewGuid(); stored = k; return k; });

        // The plaintext never leaves the service except on the secrets push.
        string? plaintext = null;
        _provisioner
            .Setup(p => p.PushAsync(
                It.IsAny<Guid>(),
                It.IsAny<IReadOnlyList<(string, string)>>(),
                "TAMMA_API_KEY",
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, IReadOnlyList<(string, string)> _, string _, string value, CancellationToken _) =>
            {
                plaintext = value;
                return (IReadOnlyList<SecretProvisionResult>)Array.Empty<SecretProvisionResult>();
            });

        await _service.HandleCallbackAsync(12345L, null, userId, tenantId);

        stored.Should().NotBeNull();
        plaintext.Should().NotBeNull();
        stored!.KeyPrefix.Should().Be(Tamma.Api.Auth.ApiKeyHasher.Prefix(plaintext!));
        stored.KeyHash.Should().Be(Tamma.Api.Auth.ApiKeyHasher.Hash(plaintext!));
    }

    [Test]
    public async Task HandleCallbackAsync_BridgesTheInstallation_BeforePushingSecrets()
    {
        // Epic 31 review (F-high) — DriverInstallationSecretsPusher resolves
        // the GitHub driver from the tenant_platform_installations row the
        // BRIDGE creates. The old push-then-bridge order meant a first-time
        // App install resolved no driver and provisioned ZERO repo secrets
        // (github_client_not_configured for every repo, nothing retried).
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();

        _userRepo.Setup(r => r.GetByIdAsync(userId))
            .ReturnsAsync(new User { Id = userId, Email = "test@example.com", TenantId = tenantId, GitHubId = 501 });
        _tenantRepo.Setup(r => r.GetByIdAsync(tenantId))
            .ReturnsAsync(new Tenant { Id = tenantId, Name = "Acme", Slug = "acme" });
        _installRepo.Setup(r => r.GetByInstallationIdAsync(12345L))
            .ReturnsAsync(new GitHubInstallation { Id = Guid.NewGuid(), InstallationId = 12345L, AccountLogin = "acme" });
        _installRepo.Setup(r => r.UpsertAsync(It.IsAny<GitHubInstallation>()))
            .ReturnsAsync((GitHubInstallation i) => i);

        var order = new List<string>();
        var bridge = new Mock<Tamma.Api.Services.Platforms.IGitHubInstallationBridge>();
        bridge
            .Setup(b => b.EnsureBridgedAsync(tenantId, 12345L, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("bridge"))
            .ReturnsAsync(true);
        _provisioner
            .Setup(p => p.PushAsync(
                It.IsAny<Guid>(),
                It.IsAny<IReadOnlyList<(string, string)>>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("push"))
            .ReturnsAsync((IReadOnlyList<SecretProvisionResult>)Array.Empty<SecretProvisionResult>());

        var service = new InstallationRouterService(
            _installRepo.Object,
            _eventRepo.Object,
            _tenantRepo.Object,
            _userRepo.Object,
            new MemoryCache(new MemoryCacheOptions()),
            _gitHubApp.Object,
            _provisioner.Object,
            _apiKeyRepo.Object,
            _logger.Object,
            webhookSignals: null,
            installationBridge: bridge.Object);

        var result = await service.HandleCallbackAsync(12345L, null, userId, tenantId);

        result.Success.Should().BeTrue();
        // The secrets pusher can only resolve a driver AFTER the bridge has
        // minted the tenant_platform_installations row.
        order.Should().Equal("bridge", "push");
    }

    [Test]
    public async Task HandleCallbackAsync_UnknownUser_ReturnsError()
    {
        var userId = Guid.NewGuid();
        _userRepo.Setup(r => r.GetByIdAsync(userId)).ReturnsAsync((User?)null);

        var result = await _service.HandleCallbackAsync(12345L, null, userId, Guid.NewGuid());

        result.Success.Should().BeFalse();
        result.ErrorReason.Should().Be("unknown_user");
        _installRepo.Verify(r => r.CreateAsync(It.IsAny<GitHubInstallation>()), Times.Never);
        _eventRepo.Verify(r => r.AppendAsync(It.IsAny<DomainEvent>()), Times.Never);
    }

    [Test]
    public async Task HandleCallbackAsync_ExistingInstallation_UpsertsAndEmitsEvent()
    {
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var entityId = Guid.NewGuid();

        _userRepo.Setup(r => r.GetByIdAsync(userId))
            .ReturnsAsync(new User { Id = userId, Email = "t@e.com", TenantId = tenantId, GitHubId = 501 });
        _tenantRepo.Setup(r => r.GetByIdAsync(tenantId))
            .ReturnsAsync(new Tenant { Id = tenantId, Name = "Acme", Slug = "acme" });

        _installRepo.Setup(r => r.GetByInstallationIdAsync(12345L))
            .ReturnsAsync(new GitHubInstallation
            {
                Id = entityId,
                InstallationId = 12345L,
                AccountLogin = "acme",
                AccountType = "Organization",
                TenantId = tenantId
            });

        _installRepo.Setup(r => r.UpsertAsync(It.IsAny<GitHubInstallation>()))
            .ReturnsAsync((GitHubInstallation i) => i);

        var result = await _service.HandleCallbackAsync(12345L, null, userId, tenantId);

        result.Success.Should().BeTrue();
        _installRepo.Verify(r => r.UpsertAsync(It.IsAny<GitHubInstallation>()), Times.Once);
    }

    // ─── HandleWebhookAsync: installation events ──────────────────────────────

    [Test]
    public async Task HandleWebhookAsync_InstallationCreated_PersistsInstallation()
    {
        var payload = JsonDocument.Parse("""
            {
              "action": "created",
              "installation": {
                "id": 987654,
                "app_id": 42,
                "account": {
                  "login": "acme-org",
                  "type": "Organization"
                },
                "permissions": { "issues": "write" }
              }
            }
            """).RootElement;

        _installRepo.Setup(r => r.UpsertAsync(It.IsAny<GitHubInstallation>()))
            .ReturnsAsync((GitHubInstallation i) => { i.Id = Guid.NewGuid(); return i; });

        var result = await _service.HandleWebhookAsync("installation", payload);

        result.Skipped.Should().BeFalse();
        result.Action.Should().Be("created");

        _installRepo.Verify(r => r.UpsertAsync(It.Is<GitHubInstallation>(
            i => i.InstallationId == 987654L && i.AccountLogin == "acme-org")),
            Times.Once);
        _eventRepo.Verify(r => r.AppendAsync(It.Is<DomainEvent>(
            e => e.Type == "INSTALLATION.CREATED.SUCCESS")),
            Times.Once);
    }

    [Test]
    public async Task HandleWebhookAsync_InstallationDeleted_HardDeletesInstallation()
    {
        // Audit finding 030 — switched from soft-delete (which collided with
        // SuspendedAt) to hard-delete; audit is preserved by the
        // INSTALLATION.DELETED.SUCCESS event below.
        var payload = JsonDocument.Parse("""
            {
              "action": "deleted",
              "installation": {
                "id": 987654,
                "account": { "login": "acme", "type": "Organization" }
              }
            }
            """).RootElement;

        var result = await _service.HandleWebhookAsync("installation", payload);

        result.Skipped.Should().BeFalse();
        result.Action.Should().Be("deleted");
        _installRepo.Verify(r => r.DeleteAsync(987654L), Times.Once);
        _eventRepo.Verify(r => r.AppendAsync(It.Is<DomainEvent>(
            e => e.Type == "INSTALLATION.DELETED.SUCCESS")),
            Times.Once);
    }

    [Test]
    public async Task HandleWebhookAsync_InstallationSuspend_FlipsSuspendedFlag()
    {
        var payload = JsonDocument.Parse("""
            {
              "action": "suspend",
              "installation": {
                "id": 12345,
                "account": { "login": "acme", "type": "Organization" }
              }
            }
            """).RootElement;

        var result = await _service.HandleWebhookAsync("installation", payload);

        result.Skipped.Should().BeFalse();
        result.Action.Should().Be("suspend");
        _installRepo.Verify(r => r.SetSuspendedAsync(12345L, true), Times.Once);
    }

    [Test]
    public async Task HandleWebhookAsync_InstallationUnsuspend_FlipsSuspendedFlag()
    {
        var payload = JsonDocument.Parse("""
            {
              "action": "unsuspend",
              "installation": {
                "id": 12345,
                "account": { "login": "acme", "type": "Organization" }
              }
            }
            """).RootElement;

        var result = await _service.HandleWebhookAsync("installation", payload);

        result.Skipped.Should().BeFalse();
        _installRepo.Verify(r => r.SetSuspendedAsync(12345L, false), Times.Once);
    }

    // ─── HandleWebhookAsync: installation_repositories ────────────────────────

    [Test]
    public async Task HandleWebhookAsync_ReposAdded_InsertsRepos()
    {
        var entityId = Guid.NewGuid();
        _installRepo.Setup(r => r.GetByInstallationIdAsync(12345L))
            .ReturnsAsync(new GitHubInstallation
            {
                Id = entityId,
                InstallationId = 12345L,
                AccountLogin = "acme",
                AccountType = "Organization"
            });

        var payload = JsonDocument.Parse("""
            {
              "action": "added",
              "installation": { "id": 12345 },
              "repositories_added": [
                { "id": 1, "full_name": "acme/repo1" },
                { "id": 2, "full_name": "acme/repo2" }
              ]
            }
            """).RootElement;

        var result = await _service.HandleWebhookAsync("installation_repositories", payload);

        result.Skipped.Should().BeFalse();
        _installRepo.Verify(r => r.AddRepoAsync(entityId, 1L, "acme/repo1"), Times.Once);
        _installRepo.Verify(r => r.AddRepoAsync(entityId, 2L, "acme/repo2"), Times.Once);
    }

    [Test]
    public async Task HandleWebhookAsync_ReposRemoved_SoftDeletesRepos()
    {
        var entityId = Guid.NewGuid();
        _installRepo.Setup(r => r.GetByInstallationIdAsync(12345L))
            .ReturnsAsync(new GitHubInstallation
            {
                Id = entityId,
                InstallationId = 12345L,
                AccountLogin = "acme",
                AccountType = "Organization"
            });

        var payload = JsonDocument.Parse("""
            {
              "action": "removed",
              "installation": { "id": 12345 },
              "repositories_removed": [
                { "id": 3, "full_name": "acme/repo3" }
              ]
            }
            """).RootElement;

        var result = await _service.HandleWebhookAsync("installation_repositories", payload);

        result.Skipped.Should().BeFalse();
        _installRepo.Verify(r => r.RemoveRepoAsync(entityId, 3L), Times.Once);
    }

    [Test]
    public async Task HandleWebhookAsync_ReposAdded_UnknownInstallation_Skips()
    {
        _installRepo.Setup(r => r.GetByInstallationIdAsync(99999L))
            .ReturnsAsync((GitHubInstallation?)null);

        var payload = JsonDocument.Parse("""
            {
              "action": "added",
              "installation": { "id": 99999 },
              "repositories_added": [{ "id": 1, "full_name": "a/b" }]
            }
            """).RootElement;

        var result = await _service.HandleWebhookAsync("installation_repositories", payload);

        // Unknown installation -> we skip quietly rather than crashing
        result.Skipped.Should().BeTrue();
        _installRepo.Verify(
            r => r.AddRepoAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<string>()),
            Times.Never);
    }

    // ─── HandleWebhookAsync: ignored / unknown events ─────────────────────────

    [Test]
    public async Task HandleWebhookAsync_UnknownEvent_ReturnsSkipped()
    {
        var payload = JsonDocument.Parse("""{ "action": "opened" }""").RootElement;

        var result = await _service.HandleWebhookAsync("pull_request", payload);

        result.Skipped.Should().BeTrue();
        result.EventType.Should().Be("pull_request");
        _installRepo.VerifyNoOtherCalls();
        _eventRepo.VerifyNoOtherCalls();
    }

    [Test]
    public async Task HandleWebhookAsync_InstallationWithUnknownAction_ReturnsSkipped()
    {
        var payload = JsonDocument.Parse("""
            {
              "action": "new_permissions_accepted",
              "installation": {
                "id": 12345,
                "account": { "login": "acme", "type": "Organization" }
              }
            }
            """).RootElement;

        var result = await _service.HandleWebhookAsync("installation", payload);

        result.Skipped.Should().BeTrue();
        result.Action.Should().Be("new_permissions_accepted");
    }

    [Test]
    public async Task HandleWebhookAsync_InstallationCreatedWithRepositories_InsertsRepos()
    {
        var payload = JsonDocument.Parse("""
            {
              "action": "created",
              "installation": {
                "id": 987654,
                "app_id": 42,
                "account": { "login": "acme", "type": "Organization" }
              },
              "repositories": [
                { "id": 10, "full_name": "acme/repo-a" },
                { "id": 20, "full_name": "acme/repo-b" }
              ]
            }
            """).RootElement;

        var entityId = Guid.NewGuid();
        _installRepo.Setup(r => r.UpsertAsync(It.IsAny<GitHubInstallation>()))
            .ReturnsAsync((GitHubInstallation i) => { i.Id = entityId; return i; });

        var result = await _service.HandleWebhookAsync("installation", payload);

        result.Skipped.Should().BeFalse();
        _installRepo.Verify(r => r.AddRepoAsync(entityId, 10L, "acme/repo-a"), Times.Once);
        _installRepo.Verify(r => r.AddRepoAsync(entityId, 20L, "acme/repo-b"), Times.Once);
    }

    // ─── HandleWebhookAsync: workflow_run (story 19-3 AC-7) ───────────────────

    /// <summary>
    /// Build a router with a real <see cref="WebhookSignalRegistry"/> wired.
    /// Captures the registry so the test can inspect / register waiters.
    /// </summary>
    private (InstallationRouterService Svc, Tamma.Activities.AgentDispatch.WebhookSignalRegistry Registry) BuildServiceWithSignals()
    {
        var registry = new Tamma.Activities.AgentDispatch.WebhookSignalRegistry();
        var svc = new InstallationRouterService(
            _installRepo.Object,
            _eventRepo.Object,
            _tenantRepo.Object,
            _userRepo.Object,
            new MemoryCache(new MemoryCacheOptions()),
            _gitHubApp.Object,
            _provisioner.Object,
            _apiKeyRepo.Object,
            _logger.Object,
            webhookSignals: registry);
        return (svc, registry);
    }

    [Test]
    public async Task HandleWebhookAsync_WorkflowRunCompleted_MatchesPendingWaiter()
    {
        var (svc, registry) = BuildServiceWithSignals();

        var payload = JsonDocument.Parse("""
            {
              "action": "completed",
              "workflow_run": {
                "id": 77777777,
                "status": "completed",
                "conclusion": "success",
                "html_url": "https://github.com/acme/widgets/actions/runs/77777777",
                "artifacts_url": "https://api.github.com/repos/acme/widgets/actions/runs/77777777/artifacts",
                "head_branch": "tamma/issue-42",
                "created_at": "2026-04-18T10:00:00Z",
                "updated_at": "2026-04-18T10:05:00Z"
              },
              "repository": { "full_name": "acme/widgets" }
            }
            """).RootElement;

        // Park a waiter that expects a branch-fallback match.
        var waitKey = new Tamma.Activities.AgentDispatch.AgentWebhookSignalKey(
            Repository: "acme/widgets",
            HeadBranch: "tamma/issue-42",
            SessionId: "sess_abc",
            WorkflowRunId: null);
        var waitTask = registry.WaitForSignalAsync(waitKey, TimeSpan.FromSeconds(10));

        // Let the wait register before the webhook publishes.
        var deadline = DateTime.UtcNow.AddSeconds(1);
        while (registry.PendingWaiterCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        var result = await svc.HandleWebhookAsync("workflow_run", payload);

        result.Skipped.Should().BeFalse("a matching Tamma waiter was parked");
        result.EventType.Should().Be("workflow_run");
        result.Action.Should().Be("completed");

        var signal = await waitTask;
        signal.Should().NotBeNull();
        signal!.WorkflowRunId.Should().Be(77777777);
        signal.Conclusion.Should().Be("success");
        signal.Status.Should().Be("completed");
        signal.WorkflowRunUrl.Should().Be("https://github.com/acme/widgets/actions/runs/77777777");
    }

    [Test]
    public async Task HandleWebhookAsync_WorkflowRunCompleted_NoWaiter_ReturnsSkipped()
    {
        var (svc, registry) = BuildServiceWithSignals();

        var payload = JsonDocument.Parse("""
            {
              "action": "completed",
              "workflow_run": {
                "id": 42,
                "status": "completed",
                "conclusion": "failure",
                "html_url": "https://github.com/acme/widgets/actions/runs/42",
                "artifacts_url": "https://api.github.com/repos/acme/widgets/actions/runs/42/artifacts",
                "head_branch": "main",
                "created_at": "2026-04-18T10:00:00Z",
                "updated_at": "2026-04-18T10:01:00Z"
              },
              "repository": { "full_name": "acme/widgets" }
            }
            """).RootElement;

        var result = await svc.HandleWebhookAsync("workflow_run", payload);

        result.Skipped.Should().BeTrue(
            "an unmatched workflow_run is almost always a non-Tamma-dispatched run");
        registry.PendingWaiterCount.Should().Be(0);
    }

    [Test]
    public async Task HandleWebhookAsync_WorkflowRun_NonCompletedAction_IsSkipped()
    {
        var (svc, _) = BuildServiceWithSignals();

        var payload = JsonDocument.Parse("""
            {
              "action": "in_progress",
              "workflow_run": { "id": 1, "head_branch": "main" },
              "repository": { "full_name": "acme/widgets" }
            }
            """).RootElement;

        var result = await svc.HandleWebhookAsync("workflow_run", payload);

        result.Skipped.Should().BeTrue(
            "only terminal workflow_run.completed is relevant to the monitor");
    }

    [Test]
    public async Task HandleWebhookAsync_WorkflowRun_NoRegistry_IsSkipped()
    {
        // Default _service uses the base setup with no registry.
        var payload = JsonDocument.Parse("""
            {
              "action": "completed",
              "workflow_run": { "id": 1, "head_branch": "main" },
              "repository": { "full_name": "acme/widgets" }
            }
            """).RootElement;

        var result = await _service.HandleWebhookAsync("workflow_run", payload);

        result.Skipped.Should().BeTrue(
            "self-hosted deployments without the registry fall through");
    }

    [Test]
    public async Task HandleWebhookAsync_WorkflowRun_MissingWorkflowRun_IsSkipped()
    {
        var (svc, _) = BuildServiceWithSignals();

        var payload = JsonDocument.Parse("""
            {
              "action": "completed",
              "repository": { "full_name": "acme/widgets" }
            }
            """).RootElement;

        var result = await svc.HandleWebhookAsync("workflow_run", payload);

        result.Skipped.Should().BeTrue();
    }
}
