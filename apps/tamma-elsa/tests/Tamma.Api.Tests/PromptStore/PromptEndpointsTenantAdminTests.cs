using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Dtos.Prompts;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Tests.PromptStore.Published;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.PromptStore;

/// <summary>
/// Story 27-3 — tenant-admin RBAC + mode-aware dispatch tests for
/// <see cref="PromptEndpoints"/>. Exercises the SaaS-mode override path
/// wired in 27-2 through the public endpoint methods (the same delegates
/// <c>Program.cs</c> wires into the minimal API), plus the
/// <c>prompts:manage</c> permission added in 27-3.
///
/// <para>HTTP-level RBAC enforcement (the <c>PromptManage</c> policy
/// returning 403 for member-role callers) cannot be exercised through
/// <see cref="ApiTestFixture"/> because the dev-mode permissive auth seam
/// short-circuits every named policy. We instead pin the contract by
/// asserting the permission matrix directly (see
/// <see cref="PromptManagePermissionTests"/> below) and pin the dispatch
/// branches by direct method invocation against constructed

/// </summary>
[TestFixture]
public class PromptEndpointsTenantAdminTests
{
    private InMemoryDbFixture _fx = null!;
    private PromptStoreService _store = null!;
    private TenantContext _tenantContext = null!;

    [SetUp]
    public void SetUp()
    {
        _fx = new InMemoryDbFixture();
        _tenantContext = new TenantContext();
        // PromptRepository requires an ambient tenant id; the SaaS-mode
        // ForTenantAsync calls layer their own predicates on top, so the
        // ambient id is just a placeholder for the repository contract.
        _tenantContext.SetTenantId(Guid.NewGuid());

        var repo = new PromptRepository(_fx.Factory, _tenantContext);
        // IMP-2: PromptStoreService now receives PromptEventsService for
        // service-layer audit event emission. Wire a real event repo here so
        // integration-style tests can verify events if needed.
        var eventRepo = new EventRepository(
            _fx.Factory,
            new TenantContext(),
            new PlatformEventRepository(_fx.Cp));
        var events = new PromptEventsService(eventRepo);
        _store = new PromptStoreService(repo, MadeUpPrompts.State(), events);
    }

    [TearDown]
    public async Task TearDown() => await _fx.DisposeAsync();

