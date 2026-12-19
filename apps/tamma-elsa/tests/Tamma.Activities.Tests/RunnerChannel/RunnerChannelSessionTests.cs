using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.RunnerChannel;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Activities.Tests.RunnerChannel;

/// <summary>
/// The runner channel's session: a run proves itself with its job's GitHub OIDC token and gets a
/// single-use ticket, only for the pending run Tamma dispatched for that tenant, session, workflow
/// and branch.
/// </summary>
[TestFixture]
public class RunnerChannelSessionTests
{
    internal static readonly Guid Tenant = Guid.Parse("0192a8b0-7777-7abc-8def-000000000001");
    private const string Session = "sess-1";
    private const string Repo = "acme/app";
    private static readonly DateTime Dispatched = DateTime.Parse("2026-12-07T09:00:00Z").ToUniversalTime();
    private AgentRunWait _wait = null!;

    private RunnerChannelOptions _options = null!;
    private RunnerChannelSessions _sessions = null!;
    private Mock<IAgentRunWaitRepository> _waits = null!;
    private RecordedEvents _events = null!;
    private FakeIdentities _identities = null!;

    [SetUp]
    public void SetUp()
    {
        _options = new RunnerChannelOptions { PublicUrl = "https://api.tamma.test" };
        _sessions = new RunnerChannelSessions();
        _waits = new Mock<IAgentRunWaitRepository>();
        _wait = new AgentRunWait
        {
            TenantId = Tenant, SessionId = Session, Repository = Repo, BranchName = "main",
            WorkflowFile = "tamma-agent.yml", DispatchedAt = Dispatched,
        };
        _waits.Setup(w => w.FindPendingBySessionByTenantAsync(Tenant, Session, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _wait);
        _events = new RecordedEvents();
        _identities = new FakeIdentities();
    }

    private static FluentAssertions.Equivalency.EquivalencyAssertionOptions<RunnerChannelSession> ToTheSecond(
        FluentAssertions.Equivalency.EquivalencyAssertionOptions<RunnerChannelSession> o)
        => o.Using<DateTime>(c => c.Subject.Should().BeCloseTo(c.Expectation, TimeSpan.FromSeconds(1))).WhenTypeIs<DateTime>();

    private RunnerChannelSessionService Service() => new(
        _options, _identities, _waits.Object, _sessions, _events.Channel(), NullLogger<RunnerChannelSessionService>.Instance);

    private static RunnerIdentity Identity(
        string repo = Repo, long runId = 42, string file = "tamma-agent.yml", string evt = "workflow_dispatch",
        string gitRef = "refs/heads/main", string? workflowRef = null)
        => new(repo, runId, workflowRef ?? $"{repo}/.github/workflows/{file}@{gitRef}", evt, gitRef);

    [Test]
    public async Task AValidRun_GetsASingleUseTicket_AndTheOpeningIsATenantEvent()
    {
        _identities.Next = Identity();

        var result = await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None);

        var opened = result.Should().BeOfType<RunnerSessionResult.Opened>().Subject;
        opened.Session.Should().BeEquivalentTo(new { TenantId = Tenant, SessionId = Session, Repository = Repo, RunId = 42L });
        opened.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow + _options.TicketLifetime, TimeSpan.FromSeconds(5));
        _sessions.Validate(opened.Ticket, RunnerTokenKind.Ticket)!.Value.Session.Should().BeEquivalentTo(opened.Session, ToTheSecond);
        _sessions.Validate(opened.Ticket, RunnerTokenKind.Run).Should().BeNull("a ticket is not a run token");

