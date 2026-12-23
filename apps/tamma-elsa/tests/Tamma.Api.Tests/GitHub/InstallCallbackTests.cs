using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.GitHub;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.GitHub;

namespace Tamma.Api.Tests.GitHub;

/// <summary>
/// Who may link a GitHub App installation to an organization: the install link, GitHub's redirect back and
/// the signed webhook, as requests against the real endpoints, router and installation table.
/// </summary>
[TestFixture]
public class InstallCallbackTests
{
    private const string Secret = "test-secret-at-least-32-characters-long-x";
    private const long Installation = 77;

    private sealed record Person(Guid Id, Guid Org, long? GitHubId, string Login)
    {
        public string Role { get; set; } = "admin";
    }

    private readonly Person _ann = new(Guid.NewGuid(), Guid.NewGuid(), 501, "ann");
    private readonly Person _bob = new(Guid.NewGuid(), Guid.NewGuid(), 502, "bob");
    private Mock<IGitHubAppInstallationReader> _gitHub = null!;
    private Mock<IInstallationSecretsPusher> _secrets = null!;
    private Mock<IApiKeyRepository> _keys = null!;
    private TimeSpan _wait;
    private TimeSpan _readTime;
    private int _reads;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    [SetUp]
    public async Task SetUp()
    {
        _ann.Role = _bob.Role = "admin";
        _wait = _readTime = TimeSpan.Zero;
        _reads = 0;
        Person[] people = [_ann, _bob];
        _gitHub = new Mock<IGitHubAppInstallationReader>();
        GitHubSays(GitHubAppReadResult<GitHubAppInstallationDetails>.NotConfigured());
        _gitHub.Setup(g => g.ListInstallationReposAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitHubAppReadResult<IReadOnlyList<GitHubAppInstallationRepo>>.NotConfigured());
        _secrets = new Mock<IInstallationSecretsPusher>();
        _secrets.Setup(s => s.PushAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _keys = new Mock<IApiKeyRepository>();
        _keys.Setup(k => k.ListByOwnerAsync(It.IsAny<string>())).ReturnsAsync([]);
        _keys.Setup(k => k.CreateAsync(It.IsAny<ApiKey>())).ReturnsAsync((ApiKey k) => k);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Secret"] = Secret, ["GitHubApp:InstallUrl"] = "https://github.test/install", ["Dashboard:CustomerUrl"] = "https://dash.test",
        });
        var database = Guid.NewGuid().ToString();
        builder.Services.AddDbContext<ControlPlaneDbContext>(o => o.UseInMemoryDatabase(database));
        builder.Services.AddScoped<IInstallationRepository, InMemoryInstallations>();
        builder.Services.AddSingleton(Mock.Of<IEventRepository>());
        builder.Services.AddSingleton(_gitHub.Object);
        builder.Services.AddSingleton(_secrets.Object);
        builder.Services.AddSingleton(_keys.Object);
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton(this);

        var users = new Mock<IUserRepository>();
        var tenants = new Mock<ITenantRepository>();
        var members = new Mock<ITenantMembershipRepository>();
        foreach (var p in people)
        {
            users.Setup(u => u.GetByIdAsync(p.Id)).ReturnsAsync(new User { Id = p.Id, Email = $"{p.Login}@example.com", TenantId = p.Org, GitHubId = p.GitHubId, GitHubLogin = p.Login });
            tenants.Setup(t => t.GetByIdAsync(p.Org)).ReturnsAsync(new Tenant { Id = p.Org, Name = $"{p.Login}'s", Slug = p.Login });
            members.Setup(m => m.GetRoleAsync(p.Org, p.Id)).ReturnsAsync(() => p.Role);
        }
        builder.Services.AddSingleton(users.Object);
        builder.Services.AddSingleton(tenants.Object);
        builder.Services.AddSingleton(members.Object);
        builder.Services.AddScoped<IInstallationRouterService>(s => new InstallationRouterService(
            s.GetRequiredService<IInstallationRepository>(), s.GetRequiredService<IEventRepository>(), tenants.Object, users.Object,
            s.GetRequiredService<IMemoryCache>(), _gitHub.Object, _secrets.Object, _keys.Object, NullLogger<InstallationRouterService>.Instance, webhookWait: _wait));

