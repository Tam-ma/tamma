using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;

namespace Tamma.Activities.Tests.RunnerChannel;

/// <summary>
/// Where the runner workflow lets the channel's credentials go: only the small tamma-channel job
/// may request a GitHub OIDC token, the agent's jobs get its single-use ticket in one step, and
/// the channel is closed before the step that runs the branch's code with no secret.
/// </summary>
[TestFixture]
public class RunnerChannelWorkflowTests
{
    private static string Workflow()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln"))) dir = dir.Parent;
        dir.Should().NotBeNull();
        return File.ReadAllText(Path.Combine(dir!.FullName, "runner", "github-actions", "tamma-agent.yml")).Replace("\r", "");
    }

    /// <summary>The text of one top-level job (two-space indented key) up to the next one.</summary>
    private static string Job(string yaml, string name)
    {
        var start = yaml.IndexOf($"\n  {name}:\n", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, $"the workflow has a {name} job");
        var next = Regex.Match(yaml[(start + 1)..], @"\n  [a-z][a-z0-9-]*:\n");
        return next.Success ? yaml.Substring(start, next.Index + 1) : yaml[start..];
    }

    /// <summary>One step's text, from its name to the next step.</summary>
    private static string Step(string yaml, string name)
    {
        var start = yaml.IndexOf($"      - name: {name}\n", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, $"the workflow has the step {name}");
        var next = yaml.IndexOf("\n      - name: ", start + 1, StringComparison.Ordinal);
        return next < 0 ? yaml[start..] : yaml[start..next];
    }

    [Test]
    public void OnlyTheChannelJob_MayRequestAnOidcToken_AndItRunsNoRepositoryCode()
    {
        var yaml = Workflow();
        Regex.Matches(yaml, "id-token: write").Should().HaveCount(1, "one job, and only one, may request an OIDC token");

        var channel = Job(yaml, "tamma-channel");
        channel.Should().Contain("id-token: write").And.Contain("contents: read");
        channel.Should().NotContain("contents: write").And.NotContain("secrets.");
        channel.Should().Contain("sparse-checkout: ${{ env.TAMMA_SCRIPTS_DIR }}/tamma-channel.sh", "it fetches only the channel script");
        channel.Should().Contain("persist-credentials: false");
        channel.Should().Contain("\"$actual\" != \"$TAMMA_SHA256_TAMMA_CHANNEL\"", "the script runs only when it is the pinned one");
        channel.Should().Contain("ticket: ${{ steps.open.outputs.ticket }}");

        Job(yaml, "tamma-agent").Should().NotContain("id-token");
        Job(yaml, "tamma-review").Should().NotContain("id-token");
    }

    [Test]
    public void TheAgentJobs_RunWhateverTheChannelJobDid()
    {
        var yaml = Workflow();
        foreach (var job in new[] { "tamma-agent", "tamma-review" })
        {
            var text = Job(yaml, job);
            text.Should().Contain("needs: tamma-channel");
            text.Should().Contain("if: ${{ !cancelled() && ", "a skipped or failed channel job never skips the run");
        }
    }

    [Test]
    public void TheTicket_ReachesOnlyTheStepThatOpensTheChannel()
    {
        var yaml = Workflow();
        Regex.Matches(yaml, @"needs\.tamma-channel\.outputs\.ticket").Should().HaveCount(1);
        Step(yaml, "Open Tamma channel").Should().Contain("TAMMA_CHANNEL_TICKET: ${{ needs.tamma-channel.outputs.ticket }}");
    }

    [Test]
    public void TheChannelCloses_BeforeTheBranchsCodeRunsWithoutSecrets()
    {
        var yaml = Workflow();
        var close = yaml.IndexOf("      - name: Close Tamma channel\n", StringComparison.Ordinal);
        var exact = yaml.IndexOf("      - name: Check exact strings\n", StringComparison.Ordinal);
        var open = yaml.IndexOf("      - name: Open Tamma channel\n", StringComparison.Ordinal);
        var agent = yaml.IndexOf("      - name: Run coding agent\n", StringComparison.Ordinal);
        open.Should().BeGreaterThan(0).And.BeLessThan(agent, "the channel is open while the agent runs");
        close.Should().BeGreaterThan(agent).And.BeLessThan(exact, "the exact-string check runs the branch's code and must not reach the channel");
        Step(yaml, "Close Tamma channel").Should().Contain("if: always()");
    }
}
