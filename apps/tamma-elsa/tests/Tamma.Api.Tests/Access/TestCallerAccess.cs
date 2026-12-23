using System.Security.Claims;
using Moq;
using Tamma.Api.Services.Access;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Access;

/// <summary>What the caller may read, for tests that call an endpoint's method themselves.</summary>
internal static class TestCallerAccess
{
    /// <summary>The engine's service key: nothing limits it.</summary>
    public static CallerAccess Engine { get; } =
        For(new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope", "service")], "test")), Mock.Of<IRepoAccessEvaluator>(), Mock.Of<IEventRepository>());

    public static CallerAccess For(ClaimsPrincipal caller, IRepoAccessEvaluator access, IEventRepository events) =>
        new(new EventAccess(access, events), access, events, () => caller);
}
