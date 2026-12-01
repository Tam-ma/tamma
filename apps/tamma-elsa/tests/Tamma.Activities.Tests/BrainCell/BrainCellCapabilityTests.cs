using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Verifies Desktop-pool capability gating: GitHub Actions execution, workflow_dispatch,
/// and the ADL watchdog resolve to typed CELL.UNSUPPORTED_IN_POOL results without making
/// any outbound dispatch calls.
/// </summary>
[TestFixture]
public class BrainCellCapabilityTests
{
    private static AgentExecutionRequest SampleRequest() => new(
        Repository: "Tam-ma/tamma",
        BranchName: "feat/demo",
        IssueNumber: 42,
        IssueTitle: "Demo issue",
        Task: "implement",
        PlanJson: "{}",
        SessionId: "sess-1",
        AgentProvider: "claude-code",
        AgentConfigJson: "{}",
        WorkflowFileName: "tamma-agent.yml",
        TimeoutMinutes: 15);

    [Test]
    public async Task DesktopUnsupportedDispatchService_ReturnsTypedUnsupportedResult()
    {
        var dispatch = new DesktopPoolUnsupportedAgentDispatchService(CellCapabilityPolicy.Desktop);
        var result = await dispatch.DispatchAsync(SampleRequest());

        result.Success.Should().BeFalse();
        result.UnsupportedInPool.Should().BeTrue();
        result.ErrorCode.Should().Be(CellCapabilityPolicy.UnsupportedInPoolCode);
        result.ErrorMessage.Should().Contain(CellCapabilityPolicy.UnsupportedInPoolCode);
    }

    [Test]
    public async Task GitHubActionsExecutor_InDesktopPool_ShortCircuitsWithoutCallingServices()
    {
        var dispatch = new Mock<IAgentDispatchService>(MockBehavior.Strict);
        var monitor = new Mock<IAgentMonitorService>(MockBehavior.Strict);
        var collector = new Mock<IAgentResultCollectorService>(MockBehavior.Strict);

        var executor = new GitHubActionsExecutor(
            dispatch.Object, monitor.Object, collector.Object,
            capabilities: CellCapabilityPolicy.Desktop);

        var result = await executor.ExecuteAsync(SampleRequest());

        result.Success.Should().BeFalse();
        result.UnsupportedInPool.Should().BeTrue();
        result.ErrorCode.Should().Be(CellCapabilityPolicy.UnsupportedInPoolCode);
        result.ExecutionMode.Should().Be(ExecutionModeNames.UnsupportedInPool);
        dispatch.VerifyNoOtherCalls();
        monitor.VerifyNoOtherCalls();
        collector.VerifyNoOtherCalls();
    }

    [Test]
    public async Task AdlLoopWatchdog_InDesktopPool_ExitsWithoutTouchingScopeFactory()
    {
        var scopeFactory = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        var watchdog = new AdlLoopWatchdogService(
            scopeFactory.Object,
            Options.Create(new AdlLoopWatchdogOptions { Enabled = true }),
            TimeProvider.System,
            NullLogger<AdlLoopWatchdogService>.Instance,
            capabilities: CellCapabilityPolicy.Desktop);

        await watchdog.InvokeTickForTestsAsync(CancellationToken.None);
        scopeFactory.VerifyNoOtherCalls();
    }
}
