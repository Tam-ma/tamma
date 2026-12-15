using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Git;

namespace Tamma.Core.Tests.Git;

/// <summary>One reading of a repository reference: <c>owner/repo</c>, whatever form it came in.</summary>
[TestFixture]
public class RepositoryNameTests
{
    [TestCase("acme/widgets", "acme/widgets")]
    [TestCase(" Acme/Widgets ", "Acme/Widgets")]
    [TestCase("https://github.com/acme/widgets", "acme/widgets")]
    [TestCase("https://github.com/acme/widgets.git", "acme/widgets")]
    [TestCase("https://gitea.example.com/acme/widgets/", "acme/widgets")]
    [TestCase("http://gitea:3000/acme/widgets", "acme/widgets")]
    [TestCase("git@github.com:acme/widgets.git", "acme/widgets")]
    [TestCase("git@gitea:acme/widgets", "acme/widgets")]
    [TestCase("github.com/acme/widgets/", "acme/widgets")]
    [TestCase("widgets", "widgets")]
    [TestCase("http://gitea:3000/widgets", "widgets", Description = "the host is never read as an owner")]
    [TestCase("", "")]
    [TestCase(null, "")]
    public void Normalize_yields_owner_and_repo(string? input, string expected)
        => RepositoryName.Normalize(input).Should().Be(expected);

    [TestCase("https://GitHub.com/Acme/App.git", "acme/app", true)]
    [TestCase("http://gitea:3000/acme/app", "acme/app", true)]
    [TestCase("acme/app", "acme/other", false)]
    [TestCase("", "", false)]
    public void Same_compares_the_normal_forms_ignoring_case(string a, string b, bool same)
        => RepositoryName.Same(a, b).Should().Be(same);
}
