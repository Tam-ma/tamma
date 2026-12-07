using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Why execution tests wait for <see cref="WorkflowStatus.Finished"/> before reading a run's
/// output: while the run is still going, <c>ExportStateAsync</c> shows the outputs written so
/// far. A workflow that sets several outputs one after another (IssueDecompositionWorkflow's
/// ExposeOutput) can be read with <c>status</c> set and <c>outcome</c> not yet written. That is
/// how AmbiguityThreadingExecutionTests.AtDial100_OnlyTwoOutcomesPullAHuman failed once in CI
/// ("Expected string to be \"review-undecidable\", but found &lt;null&gt;").
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class PartialOutputTests
{
    /// <summary>Holds the run between its two outputs until the test has read it.</summary>
    private static TaskCompletionSource _firstWritten = new();
    private static TaskCompletionSource _proceed = new();

    [Test]
    public async Task A_running_instance_shows_its_outputs_half_written_and_a_finished_one_shows_them_all()
    {
        _firstWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.AddWorkflow<TwoOutputsWorkflow>());
        await using var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);

        var runtime = provider.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync();
        await client.CreateInstanceAsync(new CreateWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(TwoOutputsWorkflow.Id),
        });
        var run = Task.Run(() => client.RunInstanceAsync(new RunWorkflowInstanceRequest()));

        try
        {
            await _firstWritten.Task.WaitAsync(TimeSpan.FromSeconds(20));

            var state = await (await runtime.CreateClientAsync(client.WorkflowInstanceId)).ExportStateAsync();
            state.Status.Should().Be(WorkflowStatus.Running);
            state.Output.Keys.Should().BeEquivalentTo(new[] { "first" },
                "a running instance's exported output holds only what is written so far");
        }
        finally
        {
            _proceed.TrySetResult();
        }

        await run;
        var finished = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, client.WorkflowInstanceId);
        finished.Output.Keys.Should().BeEquivalentTo(new[] { "first", "second" },
            "once Finished, every output is written");
    }

    private sealed class TwoOutputsWorkflow : WorkflowBase
    {
        public const string Id = "partial-output-two-outputs";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.WithDefinitionId(Id);
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { OutputName = new("first"), OutputValue = new(_ => (object)"1") },
                    new Inline(async _ =>
                    {
                        _firstWritten.TrySetResult();
                        await _proceed.Task.WaitAsync(TimeSpan.FromSeconds(20));
                    }),
                    new SetOutput { OutputName = new("second"), OutputValue = new(_ => (object)"2") },
                },
            };
        }
    }
}
