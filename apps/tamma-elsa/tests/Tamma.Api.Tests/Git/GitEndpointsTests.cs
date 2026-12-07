using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Services.Git;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Data;

namespace Tamma.Api.Tests.Git;

/// <summary>
/// Story 38-1 (AC1/AC6) — HTTP tests for the git-mediation endpoints via
/// <see cref="WebApplicationFactory{TEntryPoint}"/>. Same engine-only plane as
/// <c>/api/v1/llm/call</c>: a missing/invalid bearer ⇒ 401, a non-engine (user)
/// principal ⇒ 403 — both BEFORE the handler. The composition
/// (<see cref="IGitMediationService"/>) is a capturing fake so these tests
/// exercise ONLY the endpoint: auth, the auth-derived tenant scope (the body /
/// route never override it), {owner}/{repo} reconstruction, and the
/// <c>ToHttpResult</c> status mapping (200 / 200 success:false / 403 / 503).
/// </summary>
[TestFixture]
public class GitEndpointsTests
{
    private const string TestBearer = "engine-callback-token";
    private const string UserBearer = "tenant-user-token";
    private const string BranchesRoute = "/api/v1/git/acme/widgets/branches";

    private WebApplicationFactory<Program> _factory = null!;
    private CapturingGitMediationService _git = null!;
    private Guid? _serviceTenantId;

