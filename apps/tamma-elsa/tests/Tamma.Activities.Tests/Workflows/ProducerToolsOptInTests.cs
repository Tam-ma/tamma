using FluentAssertions;
using NUnit.Framework;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The document lifecycle asks llm-call for no tools unless the binding passes
/// <c>producerEnableTools = true</c>, and llm-call runs tools only when both that and the
/// producer's template allow them. This pins exactly which bindings opt in, so adding one is a
/// deliberate, reviewed change: update <see cref="OptedIn"/> and say why the producer needs tools.
/// </summary>
[TestFixture]
public class ProducerToolsOptInTests
{
    /// <summary>The bindings whose producer reads the repository and so may use tools.</summary>
    private static readonly string[] OptedIn =
    {
        "TriageContextGatheringWorkflow", // developer/triage-context-scan: gathers context from the code
        "DebugDiagnosisWorkflow",         // senior_developer/debug-rootcause: reads the failing code to find the cause
        "PlanGenerationWorkflow",         // architect/plan-system-design: maps the plan onto the files that exist
        "TaskCreationWorkflow",           // senior_developer/create-tasks: names the files each task touches
        "TestCaseCreationWorkflow",       // tester/write-tests: needs the code under test and the test layout
    };

    [Test]
    public void ExactlyThePinnedBindings_LetTheirProducerUseTools()
    {
        var dispatches = TaxonomyDriftBuildTests.EnumerateLifecycleDispatches();
        dispatches.Should().NotBeEmpty();
        dispatches.Where(d => d.Input is null).Select(d => $"{d.Workflow}.{d.DispatchId}")
            .Should().BeEmpty("every lifecycle dispatch input must be readable so its tools setting is visible");

        var optedIn = dispatches
            .Where(d => d.Input!.TryGetValue("producerEnableTools", out var v) && v is true)
            .Select(d => d.Workflow)
            .Distinct();

        optedIn.Should().BeEquivalentTo(OptedIn,
            "a producer gets tools only when its binding opts in on purpose; change this list in review");
    }

    [Test]
    public void AnOptIn_IsAlwaysTheLiteralTrue_NeverComputed()
    {
        // A value other than a plain bool (a string, a variable read) would hide the choice.
        foreach (var (workflow, id, input) in TaxonomyDriftBuildTests.EnumerateLifecycleDispatches())
            if (input is not null && input.TryGetValue("producerEnableTools", out var v))
                v.Should().BeOfType<bool>($"{workflow}.{id} must pass producerEnableTools as a bool");
    }
}
