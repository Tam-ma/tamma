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
}
