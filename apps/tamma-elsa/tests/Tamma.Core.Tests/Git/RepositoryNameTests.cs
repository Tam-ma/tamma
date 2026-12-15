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
    [TestCase("git@[2001:db8::1]:acme/widgets", "acme/widgets", Description = "an IPv6 scp-like remote splits after the brackets")]
    [TestCase("git.example:3000/acme/widgets@v2", "acme/widgets@v2", Description = "@ is part of the name")]
    [TestCase("host:acme/widgets", "acme/widgets", Description = "an scp-like remote with no user")]
    [TestCase("git.example:3000/acme/widgets", "acme/widgets", Description = "digits after the colon are a port")]
    [TestCase("", "")]
    [TestCase(null, "")]
    public void Normalize_yields_owner_and_repo_for_endpoint_paths_only(string? input, string expected)
        => RepositoryName.Normalize(input).Should().Be(expected);

    // Same: the strict check, for anything that must never mix two repositories (deploy history).
    [TestCase("https://GitHub.com/Acme/App.git", "acme/app", true, Description = "a URL on the default host is the bare name")]
    [TestCase("github.com/acme/app/", "Acme/App", true)]
    [TestCase("git@github.com:acme/app.git", "https://github.com/acme/app", true)]
    [TestCase("http://gitea:3000/acme/app", "http://GITEA:3000/acme/app.git", true)]
    [TestCase("http://gitea:3000/acme/app", "acme/app", false, Description = "another host is not the bare name")]
    [TestCase("http://gitea:3000/acme/app", "https://github.com/acme/app", false, Description = "two hosts are two repositories")]
    [TestCase("http://gitea:3000/acme/app", "http://gitea:4000/acme/app", false, Description = "the port is part of the host")]
    [TestCase("https://gitlab.com/a/x/app", "https://gitlab.com/b/x/app", false, Description = "nested groups keep their full path")]
    [TestCase("a/x/app", "b/x/app", false)]
    [TestCase("a/x/app", "x/app", false)]
    [TestCase("acme/app", "acme/other", false)]
    [TestCase("https://git/acme/app", "git/acme/app", false, Description = "a one-label host is not a nested group")]
    [TestCase("https://www.git.example/acme/app", "https://git.example/acme/app", false, Description = "www. is part of the host")]
    [TestCase("https://www.github.com/acme/app", "acme/app", false, Description = "only github.com itself is the bare name's host")]
    [TestCase("https://GIT.example/acme/app", "https://git.example/acme/app", true, Description = "hostnames compare in lower case")]
    [TestCase("https://github.com:443/acme/app", "acme/app", true, Description = "443 is https's own port")]
    [TestCase("http://gitea:80/acme/app", "http://gitea/acme/app", true, Description = "80 is http's own port")]
    [TestCase("ssh://git@gitea:22/acme/app.git", "git@gitea:acme/app.git", true, Description = "22 is ssh's own port")]
    [TestCase("https://gitea:80/acme/app", "https://gitea/acme/app", false, Description = "80 is not https's port")]
    [TestCase("https://gitea:8443/acme/app", "https://gitea/acme/app", false)]
    [TestCase("git://gitea:9418/acme/app", "git://gitea/acme/app", true, Description = "9418 is git's own port")]
    [TestCase("git://gitea:9418/acme/app", "git://gitea:9419/acme/app", false)]
    [TestCase("https://github.com:8443/acme/app", "acme/app", false, Description = "github.com on another port is another host")]
    [TestCase("https://github.com:8443/acme/app", "https://github.com/acme/app", false)]
    [TestCase("git@[2001:db8::1]:acme/app", "ssh://git@[2001:db8::1]:22/acme/app", true, Description = "IPv6: the scp-like and ssh:// forms are one repository")]
    [TestCase("git@[2001:db8::1]:acme/app", "ssh://git@[2001:db8::1]/acme/app", true)]
    [TestCase("git@[2001:db8::1]:acme/app", "ssh://git@[2001:db8::2]/acme/app", false)]
    [TestCase("ssh://git@[2001:db8::1]:2222/acme/app", "ssh://git@[2001:db8::1]/acme/app", false)]
    [TestCase("git.example:3000/acme/app@v2", "git.example:3000/acme/app", false, Description = "@ in the path is part of the name, never a user")]
    [TestCase("git@gitea:acme/app@v2", "git@gitea:acme/app", false)]
    [TestCase("https://gitea/acme/app@v2", "https://gitea/acme/app", false)]
    [TestCase("ssh://host/team@east/app.git", "ssh://host/team@east/tools.git", false, Description = "@ in a group name keeps two repositories apart")]
    [TestCase("ssh://host/team@east/app.git", "git@host:team@east/app", true)]
    [TestCase("host:acme/app", "ssh://host/acme/app", true, Description = "an scp-like remote needs no user")]
    [TestCase("host:acme/app", "git@host:acme/app.git", true)]
    [TestCase("host:acme/app", "acme/app", false)]
    [TestCase("[2001:db8::1]:acme/app", "ssh://[2001:db8::1]/acme/app", true)]
    [TestCase("git.example:3000/acme/app", "https://git.example:3000/acme/app", true, Description = "all digits after the colon are a port, not a path")]
    [TestCase("git.example:3000/acme/app", "ssh://git.example/3000/acme/app", false)]
    [TestCase("", "", false)]
    public void Same_never_mixes_two_repositories(string a, string b, bool same)
    {
        RepositoryName.Same(a, b).Should().Be(same);
        RepositoryName.Same(b, a).Should().Be(same, "the check is symmetric");
    }

    [TestCase("acme/app", "https://github.com/Acme/App.git")]
    [TestCase("a/x/app", "https://github.com/a/x/app")]
    public void Key_is_equal_exactly_when_Same_says_so(string a, string b)
        => RepositoryName.Key(a).Should().Be(RepositoryName.Key(b));

    [TestCase("a/x/app", "b/x/app")]
    [TestCase("http://gitea:3000/acme/app", "acme/app")]
    [TestCase("http://gitea:3000/acme/app", "http://gitea:4000/acme/app")]
    [TestCase("https://git/acme/app", "git/acme/app")]
    [TestCase("https://www.git.example/acme/app", "https://git.example/acme/app")]
    public void Key_keeps_hosts_and_nested_groups_apart(string a, string b)
        => RepositoryName.Key(a).Should().NotBe(RepositoryName.Key(b));

    [TestCase("https://github.com:8443/acme/app", "github.com:8443|acme/app", Description = "a non-default port keeps github.com as a named host")]
    [TestCase("git://gitea:9418/acme/app", "gitea|acme/app")]
    [TestCase("git@[2001:db8::1]:acme/app", "[2001:db8::1]|acme/app")]
    [TestCase("ssh://git@[2001:db8::1]:22/acme/app", "[2001:db8::1]|acme/app")]
    [TestCase("ssh://git@[2001:db8::1]:2222/acme/app", "[2001:db8::1]:2222|acme/app")]
    [TestCase("git.example:3000/acme/app@v2", "git.example:3000|acme/app@v2")]
    [TestCase("ssh://host/team@east/app.git", "host|team@east/app")]
    [TestCase("host:acme/app", "host|acme/app")]
    [TestCase("host:/acme/app", "host|acme/app")]
    [TestCase("git.example:3000/acme/app", "git.example:3000|acme/app")]
    [TestCase("x.example:3000/acme/app@git.example:other/repo", "x.example:3000|acme/app@git.example:other/repo", Description = "scp-like only when user@ comes before the first : and /")]
    public void Key_reads_ports_IPv6_and_at_signs(string input, string expected)
        => RepositoryName.Key(input).Should().Be(expected);

    // Intended: forges treat an scp-like relative and absolute path as one repository (see the
    // note in RepositoryName.TrySplitScp). A bare ssh server with home-relative repos is not supported.
    [Test]
    public void Scp_relative_and_absolute_paths_are_one_repository()
    {
        RepositoryName.Same("host:/acme/app", "host:acme/app").Should().BeTrue();
        RepositoryName.Same("host:acme/app", "ssh://host/acme/app").Should().BeTrue();
        RepositoryName.Same("host:/acme/app", "ssh://host/acme/app").Should().BeTrue();
        RepositoryName.Same("git@gitea:/acme/app", "https://gitea/acme/app").Should().BeTrue();
    }

    // Odd input never throws: it is read as some name or as none.
    [TestCase("git.example:3000/acme/app@v2")]
    [TestCase("a:b@c")]
    [TestCase("@")]
    [TestCase(":@")]
    [TestCase("@:")]
    [TestCase("git@[2001:db8::1")]
    [TestCase("git@[2001:db8::1]")]
    [TestCase("git@[]:")]
    [TestCase("ssh://git@[::1")]
    [TestCase("https://")]
    [TestCase("://@")]
    [TestCase("C:/repos/app")]
    [TestCase(@"C:\repos\app")]
    [TestCase("host:")]
    [TestCase(":acme/app")]
    [TestCase("[::1]:")]
    [TestCase("[::1")]
    public void Odd_input_never_throws(string input)
    {
        var read = () => (RepositoryName.Key(input), RepositoryName.Normalize(input), RepositoryName.Same(input, input));
        read.Should().NotThrow();
    }
}