        _app = builder.Build();
        _app.Use((context, next) =>
        {
            if (people.FirstOrDefault(p => p.Login == context.Request.Headers["X-Person"]) is { } p)
                context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", p.Id.ToString()), new Claim("tenantId", p.Org.ToString()), new Claim("role", p.Role)], "test", "sub", "role"));
            return next();
        });
        _app.MapGet("/api/v1/onboarding/install-github", OnboardingEndpoints.InstallGitHub);
        _app.MapGet("/api/github/callback", GitHubEndpoints.Callback);
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    [TearDown]
    public async Task TearDown()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    /// <summary>
    /// The real repository. Only marking a link as used is one SQL statement, which the in-memory database
    /// can't run: <see cref="UsedInstallStatePostgresTests"/> covers that one.
    /// </summary>
    private sealed class InMemoryInstallations(ControlPlaneDbContext db, IMemoryCache used, InstallCallbackTests test)
        : InstallationRepository(db), IInstallationRepository
    {
        Task<bool> IInstallationRepository.UseInstallStateAsync(string nonce, DateTime expiresAt)
        {
            var first = !used.TryGetValue(nonce, out _);
            used.Set(nonce, true);
            return Task.FromResult(first);
        }

        async Task<long?> IInstallationRepository.GetInstalledByAsync(long installationId, CancellationToken ct)
        {
            test._reads++;
            await Task.Delay(test._readTime, ct);
            return await GetInstalledByAsync(installationId, ct);
        }
    }

    private void GitHubSays(GitHubAppReadResult<GitHubAppInstallationDetails> answer) =>
        _gitHub.Setup(g => g.GetInstallationAsync(Installation, It.IsAny<CancellationToken>())).ReturnsAsync(answer);

