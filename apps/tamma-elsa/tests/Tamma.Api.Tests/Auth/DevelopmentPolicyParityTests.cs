using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;

namespace Tamma.Api.Tests.Auth;

/// <summary>Verify every named endpoint policy exists in the common authorization configuration.</summary>
[TestFixture]
public class DevelopmentPolicyParityTests
{
    // Not an authorization policy: Program.cs also registers a CORS policy by this name.
    private static readonly HashSet<string> NonAuthorizationPolicies = new(StringComparer.Ordinal) { "AllowDashboard" };

    [Test]
    public void Every_RequireAuthorization_name_is_a_defined_policy()
    {
        var src = SrcRoot();
        var program = ReadProgram();
        var defined = Regex.Matches(program, @"options\.AddPolicy\(""(?<n>[A-Za-z]+)""")
            .Select(m => m.Groups["n"].Value)
            .Where(n => !NonAuthorizationPolicies.Contains(n))
            .ToHashSet(StringComparer.Ordinal);


        var used = Directory.EnumerateFiles(Path.Combine(src, "Tamma.Api"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"RequireAuthorization\(""(?<n>[A-Za-z]+)""")
                .Select(m => m.Groups["n"].Value))
            .ToHashSet(StringComparer.Ordinal);

        used.Should().NotBeEmpty();
        used.Except(defined).Should().BeEmpty(
            "every policy a route requires must be registered");
    }

    private static string ReadProgram() => File.ReadAllText(Path.Combine(SrcRoot(), "Tamma.Api", "Program.cs"));

    private static string SrcRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var direct = Path.Combine(dir.FullName, "src", "Tamma.Api", "Program.cs");
            if (File.Exists(direct)) return Path.Combine(dir.FullName, "src");
            var nested = Path.Combine(dir.FullName, "apps", "tamma-elsa", "src", "Tamma.Api", "Program.cs");
            if (File.Exists(nested)) return Path.Combine(dir.FullName, "apps", "tamma-elsa", "src");
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate apps/tamma-elsa/src from " + AppContext.BaseDirectory);
    }
}
