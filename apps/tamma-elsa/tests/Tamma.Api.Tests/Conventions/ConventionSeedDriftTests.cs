using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Conventions;

namespace Tamma.Api.Tests.Conventions;

/// <summary>
/// Story 27-16 (AC2 + AC5) — the anti-drift guarantee.
///
/// <para>The convention seed (<see cref="ConventionSeedSpecs.Build"/>) and the typed taxonomy
/// (<see cref="RolePhaseMap.EligibleActions"/>) must have the same <c>(role, action)</c> cells.</para>
///
/// <para>Both are derived WITHOUT a database: the convention seed
/// keyset comes from the pure static <see cref="ConventionSeedSpecs.Build"/>,
/// not from <see cref="ConventionStoreSeeder"/> (which needs a DB).</para>
/// </summary>
[TestFixture]
public class ConventionSeedDriftTests
{
    private static HashSet<(string Role, string Action)> ConventionSeedKeyset() =>
        ConventionSeedSpecs.Build()
            .Select(s => (s.Role, s.Action))
            .ToHashSet();

    private static HashSet<(string Role, string Action)> TaxonomyKeyset() =>
        RolePhaseMap.EligibleActions
            .SelectMany(kv => kv.Value.Select(a => (Role: kv.Key.ToWire(), Action: a.ToWire())))
            .ToHashSet();

    [Test]
    public void ConventionSeedKeyset_EqualsTaxonomyKeyset()
    {
        var convention = ConventionSeedKeyset();
        var taxonomy = TaxonomyKeyset();

        convention.Should().BeEquivalentTo(taxonomy,
            "the convention seed must cover EXACTLY the RolePhaseMap (role, action) cells — " +
            "no missing cells, no extras. " + DiffMessage(convention, taxonomy));
    }

    /// <summary>Human-readable symmetric diff for failure messages.</summary>
    private static string DiffMessage(
        HashSet<(string Role, string Action)> a,
        HashSet<(string Role, string Action)> b)
    {
        var onlyInA = a.Except(b).OrderBy(x => x.Role).ThenBy(x => x.Action).ToList();
        var onlyInB = b.Except(a).OrderBy(x => x.Role).ThenBy(x => x.Action).ToList();
        if (onlyInA.Count == 0 && onlyInB.Count == 0)
        {
            return "(no diff)";
        }

        var left = onlyInA.Count == 0
            ? "none"
            : string.Join(", ", onlyInA.Select(x => $"{x.Role}/{x.Action}"));
        var right = onlyInB.Count == 0
            ? "none"
            : string.Join(", ", onlyInB.Select(x => $"{x.Role}/{x.Action}"));
        return $"Only in first: [{left}]. Only in second: [{right}].";
    }
}
