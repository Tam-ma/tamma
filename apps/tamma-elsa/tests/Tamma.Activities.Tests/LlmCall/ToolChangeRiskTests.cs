using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;

namespace Tamma.Activities.Tests.LlmCall;

/// <summary>
/// Port of tamma-desktop #598 (rounds 2-3): only a call the action catalog grades read-only
/// changes nothing. A call that failed after any other tool ran is never run again.
/// </summary>
[TestFixture]
public class ToolChangeRiskTests
{
    [Test]
    public void ToolChangeRisk_ReadsTheCatalog_AndAnUnknownToolMayChangeSomething()
    {
        ToolChangeRisk.MayChange("file_read", null).Should().BeFalse();
        ToolChangeRisk.MayChange("search_code", "{}").Should().BeFalse();
        ToolChangeRisk.MayChange("issue_read", "{}").Should().BeFalse();
        ToolChangeRisk.MayChange("git_operations", "{\"subcommand\":\"diff\"}").Should().BeFalse();
        ToolChangeRisk.MayChange("git_operations", "{\"subcommand\":\"commit\"}").Should().BeTrue();
        ToolChangeRisk.MayChange("git_operations", "{\"subcommand\":\"log\"}").Should().BeFalse();
        ToolChangeRisk.MayChange("git_operations", "{\"subcommand\":\"branch\",\"args\":\"-D old\"}").Should()
            .BeTrue("branch can create or delete a local branch, though the gate grades it a read");
        ToolChangeRisk.MayChange("git_operations", "{\"subcommand\":\"fetch\"}").Should().BeTrue("fetch moves local refs");
        ToolChangeRisk.MayChange("git_operations", "{}").Should().BeTrue("no subcommand grades as a change");
        ToolChangeRisk.MayChange("git_operations", "not json").Should().BeTrue("unreadable arguments grade as a write");
        ToolChangeRisk.MayChange("file_write", "{}").Should().BeTrue();
        ToolChangeRisk.MayChange("shell_execute", "{}").Should().BeTrue();
        ToolChangeRisk.MayChange("run_tests", "{}").Should().BeTrue();
        ToolChangeRisk.MayChange("workflow_control", "{}").Should().BeTrue();
        ToolChangeRisk.MayChange("no_such_tool", "{}").Should().BeTrue("a tool the catalog cannot name may change anything");
        ToolChangeRisk.MayChange(" file_read ", null).Should().BeFalse();
    }

    // Port of tamma-desktop #621: an attempt that only worked inside the workspace may be handed
    // to another provider; one that reached outside never is.
    [TestCase("file_read", "{}", false)]
    [TestCase("file_write", "{\"path\":\"a.txt\"}", false)]
    [TestCase("Write", "{\"path\":\"a.txt\"}", false)]
    [TestCase("Edit", "{\"path\":\"a.txt\"}", false)]
    [TestCase("run_tests", "{}", false)]
    [TestCase("run_tests", "{\"project\":\"tests/App.Tests\",\"filter\":\"FullyQualifiedName~Sort\"}", false)]
    [TestCase("run_tests", "{\"command\":\"git push origin main\"}", true)]
    [TestCase("run_tests", "{\"project\":\"tests; git push origin HEAD\"}", true)]
    [TestCase("run_tests", "{\"filter\":\"$(curl x)\"}", true)]
    [TestCase("run_tests", "not json", true)]
    [TestCase("git_operations", "{\"subcommand\":\"commit\"}", false)]
    [TestCase("git_operations", "{\"subcommand\":\"branch\"}", false)]
    [TestCase("git_operations", "{\"subcommand\":\"fetch\"}", false)]
    [TestCase("git_operations", "{\"subcommand\":\"push\"}", true)]
    [TestCase("git_operations", "{\"subcommand\":\"remote-add\"}", true)]
    [TestCase("git_operations", "{}", true)]
    [TestCase("git_operations", "not json", true)]
    [TestCase("shell_execute", "{\"command\":\"ls\"}", true)]
    [TestCase("Bash", "{\"command\":\"npm test\"}", true)]
    [TestCase("workflow_control", "{}", true)]
    [TestCase("no_such_tool", "{}", true)]
    [TestCase(null, "{}", true)]
    public void ToolChangeRisk_ReachesOutside_OnlyForWhatLeavesTheWorkspace(string? tool, string args, bool outside)
        => ToolChangeRisk.ReachesOutside(tool, args).Should().Be(outside);
}
