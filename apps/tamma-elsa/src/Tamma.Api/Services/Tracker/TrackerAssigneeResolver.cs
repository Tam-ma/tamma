using Tamma.Api.Dtos.Tracker;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.PromptStore;
using Tamma.Core;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Tracker;

/// <summary>
/// Story 44-2 AC6 / plan D5 — the assignee-picker source, with the honest
/// three-branch degradation the story requires.
///
/// <para><b>Why this class exists at all.</b>
/// <see cref="ITaskAudienceResolver.EligibleAudienceAsync"/> returns EMPTY today
/// for every input: the only implementation is
/// <see cref="InitiatorOnlyTaskAudienceResolver"/> (Story 39-18's fail-closed
/// stub) and its sole production consumer hardcodes
/// <c>InitiatorUserId: null</c> (<c>ChannelOutboxService.cs:143</c>). Calling it
/// naively yields an EMPTY assignee dropdown, which reads as a bug and generates
/// a support ticket. So: call it, and when it answers nothing, fall back to
/// tenant membership and SAY WHICH on the wire.</para>
///
/// <para><b>Why the <see cref="TaskRef"/> carries a null initiator.</b>
/// <c>/api/work-items/assignable</c> is a picker query, not a task: there is no
/// initiating user and no issue. Synthesising one (e.g. the caller, or an item's
/// creator) would make the stub answer with exactly that single user and the
/// picker would silently contain one name — the letter of AC6 satisfied and its
/// point defeated. Null is the truthful input, and it is the same value the one
/// real consumer passes.</para>
///
/// <para>When Story 39-20 replaces the DI registration, the first branch starts
/// answering and this class needs <b>no edit</b>.</para>
/// </summary>
public sealed class TrackerAssigneeResolver(
    ITaskAudienceResolver audienceResolver,
    ITenantMembershipRepository memberships,
    WorkItemVisibility visibility)
{
    /// <summary>The resolver answered — Story 39-20's real implementation is live.</summary>
    public const string SourceAudienceResolver = "audience-resolver";

    /// <summary>The resolver answered nothing; tenant membership is the v1 answer.</summary>
    public const string SourceTenantMembership = "tenant-membership";

    /// <summary>
    /// The role wire the audience is requested for. <c>member</c> is the
    /// broadest role in the closed hierarchy, so it is the widest question this
    /// seam can ask; 39-20 owns any narrowing.
    /// </summary>
    private const string BroadestRoleWire = "member";

    /// <summary>Resolve the assignable set for the current principal/tenant.</summary>
    public async Task<AssignableResponse> ResolveAsync(Guid? tenantId, Guid? callerUserId)
    {
        if (tenantId is not Guid tenant || tenant == Guid.Empty)
        {
            throw new TammaError(
                "TRACKER.PRINCIPAL_UNRESOLVED",
                "No tenant context — a SaaS assignee query requires a resolvable tenant.",
                retryable: false,
                severity: TammaErrorSeverity.Medium);
        }

        var audience = await audienceResolver.EligibleAudienceAsync(
            new TaskRef(tenant, InitiatorUserId: null, RepoKey: null, IssueId: null),
            BroadestRoleWire);
        // Members of this tenant only, so an id from anywhere else gets no name.
        var names = await memberships.ListMemberNamesAsync(tenant);
        if (audience.Count > 0)
        {
            return new AssignableResponse(
                WithNames(audience.Select(m => (m.UserId, m.RoleWire)).ToList(), names), SourceAudienceResolver);
        }

        var members = await memberships.ListAllByTenantAsync(tenant);
        return new AssignableResponse(
            WithNames(members.Select(m => (m.UserId, m.Role)).ToList(), names), SourceTenantMembership);
    }

    /// <summary>
    /// The people one item can be given to, with the names the whole organization's list shows. Its current
    /// assignee is in the list too when they can no longer read the repository, marked as not assignable.
    /// </summary>
    public async Task<AssignableResponse> ResolveForItemAsync(Guid? tenantId, Guid? callerUserId, WorkItemEntity item)
    {
        var everyone = await ResolveAsync(tenantId, callerUserId);
        if (await visibility.AssignableAsync(item.ProjectId) is not { } allowed)
            return everyone;
        return everyone with
        {
            Members = everyone.Members
                .Where(m => allowed.Contains(m.UserId) || m.UserId == item.AssigneeUserId)
                .Select(m => m with { CanBeAssigned = allowed.Contains(m.UserId) })
                .ToList(),
        };
    }

    /// <summary>Each person's name. People whose names are the same also get their GitHub login or, without one, the end of
    /// their id (the start of an id is its time, so it can be the same for two people).</summary>
    private static List<AssignableMemberResponse> WithNames(
        IReadOnlyList<(Guid UserId, string Role)> people, IReadOnlyDictionary<Guid, MemberName> names)
    {
        string? Name(Guid id) => names.TryGetValue(id, out var n) ? n.DisplayName ?? n.GitHubLogin : null;
        var shared = people.Select(p => p.UserId).Distinct()
            .GroupBy(id => Name(id) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return people.Select(p =>
        {
            var name = Name(p.UserId);
            if (shared.Contains(name ?? string.Empty))
            {
                var login = names.GetValueOrDefault(p.UserId)?.GitHubLogin;
                var extra = login is not null && !string.Equals(login, name, StringComparison.OrdinalIgnoreCase)
                    ? login
                    : p.UserId.ToString("N")[^8..];
                name = $"{name ?? "Member without a name"} ({extra})";
            }
            return new AssignableMemberResponse(p.UserId, p.Role, name);
        }).ToList();
    }
}
