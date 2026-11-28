using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Data.Entities;

namespace Tamma.Api.Tests.Auth;

/// <summary>
/// Story 28-R2 / Finding C1 — privilege-escalation regression test.
///
/// <para>Pins the contract that the new <c>PlatformOwnerAccess</c> policy
/// admits ONLY users whose JWT carries <c>platformRole=platform_admin</c>
/// (sourced from <c>users.platform_role</c>) and rejects users whose JWT
/// only carries <c>role=owner</c> (per-tenant role). Before C1, the
/// <c>OwnerAccess</c> policy that gated every <c>/api/admin/*</c> route
/// admitted any user with role-owner of any tenant — and every signed-up
/// user is auto-owner of their personal tenant, so every user passed.</para>
///
/// <para>The fixture below stands up an isolated <see cref="WebApplicationFactory{T}"/>
/// with a real (non-permissive) JWT auth pipeline so the policy
/// machinery actually runs. The stock <see cref="ApiTestFixture"/> uses
/// the permissive-dev branch where every policy is replaced with
/// <c>AllowAnonymous</c> — which is fine for handler-direct tests but
/// useless for verifying that the gate keeps non-admins out.</para>
/// </summary>
[TestFixture]
public class PlatformOwnerAccessPolicyTests
{
    private const string JwtSecret = "platform-owner-test-secret-32-chars-min-x";
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes(JwtSecret));

    private WebApplicationFactory<Program> _factory = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        // Standalone factory — does NOT share ApiTestFixture.Factory because
        // we need the real (non-permissive) JWT auth branch. Setting the env
        // vars BEFORE the factory boots is what flips Program.cs onto the
        // production auth pipeline (see the if/else in Program.cs ~line 700).
        Environment.SetEnvironmentVariable("Jwt__Secret", JwtSecret);
        Environment.SetEnvironmentVariable("Jwt__Issuer", "tamma");
        Environment.SetEnvironmentVariable("Jwt__Audience", "tamma-api");
        Environment.SetEnvironmentVariable("Cranl__ApiKey", null);
        // Reuse the shared Postgres container — the policy gate runs entirely
        // in-process so the DB doesn't matter, but Program.cs still wants a
        // valid connection string at composition time.
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__DefaultConnection",
            ApiTestFixture.Postgres.GetConnectionString());
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__TammaDb",
            ApiTestFixture.Postgres.GetConnectionString());
        // This factory boots in Production (below), so it supplies
        // ConnectionStrings:ControlPlane like a real Production deployment.
        // (The Story 28-3 RequireTenantIsolation startup guard was removed in
        // unified-tenancy Phase 3 — the LRU resolver registers
        // unconditionally now.) Reset in OneTimeTearDown so the shared static
        // env doesn't leak a CP string into sibling tests.
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__ControlPlane",
            ApiTestFixture.Postgres.GetConnectionString());
        // Production also hard-requires Cranl:EncryptionKey since the
        // unified-tenancy Phase 2 startup seeder (TenantDatabasesSeeder)
        // eagerly resolves ITenantConnectionStringProtector to encrypt the
        // central pool row's admin connection string. Any base64 32-byte
        // value works — the policy gate under test never decrypts it.
        // Cranl__ApiKey stays unset so the Null provisioner seam still wins.
        Environment.SetEnvironmentVariable(
            "Cranl__EncryptionKey",
            SaasTestFactory.TestEncryptionKey);

        _factory = new SaasTestFactory()
            .WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Production");
                b.DisableAlertHostedServices();
            });
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _factory?.Dispose();
        // Reset env so the shared ApiTestFixture (permissive-dev) keeps
        // working for sibling test classes.
        Environment.SetEnvironmentVariable("Jwt__Secret", null);
        Environment.SetEnvironmentVariable("Jwt__Issuer", null);
        Environment.SetEnvironmentVariable("Jwt__Audience", null);
        Environment.SetEnvironmentVariable("ConnectionStrings__ControlPlane", null);
        Environment.SetEnvironmentVariable("Cranl__EncryptionKey", null);
    }

    /// <summary>
    /// Mints a JWT with the requested <c>role</c> + <c>platformRole</c>
    /// pair. The factory we boot above wires the production auth pipeline
    /// against this same secret, so the token round-trips cleanly into
    /// <see cref="ClaimsPrincipal"/> and through the policy gate.
    /// </summary>
    private static string MintToken(
        string role = "member",
        string platformRole = "user",
        Guid? userId = null)
    {
        var jwt = new JwtSecurityToken(
            issuer: "tamma",
            audience: "tamma-api",
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub,
                    (userId ?? Guid.NewGuid()).ToString()),
                new Claim("tenantId", string.Empty),
                new Claim("role", role),
                new Claim("platformRole", platformRole),
                new Claim(JwtRegisteredClaimNames.Email, "actor@example.com"),
                new Claim("name", "Actor"),
                new Claim("authMethod", "email"),
                new Claim("tenants", "[]"),
            },
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: new SigningCredentials(
                SigningKey, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private async Task<HttpResponseMessage> GetWithRoleAsync(
        string path, string role, string platformRole)
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer",
                MintToken(role: role, platformRole: platformRole));
        return await client.GetAsync(path);
    }

    // ── The platform-admin-gated routes we're pinning ──
    //
    // Curated to routes whose handlers don't depend on optional
    // services that may be missing in the bare-bones test composition root
    // (e.g. SecretQueryService, the LRU resolver). The point of this suite
    // is the *gate*, not the handler — a 403 vs. a 200/404/503/500 cleanly
    // differentiates "policy rejected" from "policy admitted; downstream
    // ran". The narrower list keeps the suite passing on a Production-mode
    // factory boot without forcing every optional service to be registered.
    private static readonly string[] PlatformAdminRoutes = new[]
    {
        "/api/admin/diagnostics/platform-queues",
        "/api/admin/kek/rotate/status",
        "/api/admin/api-keys",
        "/api/admin/service-keys",
        "/api/admin/analytics/summary",
        "/api/admin/tenants",
        // Story 34-1 follow-up — the plan price-book is platform-global
        // (incl. BYOK-vs-platform pricing). It MUST gate on
        // PlatformOwnerAccess, not OwnerAccess (Finding C1): a tenant-owner
        // who is not a platform admin must NOT be able to read it.
        "/api/admin/plans",
        // Story 34-11 — the provider COST price-book is platform-global in both
        // modes (no per-tenant override layer). Same Finding-C1 gate: a
        // tenant-owner who is not a platform admin must NOT read or edit it.
        "/api/admin/providers",
        // Story 34-5 — MARGIN policies are platform-global (no per-tenant margin
        // rows). Same Finding-C1 gate: a tenant-owner who is not a platform admin
        // must NOT view or version them (AC14).
        "/api/admin/pricing/margins",
        // Story 34-2 — the plan-catalog admin write surface is platform-global
        // (no per-tenant override layer). Same Finding-C1 gate: a tenant-owner
        // who is not a platform admin must NOT list/create/version/deprecate
        // plans or mint custom plans (AC10).
        "/api/admin/pricing/plans",
        // Story 34-9 — the pricing DASHBOARD overview reveals platform-internal
        // economics (list prices + margin knobs). Same Finding-C1 gate: a
        // tenant-owner who is not a platform admin must NOT read it (the
        // tenant-facing /api/pricing/* surface only ever exposes the sell price).
        "/api/admin/pricing/overview",
        // Story 23-8 — the Infrastructure Monitor exposes SYSTEM/PLATFORM-level
        // process internals (CPU / memory / disk / uptime / dependency status).
        // These are not tenant-scoped, so a tenant-owner who is not a platform
        // admin must NOT read them (Finding C1).
        "/api/admin/monitoring/infrastructure",
    };

    [Test]
    public async Task TenantOwner_WithoutPlatformAdminClaim_IsRejected_OnEveryAdminRoute()
    {
        // Pin C1 directly: a regular tenant-owner user must NOT pass the
        // /api/admin/* gates. Every route in PlatformAdminRoutes returns
        // 403 (Forbidden) when the JWT carries role=owner but
        // platformRole=user.
        foreach (var path in PlatformAdminRoutes)
        {
            var response = await GetWithRoleAsync(path, role: "owner", platformRole: "user");
            response.StatusCode.Should().Be(
                HttpStatusCode.Forbidden,
                $"route {path} must reject role=owner / platformRole=user (Story 28-R2 C1)");
        }
    }

    [Test]
    public async Task PlatformAdmin_PassesPolicyGate_OnEveryAdminRoute()
    {
        // The mirror — a JWT with platformRole=platform_admin must NOT get
        // a 403. Acceptable codes: anything other than 401 (auth failed)
        // and 403 (policy rejected). 200/404/503/500 are all "policy
        // passed; downstream did its thing".
        foreach (var path in PlatformAdminRoutes)
        {
            var response = await GetWithRoleAsync(
                path, role: "member", platformRole: "platform_admin");
            response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
                $"route {path} must accept platformRole=platform_admin");
            response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized,
                $"route {path} must accept the JWT (signed with the test secret)");
        }
    }

    [Test]
    public async Task RegularMember_IsRejected()
    {
        var response = await GetWithRoleAsync(
            "/api/admin/tenants", role: "member", platformRole: "user");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task NoToken_Returns401_OnAdminRoute()
    {
        // Sanity check: missing auth header still 401s on the admin gate.
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/admin/tenants");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ── Story 28-R2 / PF-S1 — UpdateUserRole + DeleteUser regression ──
    //
    // The post-fix review found that PUT /api/admin/users/{id}/role and
    // DELETE /api/admin/users/{id} were still gated by the legacy
    // OwnerAccess policy (round-1 swept ~30 routes but missed these two).
    // Both mutate the global `users` table — they MUST require
    // PlatformOwnerAccess.

    [Test]
    public async Task UpdateUserRole_WithoutPlatformAdmin_Returns403_PF_S1()
    {
        // PF-S1 regression — a regular tenant-owner who is NOT a platform
        // admin must not be able to mutate another platform user's role.
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer",
                MintToken(role: "owner", platformRole: "user"));

        var targetId = Guid.NewGuid();
        var content = new StringContent(
            "{\"role\":\"member\"}",
            System.Text.Encoding.UTF8,
            "application/json");
        var response = await client.PutAsync($"/api/admin/users/{targetId}/role", content);

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "PF-S1: tenant-owner-only must NOT pass the platform-admin gate on /api/admin/users/{id}/role");
    }

    [Test]
    public async Task DeleteUser_WithoutPlatformAdmin_Returns403_PF_S1()
    {
        // PF-S1 regression — a regular tenant-owner must not be able to
        // delete an arbitrary platform user. The route now requires
        // PlatformOwnerAccess.
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer",
                MintToken(role: "owner", platformRole: "user"));

        var targetId = Guid.NewGuid();
        var response = await client.DeleteAsync($"/api/admin/users/{targetId}");

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "PF-S1: tenant-owner-only must NOT pass the platform-admin gate on /api/admin/users/{id}");
    }

    [Test]
    public async Task UpdateUserRole_WithPlatformAdmin_PassesGate_PF_S1()
    {
        // The mirror — a platform-admin JWT must clear the policy gate.
        // The handler may still 400/404 (e.g. user doesn't exist in the
        // bare-bones test composition root) but it MUST NOT 403.
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer",
                MintToken(role: "owner", platformRole: "platform_admin"));

        var targetId = Guid.NewGuid();
        var content = new StringContent(
            "{\"role\":\"member\"}",
            System.Text.Encoding.UTF8,
            "application/json");
        var response = await client.PutAsync($"/api/admin/users/{targetId}/role", content);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "PF-S1: platform_admin must clear the gate (handler may still 400/404)");
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized,
            "PF-S1: platform_admin token is signed with the test secret");
    }

    [Test]
    public async Task DeleteUser_WithPlatformAdmin_PassesGate_PF_S1()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer",
                MintToken(role: "owner", platformRole: "platform_admin"));

        var targetId = Guid.NewGuid();
        var response = await client.DeleteAsync($"/api/admin/users/{targetId}");

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "PF-S1: platform_admin must clear the gate on DELETE /api/admin/users/{id}");
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }

    // ── Story 28-R2 / PF-S3 — Impersonation token cannot escalate ──

    /// <summary>
    /// Mints a JWT shaped like an impersonation session token: the
    /// operator's `sub`/`email` are preserved, but `platformRole` is
    /// scope-reduced to "user" (the JwtService.GenerateAccessToken
    /// mints this when impId is set). The `imp_id` claim is included
    /// so the test reflects the real shape minted by
    /// AdminImpersonationService.BeginImpersonationAsync.
    /// </summary>
    private static string MintImpersonationToken(Guid impId)
    {
        var jwt = new JwtSecurityToken(
            issuer: "tamma",
            audience: "tamma-api",
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, Guid.NewGuid().ToString()),
                new Claim("tenantId", string.Empty),
                new Claim("role", "owner"),
                // PF-S3: scope-reduced. NOT "platform_admin".
                new Claim("platformRole", "user"),
                new Claim(JwtRegisteredClaimNames.Email, "actor@example.com"),
                new Claim("name", "Actor"),
                new Claim("authMethod", "email"),
                new Claim("tenants", "[]"),
                new Claim("imp_id", impId.ToString("D")),
                new Claim("actor_user_id", Guid.NewGuid().ToString()),
                new Claim("actor_email", "actor@example.com"),
            },
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: new SigningCredentials(
                SigningKey, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    [Test]
    public async Task ImpersonationJwt_BlockedFromCrossTenantAdminRoute_PF_S3()
    {
        // PF-S3 regression — the entire premise of impersonation scope
        // reduction is that an impersonation JWT cannot reach
        // PlatformOwnerAccess routes. Even though the operator behind
        // this token IS a platform admin (the AdminImpersonationService
        // verified that before minting), the token itself carries
        // platformRole=user. Every PlatformOwnerAccess-gated route
        // must 403 on this token.
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer",
                MintImpersonationToken(Guid.NewGuid()));

        // We intentionally do NOT exercise routes whose pipeline runs
        // ImpersonationContextMiddleware (which would 401 because the
        // imp_id doesn't reference a real DB row in the test factory).
        // The point of this test is the policy gate; pick the routes
        // that don't depend on the impersonation table existing.
        foreach (var path in PlatformAdminRoutes)
        {
            var response = await client.GetAsync(path);
            // 403 == policy gate rejected (PF-S3 in action).
            // 401 == ImpersonationContextMiddleware rejected the
            //        unverified imp_id — also acceptable (different
            //        gate, same defence-in-depth outcome).
            response.StatusCode.Should().BeOneOf(
                new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized },
                $"PF-S3: impersonation JWT must NOT reach {path} as a platform admin");
        }
    }
}