    [SetUp]
    public void SetUp()
    {
        _git = new CapturingGitMediationService();
        _serviceTenantId = Guid.NewGuid();

        _factory = ApiTestFixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.DisableAlertHostedServices();
            builder.ConfigureTestServices(services =>
            {
                // These endpoint contracts use a synthetic tenant with no policy database.
                services.AddSingleton<Tamma.Core.Documents.Policy.IAcceptanceRulesResolver>(new TestAcceptanceRules(100));
                services.RemoveAll<IGitMediationService>();
                services.AddSingleton<IGitMediationService>(_git);

                services.AddScoped(_ => new ServiceAuthPrincipal(
                    Guid.NewGuid(), "tamma-engine", Array.Empty<string>(), _serviceTenantId));

                services.AddAuthentication(TestEngineAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, TestEngineAuthHandler>(
                        TestEngineAuthHandler.SchemeName, _ => { });

                services.AddHttpContextAccessor();
                services.AddSingleton<IAuthorizationHandler, ServicePrincipalHandler>();

                services.AddAuthorization(options =>
                {
                    options.DefaultPolicy = new AuthorizationPolicyBuilder()
                        .AddAuthenticationSchemes(TestEngineAuthHandler.SchemeName)
                        .RequireAuthenticatedUser()
                        .Build();
                    options.AddPolicy("EngineServiceOnly", p =>
                    {
                        p.AddAuthenticationSchemes(TestEngineAuthHandler.SchemeName);
                        p.RequireAuthenticatedUser();
                        p.AddRequirements(new ServicePrincipalRequirement());
                    });
                });
            });
        });
    }

    [TearDown]
    public void TearDown() => _factory?.Dispose();

    private async Task<HttpClient> AuthedClientAsync()
    {
        if (_serviceTenantId is Guid tenantId)
            await TenantTestSession.EnsureTenantAsync(_factory.Services, tenantId);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestBearer);
        return client;
    }

    private static object BranchBody() => new
    {
        branchName = "adl/7-thing",
        baseRef = "main",
        conflictStrategy = "suffix",
        issueNumber = 7,
        correlationId = "wf-1",
    };

    // -----------------------------------------------------------------------
    // AC1 — auth
    // -----------------------------------------------------------------------

    [Test]
    public async Task Post_NoBearer_Returns401_HandlerNotReached()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        var resp = await client.PostAsJsonAsync(BranchesRoute, BranchBody());
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _git.LastRepo.Should().BeNull("the handler must not run when the bearer is missing");
    }

    [Test]
    public async Task Post_InvalidBearer_Returns401_HandlerNotReached()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "nope");
        var resp = await client.PostAsJsonAsync(BranchesRoute, BranchBody());
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _git.LastRepo.Should().BeNull();
    }

    [Test]
    public async Task Post_NonEnginePrincipal_Returns403_HandlerNotReached()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", UserBearer);
        var resp = await client.PostAsJsonAsync(BranchesRoute, BranchBody());
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _git.LastRepo.Should().BeNull();
    }

    [Test]
    public async Task Post_ValidBearer_ReconstructsRepo_And_DerivesTenantFromContext()
    {
        var tenant = Guid.NewGuid();
        _serviceTenantId = tenant;
        _git.NextBranch = new GitMediationResult { Success = true, Outcome = "Created", BranchRef = "adl/7-thing", CredentialSource = "byok" };

        using var client = await AuthedClientAsync();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenant.ToString());

        var resp = await client.PostAsJsonAsync(BranchesRoute, BranchBody());

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        _git.LastRepo.Should().Be("acme/widgets", "{owner}/{repo} is reconstructed from the two route segments");
        _git.LastTenantId.Should().Be(tenant, "the acting tenant comes from ITenantContext (X-Tenant-Id), not the body");
    }

    // -----------------------------------------------------------------------
    // AC6 — status mapping
    // -----------------------------------------------------------------------

    [Test]
    public async Task Post_Success_Returns200()
    {
        _git.NextBranch = new GitMediationResult { Success = true, Outcome = "Created", BranchRef = "adl/7-thing", CredentialSource = "platform" };
        using var client = await AuthedClientAsync();
        var resp = await client.PostAsJsonAsync(BranchesRoute, BranchBody());

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("success").GetBoolean().Should().BeTrue();
        body.GetProperty("branchRef").GetString().Should().Be("adl/7-thing");
        body.GetProperty("credentialSource").GetString().Should().Be("platform");
    }

    [Test]
    public async Task Post_ExpectedPlatformFailure_Returns200SuccessFalse_WithPreservedStatus()
    {
        _git.NextBranch = new GitMediationResult
        {
            Success = false, Outcome = "Error",
            FailureCode = GitFailureCodes.GitConflict, FailureReason = "branch exists", PlatformStatusCode = 422,
            CredentialSource = "byok",
        };
        using var client = await AuthedClientAsync();
        var resp = await client.PostAsJsonAsync(BranchesRoute, BranchBody());

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "an expected platform failure rides inside 200 success:false");
        ((int)resp.StatusCode).Should().BeLessThan(500, "a raw 5xx must NEVER leak");
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("success").GetBoolean().Should().BeFalse();
        body.GetProperty("failureCode").GetString().Should().Be(GitFailureCodes.GitConflict);
        body.GetProperty("platformStatusCode").GetInt32().Should().Be(422);
    }

    [Test]
    public async Task Post_RepoNotAuthorized_Returns403()
    {
        _git.NextBranch = new GitMediationResult { Success = false, Outcome = "Error", FailureCode = GitFailureCodes.RepoNotAuthorized };
        using var client = await AuthedClientAsync();
        var resp = await client.PostAsJsonAsync(BranchesRoute, BranchBody());

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("failureCode").GetString().Should().Be(GitFailureCodes.RepoNotAuthorized);
    }

    [Test]
    public async Task Post_TokenUnavailable_Returns503()
    {
        _git.NextBranch = new GitMediationResult { Success = false, Outcome = "Error", FailureCode = GitFailureCodes.TokenUnavailable };
        using var client = await AuthedClientAsync();
        var resp = await client.PostAsJsonAsync(BranchesRoute, BranchBody());

        resp.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Test]
    public async Task Post_Release_ValidBearer_ReconstructsRepo_And_Returns200()
    {
        var tenant = Guid.NewGuid();
        _serviceTenantId = tenant;
        _git.NextRelease = new GitMediationResult
        {
            Success = true, Outcome = "Created", ReleaseTag = "deploy-abc1234",
            ReleaseUrl = "https://gh/releases/1", ReleaseId = 1, CredentialSource = "byok",
        };

        using var client = await AuthedClientAsync();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenant.ToString());

        var resp = await client.PostAsJsonAsync("/api/v1/git/acme/widgets/releases", new
        {
            tagName = "deploy-abc1234",
            targetRef = "abc1234def",
            name = "Release deploy-abc1234",
            body = "notes",
            issueNumber = 7,
            correlationId = "wf-3",
        });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        _git.LastRepo.Should().Be("acme/widgets");
        _git.LastTenantId.Should().Be(tenant, "the acting tenant comes from ITenantContext (X-Tenant-Id), not the body");
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("success").GetBoolean().Should().BeTrue();
        body.GetProperty("releaseUrl").GetString().Should().Be("https://gh/releases/1");
    }

    [Test]
    public async Task Get_Comments_Success_Returns200()
    {
        _git.NextComments = new GitMediationResult
        {
            Success = true, Outcome = "Done",
            Comments = new List<PrCommentDto> { new() { Id = 1, Body = "nit", Author = "a" } },
        };
        using var client = await AuthedClientAsync();
        var resp = await client.GetAsync("/api/v1/git/acme/widgets/pull-requests/9/comments?correlationId=wf-2");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        _git.LastRepo.Should().Be("acme/widgets");
    }

    // -----------------------------------------------------------------------
    // Test doubles
    // -----------------------------------------------------------------------

    private sealed class CapturingGitMediationService : IGitMediationService
    {
        public Guid? LastTenantId { get; private set; }
        public string? LastRepo { get; private set; }
        public GitMediationResult? NextBranch { get; set; }
        public GitMediationResult? NextComments { get; set; }

        public Task<GitMediationResult> ListReviewThreadsAsync(Guid? tenantId, string repo, int prNumber, string correlationId, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Done" });
        }

        public Task<GitMediationResult> ReplyToReviewThreadAsync(Guid? tenantId, string repo, int prNumber, ReviewThreadReplyRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Replied", ThreadResolved = body.Resolve });
        }

        public Task<GitMediationResult> CreateBranchAsync(Guid? tenantId, string repo, CreateBranchRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(NextBranch ?? new GitMediationResult { Success = true, Outcome = "Created", BranchRef = body.BranchName });
        }

        public Task<GitMediationResult> CreatePullRequestAsync(Guid? tenantId, string repo, CreatePrRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Created", PrNumber = 1 });
        }

        public Task<GitMediationResult> MergePullRequestAsync(Guid? tenantId, string repo, int prNumber, MergePrRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Merged", Merged = true });
        }

        public Task<GitMediationResult> UpdateIssueAsync(Guid? tenantId, string repo, int issueNumber, UpdateIssueRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Updated", IssueStatus = "updated" });
        }

        public Task<GitMediationResult> GetPullRequestCommentsAsync(Guid? tenantId, string repo, int prNumber, string correlationId, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(NextComments ?? new GitMediationResult { Success = true, Outcome = "Done", Comments = new List<PrCommentDto>() });
        }

        public Task<GitMediationResult> ListClarificationAnswersAsync(Guid? tenantId, string repo, int issueNumber, string correlationId, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Done", Comments = new List<PrCommentDto>() });
        }

        public Task<AnswererCheck> CheckAnswererAsync(Guid? tenantId, string repo, string commenterLogin, string? authorAssociation, bool authoredIssue, CancellationToken ct = default)
            => Task.FromResult(AnswererCheck.NotAllowed);

        // Story 43-12 — the PR-details read used by the merge-target key selector.
        public Task<GitMediationResult> GetPullRequestAsync(Guid? tenantId, string repo, int prNumber, string correlationId, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Done", TargetBranch = "main" });
        }

        public Task<GitMediationResult> GetCommitsAsync(Guid? tenantId, string repo, string branch, DateTime? since, string correlationId, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Done", Commits = new List<GitCommitDto>() });
        }

        public Task<GitMediationResult> GetFileChangesAsync(Guid? tenantId, string repo, string branch, string correlationId, CancellationToken ct = default, string? baseBranch = null)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Done", FileChanges = new List<GitFileChangeDto>() });
        }

        public string? LastBaseBranch { get; private set; }

        public Task<GitMediationResult> GetReleaseChangesAsync(Guid? tenantId, string repo, string baseBranch, string correlationId, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo; LastBaseBranch = baseBranch;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Done", LastReleaseTag = "v1.0.0" });
        }

        public Task<GitMediationResult> ScanBranchesForCleanupAsync(Guid? tenantId, string repo, string correlationId, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Done", CleanupBranches = [] });
        }

        public Task<GitMediationResult> DeleteBranchAsync(Guid? tenantId, string repo, string branchName, string correlationId, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Deleted", BranchDeleted = true });
        }

        public GitMediationResult? NextRelease { get; set; }

        public Task<GitMediationResult> CreateReleaseAsync(Guid? tenantId, string repo, CreateReleaseRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(NextRelease ?? new GitMediationResult
            {
                Success = true, Outcome = "Created", ReleaseTag = body.TagName, ReleaseUrl = "https://gh/releases/1", ReleaseId = 1,
            });
        }

        // Story 31-13 — the 7 PR-lifecycle verbs.
        public Task<GitMediationResult> ClosePullRequestAsync(Guid? tenantId, string repo, int prNumber, ClosePrRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Closed", PrNumber = prNumber, PrState = "closed" });
        }

        public Task<GitMediationResult> ReopenPullRequestAsync(Guid? tenantId, string repo, int prNumber, ReopenPrRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Reopened", PrNumber = prNumber, PrState = "open" });
        }

        public Task<GitMediationResult> CommentOnPullRequestAsync(Guid? tenantId, string repo, int prNumber, PrCommentRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Commented", PrNumber = prNumber });
        }

        public Task<GitMediationResult> ReviewCommentOnPullRequestAsync(Guid? tenantId, string repo, int prNumber, PrReviewCommentRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "Commented", PrNumber = prNumber, CommentId = 1 });
        }

        public Task<GitMediationResult> RequestPullRequestReviewersAsync(Guid? tenantId, string repo, int prNumber, PrReviewersRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "ReviewersRequested", PrNumber = prNumber });
        }

        public Task<GitMediationResult> UpdatePullRequestLabelsAsync(Guid? tenantId, string repo, int prNumber, PrLabelsRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "LabelsUpdated", PrNumber = prNumber });
        }

        public Task<GitMediationResult> SetPullRequestDraftAsync(Guid? tenantId, string repo, int prNumber, PrDraftRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "DraftSet", PrNumber = prNumber, IsDraft = body.Draft });
        }

        public Task<GitMediationResult> SyncPullRequestBranchAsync(Guid? tenantId, string repo, int prNumber, SyncBranchRequest body, CancellationToken ct = default)
        {
            LastTenantId = tenantId; LastRepo = repo;
            return Task.FromResult(new GitMediationResult { Success = true, Outcome = "UpToDate", PrNumber = prNumber });
        }

        public Task<IReadOnlyList<Tamma.Platforms.Abstractions.Models.PullRequest>?> ListConflictingTammaPullRequestsAsync(Guid? tenantId, string repo, string baseBranch, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Tamma.Platforms.Abstractions.Models.PullRequest>?>(Array.Empty<Tamma.Platforms.Abstractions.Models.PullRequest>());
    }

    private sealed class TestEngineAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "TestEngine";

        public TestEngineAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            Microsoft.Extensions.Logging.ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var header))
                return Task.FromResult(AuthenticateResult.NoResult());

            var value = header.ToString();
            if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(AuthenticateResult.NoResult());

            var token = value["Bearer ".Length..].Trim();

            if (string.Equals(token, TestBearer, StringComparison.Ordinal))
            {
                Context.SetAuthPrincipal(Context.RequestServices.GetRequiredService<ServiceAuthPrincipal>());
                var identity = new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, "tamma-engine"), new Claim("scope", "service") },
                    SchemeName);
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
            }

            if (string.Equals(token, UserBearer, StringComparison.Ordinal))
            {
                var identity = new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim("role", "owner") },
                    SchemeName);
                return Task.FromResult(AuthenticateResult.Success(
                    new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
            }

            return Task.FromResult(AuthenticateResult.Fail("Invalid token"));
        }
    }
}
