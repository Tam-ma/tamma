using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Tracker;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Tracker;

/// <summary>The assignable list gives each member's name, only for the caller's organization, and no email address.</summary>
[TestFixture]
public class AssigneeNameTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();

    private ControlPlaneDbContext _db = null!;

    [SetUp]
    public void SetUp() => _db = new ControlPlaneDbContext(
        new DbContextOptionsBuilder<ControlPlaneDbContext>().UseInMemoryDatabase($"names-{Guid.NewGuid():N}").Options);

    [TearDown]
    public void TearDown() => _db.Dispose();

    [Test]
    public async Task A_member_has_their_display_name_else_their_GitHub_login_else_no_name()
    {
        var named = await MemberAsync(Tenant, "Alice Example", "alice-login");
        var login = await MemberAsync(Tenant, "  ", "bob-login");
        var neither = await MemberAsync(Tenant, null, null);

        var result = await ResolveAsync([]);

        result.Members.ToDictionary(m => m.UserId, m => m.Name).Should().BeEquivalentTo(
            new Dictionary<Guid, string?> { [named] = "Alice Example", [login] = "bob-login", [neither] = null });
        JsonSerializer.Serialize(result).Should().NotContain("@test.local");
    }

    [Test]
    public async Task A_person_outside_the_organization_gets_no_name_even_when_the_audience_holds_their_id()
    {
        var member = await MemberAsync(Tenant, "Alice Example", null);
        var outsider = await MemberAsync(OtherTenant, "Outside Person", "outside-login");

        var result = await ResolveAsync([new AudienceMember(member, "member"), new AudienceMember(outsider, "member")]);

        result.Members.Single(m => m.UserId == member).Name.Should().Be("Alice Example");
        result.Members.Single(m => m.UserId == outsider).Name.Should().BeNull();
    }

    private async Task<Guid> MemberAsync(Guid tenant, string? displayName, string? login)
    {
        var id = Guid.NewGuid();
        _db.Users.Add(new User { Id = id, Email = $"{id:N}@test.local", DisplayName = displayName, GitHubLogin = login });
        _db.TenantMemberships.Add(new TenantMembership { Id = Guid.NewGuid(), TenantId = tenant, UserId = id, Role = "member" });
        await _db.SaveChangesAsync();
        return id;
    }

    private Task<Tamma.Api.Dtos.Tracker.AssignableResponse> ResolveAsync(IReadOnlyList<AudienceMember> audience)
    {
        var resolver = new Mock<ITaskAudienceResolver>();
        resolver.Setup(a => a.EligibleAudienceAsync(It.IsAny<TaskRef>(), It.IsAny<string>())).ReturnsAsync(audience);
        return new TrackerAssigneeResolver(resolver.Object, new TenantMembershipRepository(_db)).ResolveAsync(Tenant, null);
    }
}