    private static ClaimsPrincipal PrincipalWithUserId(Guid userId, string? role = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
        if (role is not null) claims.Add(new Claim(ClaimTypes.Role, role));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    /// <summary>
    /// Executes a minimal-API <see cref="IResult"/> against a synthetic
    /// <see cref="HttpContext"/> and asserts the status is 200. Mirrors the
    /// pattern used by <c>RoleCheckEndpointTests</c> so the dispatch-flow
    /// assertions still cover the concrete result type without fragile
    /// generic-result casting (<c>Results.Ok(value)</c> returns a non-generic
    /// <c>OkObjectResult</c> internally that can't be matched by
    /// <c>Ok&lt;T&gt;</c>).
    /// </summary>
    private static async Task AssertOkAsync(IResult result)
        => (await RunAsync(result)).Status.Should().Be(StatusCodes.Status200OK);

    private static async Task<(int Status, string Body)> RunAsync(IResult result)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .BuildServiceProvider();
        var ctx = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() },
        };
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        return (ctx.Response.StatusCode, System.Text.RegularExpressions.Regex.Unescape(
            await new StreamReader(ctx.Response.Body).ReadToEndAsync()));
    }

    // ------------------------------------------------------------------
    // SaaS mode — dispatch lands on the *ForTenantAsync surface.
    // ------------------------------------------------------------------

    [Test]
    public async Task UpsertPrompt_SaaSMode_PersistsAsTenantOverride_NotUserOverride()
    {
        var tenantId = Guid.NewGuid();
        var adminUserId = Guid.NewGuid();
        var tc = _tenantContext;
        tc.SetTenantId(tenantId);
        var principal = PrincipalWithUserId(adminUserId, "admin");

        var req = new UpsertPromptRequest(
            Template: "TENANT-FROM-ADMIN",
            SystemPrompt: null,
            Variables: null,
            EnableTools: null,
            MaxTokens: null);

        var result = await PromptEndpoints.UpsertPrompt(
            "developer", "plan-implementation", req, _store, principal, tc, published: MadeUpPrompts.State());

        result.Should().NotBeNull();

        // The row must be tenant-scoped (UserId is null, TenantId is set) — the
        // SaaS surface ignores per-user keys to enforce CLAUDE.md's "no per-user
        // override layer in SaaS" rule.
        var rows = await _store.ListTenantOverridesAsync(tenantId);
        rows.Should().HaveCount(1);
        rows[0].TenantId.Should().Be(tenantId);
        rows[0].UserId.Should().BeNull();
        rows[0].Template.Should().Be("TENANT-FROM-ADMIN");

        // The same admin user should NOT have a user-scoped row written.
        var userRows = await _store.ListUserOverridesAsync(adminUserId);
        userRows.Should().BeEmpty();
    }

    [TestCase("implementer", "developer")]
    [TestCase("Developer", "developer")]
    [TestCase("documenter", "tech_writer")]
    [TestCase("made-up-role", null)]
    public async Task Overrides_UnderANameThatIsNotTheRolesOwn_AreRejected(string role, string? canonical)
    {
        var tenantId = Guid.NewGuid();
        _tenantContext.SetTenantId(tenantId);
        var principal = PrincipalWithUserId(Guid.NewGuid(), "admin");
        var req = new UpsertPromptRequest("Made-up text.", null, null, null, null);
        var action = canonical == "tech_writer" ? "write-runbook" : "plan-implementation";
        // A row from before this rule must not be reachable by delete under its old name either.
        await _store.UpsertRoleSystemForTenantAsync(tenantId, null, role, new UpsertPromptInput("Made-up text."));

        IResult[] results =
        [
            await PromptEndpoints.UpsertPrompt(role, action, req, _store, principal, _tenantContext, MadeUpPrompts.State()),
            await PromptEndpoints.DeletePrompt(role, action, _store, principal, _tenantContext, MadeUpPrompts.State()),
            await PromptEndpoints.UpsertSystemPrompt(role, req, _store, principal, _tenantContext),
            await PromptEndpoints.DeleteSystemPrompt(role, _store, principal, _tenantContext),
        ];

        foreach (var result in results)
        {
            var (status, body) = await RunAsync(result);
            status.Should().Be(StatusCodes.Status400BadRequest);
            body.Should().Contain("INVALID_ROLE");
            if (canonical is not null) body.Should().Contain($"'{canonical}'");
        }
        (await _store.ListTenantOverridesAsync(tenantId)).Should().ContainSingle();
    }

    [Test]
    public async Task SystemPromptOverride_UnderTheRolesOwnName_IsUsedForTheOldNameToo()
    {
        var tenantId = Guid.NewGuid();
        _tenantContext.SetTenantId(tenantId);
        await AssertOkAsync(await PromptEndpoints.UpsertSystemPrompt("developer",
            new UpsertPromptRequest("Made-up tenant text.", null, null, null, null),
            _store, PrincipalWithUserId(Guid.NewGuid(), "admin"), _tenantContext));

        (await _store.RequireRoleSystemAsync(tenantId, "implementer")).Should().Be("Made-up tenant text.");
    }

    [Test]
    public async Task GetPrompt_SaaSMode_ResolvesThroughTenantPath()
    {
        var tenantId = Guid.NewGuid();
        var tc = _tenantContext;
        tc.SetTenantId(tenantId);

        // Admin sets the tenant prompt
        await _store.UpsertRoleActionForTenantAsync(
            tenantId, actingUserId: Guid.NewGuid(),
            "developer", "plan-implementation",
            new UpsertPromptInput(Template: "TENANT-CANONICAL"));

        // Member-role reader (different user) — sees the tenant override,
        // not a user-scoped row. Drive the endpoint to confirm it returns
        // a non-error result, then verify the resolved row through the
        // service surface (the endpoint wraps the same ResolvedPrompt the
        // service produces; checking through the service avoids fragile
        // IResult unwrapping but still covers the dispatch path).
        var memberPrincipal = PrincipalWithUserId(Guid.NewGuid(), "member");
        var result = await PromptEndpoints.GetPrompt(
            "developer", "plan-implementation", _store, memberPrincipal, tc, published: MadeUpPrompts.State());
        result.Should().NotBeNull();
        await AssertOkAsync(result);

        var resolved = await _store.ResolveRoleActionForTenantAsync(
            tenantId, "developer", "plan-implementation");
        resolved!.Template.Should().Be("TENANT-CANONICAL");
        resolved.Source.Should().Be(PromptSource.TenantOverride);
    }

    [Test]
    public async Task DeletePrompt_SaaSMode_RemovesTenantOverride()
    {
        var tenantId = Guid.NewGuid();
        var tc = _tenantContext;
        tc.SetTenantId(tenantId);

        await _store.UpsertRoleActionForTenantAsync(
            tenantId, null, "developer", "plan-implementation",
            new UpsertPromptInput(Template: "TO-BE-DELETED"));

        var admin = PrincipalWithUserId(Guid.NewGuid(), "owner");
        var result = await PromptEndpoints.DeletePrompt(
            "developer", "plan-implementation", _store, admin, tc, published: MadeUpPrompts.State());

        result.Should().NotBeNull();

        // After deletion, resolution falls through to the system role+action
        // default — the tenant-scoped row is gone.
        var resolved = await _store.ResolveRoleActionForTenantAsync(tenantId, "developer", "plan-implementation");
        resolved!.Source.Should().Be(PromptSource.SystemRoleAction);
    }

    // ------------------------------------------------------------------
    // Story 27-18 / I-5 — ineligible (role, action) → 400 at the endpoint
    // boundary (not 404). With TryParsePair wired into PromptEndpoints, an
    // ineligible pair (e.g. developer/deploy — deploy is devops-only) is
    // rejected before the store is even touched. Previously these returned 404
    // via TammaError from PromptStoreService; now they return 400
    // (INELIGIBLE_ROLE_ACTION) from the shared taxonomy boundary guard.
    // A truly unknown token (e.g. not-a-role) returns 400 INVALID_ROLE_ACTION.
    // ------------------------------------------------------------------

    private static async Task<(int Status, string Body)> ExecuteAsync(IResult result)
    {
        var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        var ctx = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() },
        };
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(ctx.Response.Body);
        return (ctx.Response.StatusCode, await reader.ReadToEndAsync());
    }

    [Test]
    public async Task GetPrompt_IneligiblePair_Returns400_NotFound()
    {
        // 'deploy' is a devops-only action — developer/deploy is ineligible.
        // TryParsePair now catches this before the store is called.
        var userId = Guid.NewGuid();
        var tc = new TenantContext();
        var principal = PrincipalWithUserId(userId, "owner");

        var result = await PromptEndpoints.GetPrompt(
            "developer", "deploy", _store, principal, tc, published: MadeUpPrompts.State());

        var (status, body) = await ExecuteAsync(result);
        status.Should().Be(StatusCodes.Status400BadRequest, "ineligible pair → 400 INELIGIBLE_ROLE_ACTION");
        body.Should().Contain("INELIGIBLE_ROLE_ACTION");
    }

    [Test]
    public async Task GetPrompt_UnknownRole_Returns400()
    {
        var tc = new TenantContext();
        var principal = PrincipalWithUserId(Guid.NewGuid(), "owner");

        var result = await PromptEndpoints.GetPrompt(
            "not-a-role", "plan-implementation", _store, principal, tc, published: MadeUpPrompts.State());

        var (status, body) = await ExecuteAsync(result);
        status.Should().Be(StatusCodes.Status400BadRequest);
        body.Should().Contain("INVALID_ROLE_ACTION");
    }

    [TestCase("null", 422)]
    [TestCase("\"\"", 422)]
    [TestCase("7", 200)]
    public async Task RenderPrompt_ANullValue_IsAMissingOne(string value, int expected)
    {
        var tenantId = Guid.NewGuid();
        _tenantContext.SetTenantId(tenantId);
        var files = MadeUpPrompts.Files();
        files["developer/implement-feature"] = SignedPromptStore.File("Made-up {{job}}.", extra: "variables: job\nrequired: job\n");
        var state = MadeUpPrompts.State(files);
        var store = new PromptStoreService(new PromptRepository(_fx.Factory, _tenantContext), state);
        var req = System.Text.Json.JsonSerializer.Deserialize<RenderPromptRequest>(
            "{\"Variables\":{\"job\":" + value + "}}", new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        var (status, body) = await RunAsync(await PromptEndpoints.RenderPrompt("developer", "implement-feature", req, store,
            PrincipalWithUserId(Guid.NewGuid(), "admin"), _tenantContext, state));

        status.Should().Be(expected, body);
        if (expected == 422) body.Should().Contain("MISSING_VARIABLE").And.Contain("job");
    }

    [Test]
    public async Task RenderPrompt_IneligiblePair_Returns400()
    {
        // Same pair through the render surface — TryParsePair fires before rendering.
        var userId = Guid.NewGuid();
        var tc = new TenantContext();
        var principal = PrincipalWithUserId(userId, "owner");
        var req = new RenderPromptRequest(new Dictionary<string, System.Text.Json.JsonElement>());

        var result = await PromptEndpoints.RenderPrompt(
            "developer", "deploy", req, _store, principal, tc, published: MadeUpPrompts.State());

        var (status, body) = await ExecuteAsync(result);
        status.Should().Be(StatusCodes.Status400BadRequest);
        body.Should().Contain("INELIGIBLE_ROLE_ACTION");
    }

    [Test]
    public async Task UpsertPrompt_IneligiblePair_Returns400()
    {
        var userId = Guid.NewGuid();
        var tc = new TenantContext();
        var principal = PrincipalWithUserId(userId, "admin");
        var req = new UpsertPromptRequest(Template: "X", SystemPrompt: null, Variables: null, EnableTools: null, MaxTokens: null);

        var result = await PromptEndpoints.UpsertPrompt(
            "developer", "deploy", req, _store, principal, tc, published: MadeUpPrompts.State());

        var (status, body) = await ExecuteAsync(result);
        status.Should().Be(StatusCodes.Status400BadRequest);
        body.Should().Contain("INELIGIBLE_ROLE_ACTION");
    }

    [Test]
    public async Task DeletePrompt_IneligiblePair_Returns400()
    {
        var userId = Guid.NewGuid();
        var tc = new TenantContext();
        var principal = PrincipalWithUserId(userId, "admin");

        var result = await PromptEndpoints.DeletePrompt(
            "developer", "deploy", _store, principal, tc, published: MadeUpPrompts.State());

        var (status, body) = await ExecuteAsync(result);
        status.Should().Be(StatusCodes.Status400BadRequest);
        body.Should().Contain("INELIGIBLE_ROLE_ACTION");
    }

    [Test]
    public async Task GetPrompt_SaaSMode_IneligiblePair_Returns400()
    {
        // SaaS-mode path — same boundary guard fires before tenant resolution.
        var tenantId = Guid.NewGuid();
        var tc = _tenantContext;
        tc.SetTenantId(tenantId);
        var principal = PrincipalWithUserId(Guid.NewGuid(), "member");

        var result = await PromptEndpoints.GetPrompt(
            "developer", "deploy", _store, principal, tc, published: MadeUpPrompts.State());

        var (status, body) = await ExecuteAsync(result);
        status.Should().Be(StatusCodes.Status400BadRequest);
        body.Should().Contain("INELIGIBLE_ROLE_ACTION");
    }

    // ------------------------------------------------------------------
    // SaaS mode — cross-tenant isolation through the endpoint surface.
    // ------------------------------------------------------------------

    [Test]
    public async Task SaaSMode_TwoTenants_DoNotSeeEachOthersOverrides()
    {
        var acme = Guid.NewGuid();
        var globex = Guid.NewGuid();

        var tcA = new TenantContext();
        tcA.SetTenantId(acme);
        var storeA = new PromptStoreService(new PromptRepository(_fx.Factory, tcA), MadeUpPrompts.State());
        var tcG = new TenantContext();
        tcG.SetTenantId(globex);
        var storeG = new PromptStoreService(new PromptRepository(_fx.Factory, tcG), MadeUpPrompts.State());

        var adminA = PrincipalWithUserId(Guid.NewGuid(), "admin");
        var adminG = PrincipalWithUserId(Guid.NewGuid(), "admin");

        await PromptEndpoints.UpsertPrompt(
            "developer", "plan-implementation",
            new UpsertPromptRequest(Template: "ACME-PROMPT", SystemPrompt: null, Variables: null, EnableTools: null, MaxTokens: null),
            storeA, adminA, tcA, published: MadeUpPrompts.State());

        await PromptEndpoints.UpsertPrompt(
            "developer", "plan-implementation",
            new UpsertPromptRequest(Template: "GLOBEX-PROMPT", SystemPrompt: null, Variables: null, EnableTools: null, MaxTokens: null),
            storeG, adminG, tcG, published: MadeUpPrompts.State());

        // Acme's GET sees Acme's row only
        var acmeMember = PrincipalWithUserId(Guid.NewGuid(), "member");
        var acmeRes = await PromptEndpoints.GetPrompt(
            "developer", "plan-implementation", storeA, acmeMember, tcA, published: MadeUpPrompts.State());
        await AssertOkAsync(acmeRes);

        // Globex's GET sees Globex's row only
        var globexMember = PrincipalWithUserId(Guid.NewGuid(), "member");
        var globexRes = await PromptEndpoints.GetPrompt(
            "developer", "plan-implementation", storeG, globexMember, tcG, published: MadeUpPrompts.State());
        await AssertOkAsync(globexRes);

        // Verify the persisted rows via the service surface — the GET path
        // routes through the same Resolve*ForTenant call.
        var acmeResolved = await storeA.ResolveRoleActionForTenantAsync(acme, "developer", "plan-implementation");
        var globexResolved = await storeG.ResolveRoleActionForTenantAsync(globex, "developer", "plan-implementation");
        acmeResolved!.Template.Should().Be("ACME-PROMPT");
        globexResolved!.Template.Should().Be("GLOBEX-PROMPT");

        // List endpoints stay disjoint too
        var acmeList = await storeA.ListTenantOverridesAsync(acme);
        var globexList = await storeG.ListTenantOverridesAsync(globex);
        acmeList.Should().HaveCount(1);
        globexList.Should().HaveCount(1);
        acmeList[0].Template.Should().Be("ACME-PROMPT");
        globexList[0].Template.Should().Be("GLOBEX-PROMPT");
    }

    // ------------------------------------------------------------------
    // SaaS mode — member-scoped user rows must NOT leak into tenant resolution.
    // (Pins the no-per-user-override-layer rule end-to-end through the endpoint.)
    // ------------------------------------------------------------------

    [Test]
    public async Task SaaSMode_MemberUserScopedRow_DoesNotLeakIntoTenantResolution()
    {
        var tenantId = Guid.NewGuid();
        var memberUserId = Guid.NewGuid();
        var tc = _tenantContext;
        tc.SetTenantId(tenantId);

        // Tenant prompt (the one the team should see)
        await _store.UpsertRoleActionForTenantAsync(
            tenantId, actingUserId: Guid.NewGuid(),
            "developer", "plan-implementation",
            new UpsertPromptInput(Template: "TENANT-OFFICIAL"));

        // A user-scoped row for the same role+action (would only happen if
        // someone bypassed the SaaS-mode endpoint dispatcher; we still want
        // to assert it's invisible to the tenant resolver).
        await _store.UpsertRoleActionAsync(
            memberUserId, tenantId: null, "developer", "plan-implementation",
            new UpsertPromptInput(Template: "MEMBER-PERSONAL-LEAK"));

        var memberPrincipal = PrincipalWithUserId(memberUserId, "member");
        var result = await PromptEndpoints.GetPrompt(
            "developer", "plan-implementation", _store, memberPrincipal, tc, published: MadeUpPrompts.State());
        await AssertOkAsync(result);

        var resolved = await _store.ResolveRoleActionForTenantAsync(
            tenantId, "developer", "plan-implementation");
        resolved!.Template.Should().Be("TENANT-OFFICIAL");
        resolved.Source.Should().Be(PromptSource.TenantOverride);
    }

    [Test]
    public async Task MissingTenant_RejectsWriteWithoutCreatingUserOverride()
    {
        var userId = Guid.NewGuid();
        var tc = new TenantContext(); // NO tenant id set
        var principal = PrincipalWithUserId(userId, "admin");

        var req = new UpsertPromptRequest(
            Template: "FALLBACK-USER",
            SystemPrompt: null, Variables: null, EnableTools: null, MaxTokens: null);

        var result = await PromptEndpoints.UpsertPrompt(
            "developer", "plan-implementation", req, _store, principal, tc, published: MadeUpPrompts.State());
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(404);
        (await _store.ListUserOverridesAsync(userId)).Should().BeEmpty();
    }
}

