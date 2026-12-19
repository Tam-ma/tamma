using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Core.Status;

namespace Tamma.Api.Tests.Status;

/// <summary>
/// D15-26 — the link contract. Every link kind <see cref="StatusLinkBuilder"/> can emit must
/// (1) match a REAL route of the user dashboard (<c>packages/dashboard-user/src/App.tsx</c>),
/// (2) not sit behind <c>TenantAdminGuard</c>, so a plain member can open it, and
/// (3) be backed by API routes that exist on the host and admit a plain <c>member</c> (policy
///     <c>MemberAccess</c>, or a permission policy whose matrix row includes <c>member</c>), and that
///     the dashboard code really calls.
/// The first review of the job linked to <c>/api/v1/orgs/{tenant}/audit</c> (admin-only: members got
/// 403, admins got 400) and to JSON API routes (a browser gets 401); this pins every kind against
/// the real route tables so that cannot recur.
///
/// <para>REQUIRES DOCKER (the shared assembly fixture's Postgres container, for the host).</para>
/// </summary>
[TestFixture]
[Category("Docker")]
public sealed class StatusLinkRoutesTests
{
    private const string JwtSecret = "status-links-test-secret-32-characters";

    private WebApplicationFactory<Program> _factory = null!;
    private string _dashboardRoot = null!;

    /// <summary>The API routes each dashboard page reads, per link kind.</summary>
    private static readonly Dictionary<string, string[]> BackingApiRoutes = new()
    {
        ["/tasks"] = ["/api/tasks"],
        ["/chat"] = ["/api/chat/conversations", "/api/chat/conversations/{conversationId:guid}"],
        ["/events/:sequence"] = ["/api/engine/events/query"],
    };

    /// <summary>Dashboard source file that must call each backing API route.</summary>
    private static readonly Dictionary<string, string> CallerFile = new()
    {
        ["/api/tasks"] = "src/api/tasks.ts",
        ["/api/chat/conversations"] = "src/api/chat.ts",
        ["/api/chat/conversations/{conversationId:guid}"] = "src/api/chat.ts",
        ["/api/engine/events/query"] = "src/api/events.ts",
    };

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        Environment.SetEnvironmentVariable("Jwt__Secret", JwtSecret);
        Environment.SetEnvironmentVariable("Jwt__Issuer", "tamma");
        Environment.SetEnvironmentVariable("Jwt__Audience", "tamma-api");
        Environment.SetEnvironmentVariable("Cranl__ApiKey", null);
        Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", ApiTestFixture.Postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("ConnectionStrings__TammaDb", ApiTestFixture.Postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("Cranl__EncryptionKey", SaasTestFactory.TestEncryptionKey);
        Environment.SetEnvironmentVariable("TAMMA_PRESERVE_DB", "1");