    private async Task<string> GetAsync(string url, Person? who)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (who is not null) request.Headers.Add("X-Person", who.Login);
        using var response = await _client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        return response.Headers.Location!.ToString();
    }

    private async Task<string> StateForAsync(Person who) =>
        HttpUtility.ParseQueryString(new Uri(await GetAsync("/api/v1/onboarding/install-github", who)).Query)["state"]!;

    private Task<string> ComeBackAsync(Person? who, string? state) => GetAsync(
        $"/api/github/callback?installation_id={Installation}&setup_action=install" + (state is null ? "" : $"&state={Uri.EscapeDataString(state)}"), who);

    private async Task WebhookAsync(string action, long sender = 501, string login = "ann")
    {
        using var scope = _app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IInstallationRouterService>().HandleWebhookAsync("installation", JsonDocument.Parse($$$"""
            {"action":"{{{action}}}","installation":{"id":{{{Installation}}},"account":{"login":"acme","type":"Organization","id":900}},
             "sender":{"id":{{{sender}}},"login":"{{{login}}}"},"repositories":[{"id":1,"full_name":"acme/web"}]}
            """).RootElement);
    }

    private async Task<GitHubInstallation?> StoredAsync()
    {
        using var scope = _app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>().GitHubInstallations.AsNoTracking().SingleOrDefaultAsync();
    }

    private async Task ChangeAsync(Action<GitHubInstallation> change)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        change(await db.GitHubInstallations.SingleAsync());
        await db.SaveChangesAsync();
    }

    private async Task NothingIsLinkedAsync(Guid? stillLinkedTo = null)
    {
        (await StoredAsync())?.TenantId.Should().Be(stillLinkedTo);
        _keys.Verify(k => k.CreateAsync(It.IsAny<ApiKey>()), Times.Never);
        _secrets.Verify(s => s.PushAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>A token signed with the server's key, for the cases the server itself never issues.</summary>
    private static string Signed(Person who, DateTimeOffset expires, string typ = "github-install-state")
    {
        static string Encode(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var body = Encode("""{"alg":"HS256","typ":"JWT"}"""u8.ToArray()) + "." + Encode(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["sub"] = who.Id.ToString(), ["tid"] = who.Org.ToString(), ["nonce"] = "abc", ["exp"] = expires.ToUnixTimeSeconds(), ["typ"] = typ,
        }));
        return body + "." + Encode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(body)));
    }

    // ─── Linked ───────────────────────────────────────────────────────────────

    [Test]
    public async Task The_person_who_installed_it_links_it_to_their_organization()
    {
        await WebhookAsync("created");

        (await ComeBackAsync(_ann, await StateForAsync(_ann))).Should().Be("https://dash.test/onboarding/success");

        (await StoredAsync())!.TenantId.Should().Be(_ann.Org);
        _keys.Verify(k => k.CreateAsync(It.Is<ApiKey>(a => a.TenantId == _ann.Org)), Times.Once);
        _secrets.Verify(s => s.PushAsync(_ann.Org, It.IsAny<IReadOnlyList<(string, string)>>(), "TAMMA_API_KEY", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── The state ────────────────────────────────────────────────────────────

    [TestCase("missing")]
    [TestCase("changed")]
    [TestCase("expired")]
    [TestCase("another kind of token")]
    [TestCase("someone else's")]
    public async Task Without_a_valid_state_of_this_person_nothing_is_linked(string which)
    {
        await WebhookAsync("created");
        var valid = await StateForAsync(_ann);
        var state = which switch
        {
            "missing" => null,
            "changed" => valid[..^4] + (valid.EndsWith("AAAA", StringComparison.Ordinal) ? "BBBB" : "AAAA"),
            "expired" => Signed(_ann, DateTimeOffset.UtcNow.AddMinutes(-1)),
            "another kind of token" => Signed(_ann, DateTimeOffset.UtcNow.AddMinutes(5), "access"),
            _ => await StateForAsync(_bob),
        };

        (await ComeBackAsync(_ann, state)).Should().Be("https://dash.test/onboarding/error?reason=link_expired&installation_id=77");

        await NothingIsLinkedAsync();
    }

    [Test]
    public async Task A_state_links_once()
    {
        await WebhookAsync("created");
        var state = await StateForAsync(_ann);
        await ComeBackAsync(_ann, state);
        await ChangeAsync(i => i.TenantId = null);

        (await ComeBackAsync(_ann, state)).Should().Contain("reason=link_expired");

        (await StoredAsync())!.TenantId.Should().BeNull();
    }

    [Test]
    public async Task Only_owners_and_admins_link()
    {
        await WebhookAsync("created");
        var state = await StateForAsync(_ann);
        _ann.Role = "member";

        (await ComeBackAsync(_ann, state)).Should().Contain("reason=not_allowed");
        (await GetAsync("/api/v1/onboarding/install-github", _ann)).Should().Be("https://dash.test/onboarding/error?reason=not_allowed");

        await NothingIsLinkedAsync();
    }

    // ─── GitHub's confirmation ────────────────────────────────────────────────

    [TestCase(502, "bob")]
    [TestCase(999, "ann")]
    public async Task Someone_who_did_not_install_it_cannot_link_it(long sender, string login)
    {
        await WebhookAsync("created", sender, login);

        (await ComeBackAsync(_ann, await StateForAsync(_ann))).Should().Be("https://dash.test/onboarding/error?reason=not_confirmed&installation_id=77");

        await NothingIsLinkedAsync();
    }

    [Test]
    public async Task The_webhook_may_arrive_a_moment_after_the_person()
    {
        _wait = TimeSpan.FromSeconds(10);
        var answer = ComeBackAsync(_ann, await StateForAsync(_ann));
        await Task.Delay(400);
        await WebhookAsync("created");

        (await answer).Should().EndWith("/onboarding/success");

        (await StoredAsync())!.TenantId.Should().Be(_ann.Org);
    }

    [Test]
    public async Task Slow_reads_do_not_make_the_wait_longer()
    {
        (_wait, _readTime) = (TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(400));

        (await ComeBackAsync(_ann, await StateForAsync(_ann))).Should().Contain("reason=not_confirmed");

        // Read, wait, read, wait, read: past the 900 ms. Counting only the delays would read five times.
        _reads.Should().BeInRange(2, 3);
    }

    [Test]
    public async Task The_wait_ends_when_the_person_leaves()
    {
        _wait = TimeSpan.FromMinutes(5);
        using var left = new CancellationTokenSource(300);
        using var scope = _app.Services.CreateScope();
        var callback = () => scope.ServiceProvider.GetRequiredService<IInstallationRouterService>()
            .HandleCallbackAsync(Installation, null, _ann.Id, _ann.Org, left.Token);

        await callback.Should().ThrowAsync<OperationCanceledException>();
    }

    [TestCase(501, "User", true)]
    [TestCase(501, "Organization", false)]
    [TestCase(502, "User", false)]
    public async Task A_personal_account_is_confirmed_by_GitHubs_answer(long account, string type, bool linked)
    {
        GitHubSays(GitHubAppReadResult<GitHubAppInstallationDetails>.Ok(new(Installation, "ann", type, 1, "{}", null, account)));

        await ComeBackAsync(_ann, await StateForAsync(_ann));

        (await StoredAsync())?.TenantId.Should().Be(_ann.Org);
        (await StoredAsync() is not null).Should().Be(linked);
    }

    [Test]
    public async Task An_installation_nobody_told_us_about_is_not_linked()
    {
        (await ComeBackAsync(_ann, await StateForAsync(_ann))).Should().Contain("reason=not_confirmed");

        (await StoredAsync()).Should().BeNull();
        await NothingIsLinkedAsync();
    }

    // ─── Already linked, no session, suspended ────────────────────────────────

    [Test]
    public async Task An_installation_of_another_organization_stays_there()
    {
        await WebhookAsync("created");
        await ChangeAsync(i => i.TenantId = _bob.Org);

        var answer = await ComeBackAsync(_ann, await StateForAsync(_ann));

        answer.Should().Be("https://dash.test/onboarding/error?reason=linked_elsewhere");
        await NothingIsLinkedAsync(stillLinkedTo: _bob.Org);
    }

    [Test]
    public async Task Without_a_session_it_stays_unlinked_until_the_same_person_claims_it()
    {
        await WebhookAsync("created");
        (await ComeBackAsync(null, null)).Should().Be("https://dash.test/onboarding/success?orphan=1&installation_id=77");
        await NothingIsLinkedAsync();

        // Someone else asks for it first.
        var others = await GetAsync($"/api/v1/onboarding/install-github?installation_id={Installation}", _bob);
        others.Should().StartWith("/api/github/callback?installation_id=77&state=");
        (await GetAsync(others, _bob)).Should().Contain("reason=not_confirmed");
        await NothingIsLinkedAsync();

        var claim = await GetAsync($"/api/v1/onboarding/install-github?installation_id={Installation}", _ann);
        (await GetAsync(claim, _ann)).Should().Be("https://dash.test/onboarding/success");
        (await StoredAsync())!.TenantId.Should().Be(_ann.Org);
    }

    [Test]
    public async Task Coming_back_to_an_installation_already_linked_here_needs_no_state()
    {
        await WebhookAsync("created");
        await ComeBackAsync(_ann, await StateForAsync(_ann));

        (await ComeBackAsync(_ann, null)).Should().Be("https://dash.test/onboarding/success");
        (await StoredAsync())!.TenantId.Should().Be(_ann.Org);
    }

    [Test]
    public async Task An_installation_linked_here_before_installers_were_stored_stays_as_it_is()
    {
        await WebhookAsync("created");
        await ChangeAsync(i => { i.TenantId = _ann.Org; i.InstalledByGitHubId = null; });

        (await ComeBackAsync(_ann, await StateForAsync(_ann))).Should().Be("https://dash.test/onboarding/success");

        await NothingIsLinkedAsync(stillLinkedTo: _ann.Org);
    }

    [Test]
    public async Task A_suspended_installation_stays_suspended_until_GitHub_says_otherwise()
    {
        await WebhookAsync("created");
        await WebhookAsync("suspend");

        await ComeBackAsync(_ann, await StateForAsync(_ann));
        (await StoredAsync())!.SuspendedAt.Should().NotBeNull("GitHub was not asked");
        await WebhookAsync("created");
        (await StoredAsync())!.SuspendedAt.Should().NotBeNull("the same webhook again says nothing new");

        var suspended = new GitHubAppInstallationDetails(Installation, "acme", "Organization", 1, "{}", DateTime.UtcNow);
        GitHubSays(GitHubAppReadResult<GitHubAppInstallationDetails>.Ok(suspended));
        await ComeBackAsync(_ann, await StateForAsync(_ann));
        (await StoredAsync())!.SuspendedAt.Should().NotBeNull("GitHub says it is suspended");

        GitHubSays(GitHubAppReadResult<GitHubAppInstallationDetails>.Ok(suspended with { SuspendedAt = null }));
        await ComeBackAsync(_ann, await StateForAsync(_ann));
        (await StoredAsync())!.SuspendedAt.Should().BeNull();
    }

    [Test]
    public async Task An_installation_GitHub_does_not_know_is_not_linked()
    {
        await WebhookAsync("created");
        GitHubSays(GitHubAppReadResult<GitHubAppInstallationDetails>.Failed("installation_not_found"));

        (await ComeBackAsync(_ann, await StateForAsync(_ann))).Should().Contain("reason=not_confirmed");

        await NothingIsLinkedAsync();
    }
}