/// <summary>
/// Story 27-3 — pins the <c>prompts:manage</c> permission contract added to
/// the role matrix in <see cref="Permissions"/>. The CLAUDE.md "Prompt Store
/// Architecture / RBAC" table requires PUT/DELETE override to be reachable
/// by tenant_owner OR tenant_admin (admin+owner in this codebase). The
/// existing <c>settings:manage</c> permission is owner-only and would 403
/// every admin caller; <c>prompts:manage</c> is the dedicated gate.
/// </summary>
[TestFixture]
public class PromptManagePermissionTests
{
    [Test]
    public void Owner_CanManagePrompts()
    {
        Permissions.HasPermission("owner", "prompts:manage").Should().BeTrue();
    }

    [Test]
    public void Admin_CanManagePrompts()
    {
        Permissions.HasPermission("admin", "prompts:manage").Should().BeTrue(
            "CLAUDE.md /api/prompts/* PUT/DELETE must be reachable by tenant_admin");
    }

    [Test]
    public void Member_CannotManagePrompts()
    {
        Permissions.HasPermission("member", "prompts:manage").Should().BeFalse(
            "CLAUDE.md 'Prompt Store / RBAC': member users get 403 on PUT/DELETE in SaaS mode");
    }

    [Test]
    public void GetRolePermissions_Member_ExcludesPromptsManage()
    {
        Permissions.GetRolePermissions("member").Should().NotContain("prompts:manage");
    }

    [Test]
    public void GetRolePermissions_Admin_IncludesPromptsManage()
    {
        Permissions.GetRolePermissions("admin").Should().Contain("prompts:manage");
    }
}
