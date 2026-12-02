using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Git;

namespace Tamma.Core.Tests.Git;

[TestFixture]
public class TammaBranchNamesTests
{
    [TestCase("tamma/42-add-login", true)]
    [TestCase("adl/42-add-login", true)]
    [TestCase("tamma/x", true)]
    [TestCase("tamma/", false)]
    [TestCase("main", false)]
    [TestCase("feature/tamma/1", false)]
    [TestCase("Tamma/1", false)]
    [TestCase(null, false)]
    public void IsTammaBranch(string? name, bool expected)
        => TammaBranchNames.IsTammaBranch(name).Should().Be(expected);

    [TestCase("tamma/42-add-login", 42)]
    [TestCase("adl/7", 7)]
    [TestCase("tamma/7-2", 7)]
    [TestCase("tamma/release-1", null)]
    [TestCase("main", null)]
    public void IssueNumber(string name, int? expected)
        => TammaBranchNames.IssueNumber(name).Should().Be(expected);

    [Test]
    public void New_branches_use_tamma_prefix()
        => TammaBranchNames.Prefix.Should().Be("tamma/");
}