        _factory = new SaasTestFactory().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.DisableAlertHostedServices();
        });

        _dashboardRoot = FindDashboardRoot();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _factory?.Dispose();
        Environment.SetEnvironmentVariable("Jwt__Secret", null);
        Environment.SetEnvironmentVariable("Jwt__Issuer", null);
        Environment.SetEnvironmentVariable("Jwt__Audience", null);
    }

    private static string FindDashboardRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "packages", "dashboard-user");
            if (File.Exists(Path.Combine(candidate, "src", "App.tsx")))
                return candidate;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("packages/dashboard-user/src/App.tsx not found above the test directory.");
    }

    private sealed record DashboardRoute(string Path, bool AdminOnly);

    /// <summary>The <c>&lt;Route path="…"&gt;</c> entries of App.tsx and whether each is wrapped in <c>TenantAdminGuard</c>.</summary>
    private IReadOnlyList<DashboardRoute> DashboardRoutes()
    {
        var source = File.ReadAllText(Path.Combine(_dashboardRoot, "src", "App.tsx"));
        var body = source[source.IndexOf("<Routes>", StringComparison.Ordinal)..];
        var starts = Regex.Matches(body, @"<Route\b").Select(m => m.Index).Append(body.Length).ToList();
        var routes = new List<DashboardRoute>();
        for (var i = 0; i < starts.Count - 1; i++)
        {
            var chunk = body[starts[i]..starts[i + 1]];
            var path = Regex.Match(chunk, "^<Route\\s+path=\"([^\"]+)\"");
            if (!path.Success) continue; // the pathless layout route
            routes.Add(new DashboardRoute(path.Groups[1].Value, chunk.Contains("TenantAdminGuard", StringComparison.Ordinal)));
        }
        return routes;
    }

    private static bool Matches(string pattern, string path)
    {
        var p = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var s = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return p.Length == s.Length && p.Zip(s).All(x => x.First.StartsWith(':') || x.First == x.Second);
    }

    private static string PathOf(string link)
    {
        var rooted = Uri.TryCreate(link, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https" ? abs.AbsolutePath : link;
        var q = rooted.IndexOfAny(['?', '#']);
        return q < 0 ? rooted : rooted[..q];
    }

    [Test]
    public void The_route_parser_sees_the_dashboard_routes_and_the_admin_guards()
    {
        var routes = DashboardRoutes();
        routes.Should().Contain(r => r.Path == "/chat" && !r.AdminOnly);
        routes.Should().Contain(r => r.Path == "/logs" && r.AdminOnly, "the parser must see TenantAdminGuard or this whole fixture proves nothing");
        routes.Should().Contain(r => r.Path == "/settings/platforms" && r.AdminOnly);
    }

    [Test]
    public void Every_link_kind_the_builder_emits_is_a_real_dashboard_route_a_plain_member_can_open()
    {
        var b = new StatusLinkBuilder("https://dash.example");
        var emitted = new[]
        {
            b.Task(Guid.NewGuid()),
            b.Conversation(Guid.NewGuid()),
            b.Event(42),
            new StatusLinkBuilder(null).Event(7),
            new StatusLinkBuilder(null).Task(Guid.NewGuid()),
            new StatusLinkBuilder(null).Conversation(Guid.NewGuid()),
        };
        var routes = DashboardRoutes();

        foreach (var link in emitted)
        {
            var match = routes.Where(r => Matches(r.Path, PathOf(link))).ToList();
            match.Should().NotBeEmpty("{0} must match a route declared in dashboard-user App.tsx", link);
            match.Should().OnlyContain(r => !r.AdminOnly, "{0} must be openable by a plain member, not behind TenantAdminGuard", link);
        }

        // And the builder's declared patterns are exactly those routes.
        foreach (var pattern in StatusLinkBuilder.DashboardRoutePatterns)
            routes.Should().Contain(r => r.Path == pattern && !r.AdminOnly, "declared pattern {0}", pattern);
        BackingApiRoutes.Keys.Should().BeEquivalentTo(StatusLinkBuilder.DashboardRoutePatterns,
            "a new link kind needs its backing API routes listed (and proven member-readable) here");
    }

    [Test]
    public async Task Every_API_route_behind_a_link_kind_exists_admits_a_plain_member_and_is_called_by_the_dashboard()
    {
        using var _ = _factory.CreateClient(); // builds the pipeline: the endpoint table is empty before that
        var services = _factory.Services;
        var sources = services.GetServices<EndpointDataSource>().ToList();
        if (services.GetService<EndpointDataSource>() is { } single && !sources.Contains(single))
            sources.Add(single);
        var endpoints = sources.SelectMany(s => s.Endpoints).Distinct().OfType<RouteEndpoint>().ToList();
        var policies = services.GetRequiredService<IAuthorizationPolicyProvider>();

        foreach (var (linkPattern, apiRoutes) in BackingApiRoutes)
        foreach (var api in apiRoutes)
        {
            var endpoint = endpoints.FirstOrDefault(e =>
                string.Equals(Slash(e.RoutePattern.RawText), api, StringComparison.OrdinalIgnoreCase)
                && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") ?? false));
            endpoint.Should().NotBeNull("link kind {0} reads GET {1}, which must exist on the host", linkPattern, api);

            var authorize = endpoint!.Metadata.GetOrderedMetadata<IAuthorizeData>();
            authorize.Should().NotBeEmpty("{0} must be authorized (tenant-scoped), not anonymous", api);
            foreach (var data in authorize)
            {
                var policy = await policies.GetPolicyAsync(data.Policy ?? string.Empty);
                policy.Should().NotBeNull("{0} names policy {1}", api, data.Policy);
                foreach (var req in policy!.Requirements)
                {
                    if (req is PermissionRequirement permission)
                        Permissions.HasPermission("member", permission.Permission)
                            .Should().BeTrue("{0} requires {1}, which a plain member must hold", api, permission.Permission);
                    else
                        req.GetType().Name.Should().Be("DenyAnonymousAuthorizationRequirement",
                            "{0}: policy {1} adds a requirement this test cannot prove a member passes", api, data.Policy);
                }
            }

            var caller = File.ReadAllText(Path.Combine(_dashboardRoot, CallerFile[api]));
            var literal = api.Replace("/{conversationId:guid}", string.Empty);
            caller.Should().Contain(literal, "the dashboard must really call {0} (in {1})", api, CallerFile[api]);
        }
    }

    private static string Slash(string? pattern) => pattern is null ? string.Empty : pattern.StartsWith('/') ? pattern : "/" + pattern;
}