        var evt = _events.Single(RunnerChannelEventTypes.SessionOpened);
        evt.TenantId.Should().Be(Tenant);
        evt.Tags.Should().Contain("\"sessionId\":\"sess-1\"").And.Contain("\"runId\":\"42\"").And.Contain("\"repository\":\"acme/app\"");
        _events.All.Should().NotContain(e => e.Data.Contains(opened.Ticket) || e.Tags.Contains(opened.Ticket), "a token is never recorded");
    }

    [Test]
    public async Task AnInvalidToken_IsRefused_AtPlatformScope()
    {
        _identities.Next = null;

        var result = await Service().OpenAsync(Tenant.ToString(), Session, "forged", CancellationToken.None);

        result.Should().BeOfType<RunnerSessionResult.Refused>().Which.Should().BeEquivalentTo(new { Code = "invalid_identity", Status = 401 });
        _events.Single(RunnerChannelEventTypes.SessionRefused).TenantId.Should().BeNull(
            "nobody trusts the caller yet, so it cannot write into the tenant's stream");
    }

    [Test]
    public async Task EveryMismatch_IsRefusedWithItsOwnCode()
    {
        (RunnerIdentity Identity, string Code)[] cases =
        {
            (Identity(repo: "evil/app"), "repository_mismatch"),
            (Identity(file: "other.yml"), "workflow_mismatch"),
            // The right file, from a branch Tamma did not dispatch on (anyone who can push a branch could edit it there).
            (Identity(gitRef: "refs/heads/feature-x"), "workflow_mismatch"),
            (Identity(workflowRef: $"{Repo}/.github/workflows/tamma-agent.yml@refs/heads/feature-x"), "workflow_mismatch"),
            // The right file name in another folder or another repository's reusable workflow.
            (Identity(workflowRef: $"{Repo}/.github/workflows/sub/tamma-agent.yml@refs/heads/main"), "workflow_mismatch"),
            (Identity(workflowRef: "evil/tools/.github/workflows/tamma-agent.yml@refs/heads/main"), "workflow_mismatch"),
            (Identity(evt: "push"), "event_mismatch"),
        };
        foreach (var (identity, code) in cases)
        {
            _identities.Next = identity;
            var result = await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None);
            result.Should().BeOfType<RunnerSessionResult.Refused>().Which.Code.Should().Be(code);
        }
    }

    [Test]
    public async Task AWaitWithNoWorkflowFile_ExpectsTheDefaultRunnerFile()
    {
        _wait.WorkflowFile = null;
        _identities.Next = Identity(file: "other.yml");
        (await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None))
            .Should().BeOfType<RunnerSessionResult.Refused>().Which.Code.Should().Be("workflow_mismatch");
        _identities.Next = Identity();
        (await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None))
            .Should().BeOfType<RunnerSessionResult.Opened>();
    }

    [Test]
    public async Task ASessionBindsToTheFirstRun_AnotherRunCannotTakeItOver()
    {
        _identities.Next = Identity(runId: 42);
        (await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None)).Should().BeOfType<RunnerSessionResult.Opened>();

        _identities.Next = Identity(runId: 42);
        (await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None))
            .Should().BeOfType<RunnerSessionResult.Opened>("the same run may ask again (a re-run of its jobs)");

        _identities.Next = Identity(runId: 43);
        (await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None))
            .Should().BeOfType<RunnerSessionResult.Refused>().Which.Code.Should().Be("run_mismatch");

        _wait.DispatchedAt = Dispatched.AddMinutes(30); // Tamma re-dispatched the session
        (await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None))
            .Should().BeOfType<RunnerSessionResult.Opened>("a new dispatch binds to its own run");
    }

    [Test]
    public async Task ASessionTammaHasNotRecordedYet_IsUnknown_SoTheRunnerRetries()
    {
        _identities.Next = Identity();
        (await Service().OpenAsync(Tenant.ToString(), "not-yet", "oidc", CancellationToken.None))
            .Should().BeOfType<RunnerSessionResult.Refused>().Which.Should().BeEquivalentTo(new { Code = "unknown_session", Status = 404 });
    }

    [Test]
    public async Task AChannelThatIsOff_OrABadRequest_IsRefusedBeforeTheTokenIsRead()
    {
        _identities.Next = Identity();
        (await Service().OpenAsync("not-a-guid", Session, "oidc", CancellationToken.None))
            .Should().BeOfType<RunnerSessionResult.Refused>().Which.Code.Should().Be("bad_request");
        _options.PublicUrl = null;
        (await Service().OpenAsync(Tenant.ToString(), Session, "oidc", CancellationToken.None))
            .Should().BeOfType<RunnerSessionResult.Refused>().Which.Code.Should().Be("channel_disabled");
        _identities.Calls.Should().Be(0);
    }

    [Test]
    public void AToken_IsSignedByTheServer_AndAnotherProcessWithTheSameKeyAcceptsIt()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var session = new RunnerChannelSession(Tenant, Session, Repo, 42, DateTime.UtcNow.AddHours(1));
        var token = new RunnerChannelSessions(key: key).Issue(session, RunnerTokenKind.Run);

        var afterARestart = new RunnerChannelSessions(key: key);
        afterARestart.Validate(token, RunnerTokenKind.Run)!.Value.Session.Should().BeEquivalentTo(session, ToTheSecond);
        afterARestart.Validate(token, RunnerTokenKind.Ticket).Should().BeNull("a run token is not a ticket");
        new RunnerChannelSessions(key: RandomNumberGenerator.GetBytes(32)).Validate(token, RunnerTokenKind.Run).Should().BeNull("another server's key");

        var dot = token.IndexOf('.');
        var forgedPayload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            $"{{\"v\":1,\"k\":\"run\",\"n\":\"x\",\"t\":\"{Tenant}\",\"s\":\"other\",\"repo\":\"{Repo}\",\"r\":42,\"exp\":4102444800}}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        afterARestart.Validate(forgedPayload + token[dot..], RunnerTokenKind.Run).Should().BeNull("a changed session does not match its signature");
        afterARestart.Validate("a.b.c", RunnerTokenKind.Run).Should().BeNull();
    }

    [Test]
    public void TheKey_IsItsOwnSetting_OrDerivedFromTheTenantKey_OrNone()
    {
        IConfiguration Config(params (string, string)[] values)
            => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Item1, v => (string?)v.Item2)).Build();
        var own = RandomNumberGenerator.GetBytes(32);
        var shared = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        RunnerChannelSessions.KeyFrom(Config(("RunnerChannel:TokenKey", Convert.ToBase64String(own)), ("Cranl:EncryptionKey", shared)))
            .Should().Equal(own);
        var derived = RunnerChannelSessions.KeyFrom(Config(("Cranl:EncryptionKey", shared)));
        derived.Should().HaveCount(32).And.Equal(RunnerChannelSessions.KeyFrom(Config(("Cranl:EncryptionKey", shared))), "every process derives the same key");
        derived.Should().NotEqual(Convert.FromBase64String(shared), "the tenant key itself is never used to sign");
        RunnerChannelSessions.KeyFrom(Config()).Should().BeNull();
        FluentActions.Invoking(() => RunnerChannelSessions.KeyFrom(Config(("RunnerChannel:TokenKey", "c2hvcnQ="))))
            .Should().Throw<InvalidOperationException>();
    }

    [Test]
    public async Task ARunIsLive_OnlyWhileItsWaitIsPending_AndALookupThatFailsIsNotLive()
    {
        var services = new ServiceCollection().AddSingleton(_waits.Object).BuildServiceProvider();
        var liveness = new AgentRunWaitLiveness(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentRunWaitLiveness>.Instance);
        var session = new RunnerChannelSession(Tenant, Session, Repo, 42, DateTime.UtcNow.AddHours(1));

        (await liveness.IsLiveAsync(session, CancellationToken.None)).Should().BeTrue();
        (await liveness.IsLiveAsync(session with { SessionId = "done" }, CancellationToken.None)).Should().BeFalse("no pending wait");
        (await liveness.IsLiveAsync(session with { Repository = "evil/app" }, CancellationToken.None)).Should().BeFalse();
        _waits.Setup(w => w.FindPendingBySessionByTenantAsync(Tenant, Session, It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());
        (await liveness.IsLiveAsync(session, CancellationToken.None)).Should().BeFalse("fail closed");
    }

    [Test]
    public void ATokenRunsOut_AndAnUnknownTokenIsNothing()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-07T10:00:00Z"));
        var sessions = new RunnerChannelSessions(clock);
        var token = sessions.Issue(new RunnerChannelSession(Tenant, Session, Repo, 42, clock.GetUtcNow().UtcDateTime.AddMinutes(60)), RunnerTokenKind.Run);

        sessions.Validate(token, RunnerTokenKind.Run).Should().NotBeNull();
        sessions.Validate(token + "x", RunnerTokenKind.Run).Should().BeNull();
        sessions.Validate(null, RunnerTokenKind.Run).Should().BeNull();
        clock.Now = clock.Now.AddMinutes(61);
        sessions.Validate(token, RunnerTokenKind.Run).Should().BeNull("past its expiry a token opens nothing");
    }

    [Test]
    public void ATicket_IsSpentOnce()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-07T10:00:00Z"));
        var sessions = new RunnerChannelSessions(clock);
        var ticket = sessions.Issue(new RunnerChannelSession(Tenant, Session, Repo, 42, clock.GetUtcNow().UtcDateTime.AddMinutes(15)), RunnerTokenKind.Ticket);
        var (session, id) = sessions.Validate(ticket, RunnerTokenKind.Ticket)!.Value;

        sessions.TryRedeem(id, session.ExpiresAt).Should().BeTrue();
        sessions.TryRedeem(id, session.ExpiresAt).Should().BeFalse("a ticket opens one socket");
        var other = sessions.Validate(sessions.Issue(session, RunnerTokenKind.Ticket), RunnerTokenKind.Ticket)!.Value;
        other.TokenId.Should().NotBe(id, "every ticket has its own id");
        sessions.TryRedeem(other.TokenId, other.Session.ExpiresAt).Should().BeTrue();
    }

    // ── GitHub's OIDC token ─────────────────────────────────────────────

    [Test]
    public async Task TheOidcValidator_AcceptsOnlyAGitHubActionsTokenForTheChannelAudience()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "k1" };
        var config = new OpenIdConnectConfiguration { Issuer = GitHubActionsOidcValidator.Issuer };
        config.SigningKeys.Add(key);
        var validator = new GitHubActionsOidcValidator(_options, NullLogger<GitHubActionsOidcValidator>.Instance,
            new StaticConfigurationManager<OpenIdConnectConfiguration>(config));

        string Token(string issuer = GitHubActionsOidcValidator.Issuer, string? audience = null, DateTime? expires = null,
            bool withRunId = true, SecurityKey? signWith = null)
        {
            var claims = new Dictionary<string, object>
            {
                ["repository"] = Repo,
                ["workflow_ref"] = $"{Repo}/.github/workflows/tamma-agent.yml@refs/heads/main",
                ["event_name"] = "workflow_dispatch",
                ["ref"] = "refs/heads/main",
            };
            if (withRunId) claims["run_id"] = "12345";
            var exp = expires ?? DateTime.UtcNow.AddMinutes(5);
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = audience ?? _options.Audience,
                NotBefore = exp.AddMinutes(-10),
                IssuedAt = exp.AddMinutes(-10),
                Expires = exp,
                Claims = claims,
                SigningCredentials = new SigningCredentials(signWith ?? key, SecurityAlgorithms.RsaSha256),
            });
        }

        (await validator.ValidateAsync(Token(), CancellationToken.None)).Should().Be(
            new RunnerIdentity(Repo, 12345, $"{Repo}/.github/workflows/tamma-agent.yml@refs/heads/main", "workflow_dispatch", "refs/heads/main"));
        (await validator.ValidateAsync(Token(audience: "someone-else"), CancellationToken.None)).Should().BeNull("wrong audience");
        (await validator.ValidateAsync(Token(issuer: "https://evil.test"), CancellationToken.None)).Should().BeNull("wrong issuer");
        (await validator.ValidateAsync(Token(expires: DateTime.UtcNow.AddMinutes(-5)), CancellationToken.None)).Should().BeNull("expired");
        (await validator.ValidateAsync(Token(withRunId: false), CancellationToken.None)).Should().BeNull("no run id");
        using var other = RSA.Create(2048);
        (await validator.ValidateAsync(Token(signWith: new RsaSecurityKey(other) { KeyId = "k1" }), CancellationToken.None))
            .Should().BeNull("not signed by GitHub's key");
        (await validator.ValidateAsync("not a token", CancellationToken.None)).Should().BeNull();
    }

    [Test]
    public async Task TheOidcValidator_ReadsGitHubsKeysAgain_WhenATokenIsSignedWithANewKey()
    {
        using var oldRsa = RSA.Create(2048);
        using var newRsa = RSA.Create(2048);
        var oldKey = new RsaSecurityKey(oldRsa) { KeyId = "old" };
        var newKey = new RsaSecurityKey(newRsa) { KeyId = "new" };
        var before = new OpenIdConnectConfiguration { Issuer = GitHubActionsOidcValidator.Issuer };
        before.SigningKeys.Add(oldKey);
        var after = new OpenIdConnectConfiguration { Issuer = GitHubActionsOidcValidator.Issuer };
        after.SigningKeys.Add(newKey);
        var keys = new RotatingConfiguration(before, after);
        var validator = new GitHubActionsOidcValidator(_options, NullLogger<GitHubActionsOidcValidator>.Instance, keys);

        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = GitHubActionsOidcValidator.Issuer,
            Audience = _options.Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["repository"] = Repo, ["workflow_ref"] = $"{Repo}/.github/workflows/tamma-agent.yml@refs/heads/main",
                ["event_name"] = "workflow_dispatch", ["ref"] = "refs/heads/main", ["run_id"] = "7",
            },
            SigningCredentials = new SigningCredentials(newKey, SecurityAlgorithms.RsaSha256),
        });

        (await validator.ValidateAsync(token, CancellationToken.None)).Should().NotBeNull("the keys are read again once");
        keys.Refreshes.Should().Be(1);
    }

    // ── fakes ───────────────────────────────────────────────────────────

    private sealed class RotatingConfiguration(OpenIdConnectConfiguration before, OpenIdConnectConfiguration after)
        : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public int Refreshes { get; private set; }

        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel)
            => Task.FromResult(Refreshes == 0 ? before : after);

        public void RequestRefresh() => Refreshes++;
    }

    private sealed class FakeIdentities : IRunnerIdentityValidator
    {
        public RunnerIdentity? Next { get; set; }
        public int Calls { get; private set; }

        public Task<RunnerIdentity?> ValidateAsync(string idToken, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Next);
        }
    }

    internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Captures every event the channel appends.</summary>
    internal sealed class RecordedEvents
    {
        private readonly List<DomainEvent> _all = new();
        private readonly object _gate = new();

        public IReadOnlyList<DomainEvent> All { get { lock (_gate) return _all.ToList(); } }

        public DomainEvent Single(string type) => All.Should().ContainSingle(e => e.Type == type).Subject;

        /// <summary>Runs before each append: it can hold the append or make it fail.</summary>
        public Func<DomainEvent, Task>? Before { get; set; }

        public RunnerChannelEvents Channel()
        {
            var repo = new Mock<IEventRepository>();
            repo.Setup(r => r.AppendAsync(It.IsAny<DomainEvent>()))
                .Returns(async (DomainEvent e) =>
                {
                    if (Before is { } before) await before(e);
                    lock (_gate) _all.Add(e);
                    return e;
                });
            var services = new ServiceCollection().AddSingleton(repo.Object).BuildServiceProvider();
            return new RunnerChannelEvents(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RunnerChannelEvents>.Instance);
        }
    }
}
