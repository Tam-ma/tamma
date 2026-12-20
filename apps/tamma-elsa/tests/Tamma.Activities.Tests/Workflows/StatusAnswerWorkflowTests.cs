using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Activities.StatusAnswer;
using Tamma.Core.StatusAnswer;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story D15-26 Part A — structural &amp; contract tests for <see cref="StatusAnswerWorkflow"/>
/// (<c>DefinitionId = "status-answer"</c>).
/// </summary>
[TestFixture]
public sealed class StatusAnswerWorkflowTests
{
    [Test]
    public void StatusAnswerWorkflow_BuildsCleanly_WithAllFiveStepsAndComputedRetryLoop()
    {
        var workflow = new StatusAnswerWorkflow();
        var builder = WorkflowTestHelper.BuildWorkflow(workflow);

        builder.Object.DefinitionId.Should().Be("status-answer");
        builder.Object.Version.Should().Be(WorkflowVersions.ComputedVersion);

        var flowchart = builder.Object.Root.Should().BeOfType<Flowchart>().Subject;

        // Every activity must have non-empty DisplayText.
        foreach (var act in flowchart.Activities)
        {
            act.GetDisplayText().Should().NotBeNullOrEmpty($"activity {act.Id} must have DisplayText");
            if (act is Sequence seq)
            {
                foreach (var child in seq.Activities)
                    child.GetDisplayText().Should().NotBeNullOrEmpty($"child activity {child.Id} must have DisplayText");
            }
        }

        // All 5 required steps + computed done check + fallback + WaitAny join on FixStale.
        flowchart.Activities.Should().Contain(a => a is ClassifyStatusQuestionActivity && a.Id == "Classify");
        flowchart.Activities.Should().Contain(a => a is GatherLiveStatusSourcesActivity && a.Id == "Gather");
        flowchart.Activities.Should().Contain(a => a is ReconcileStatusSourcesActivity && a.Id == "Reconcile");
        flowchart.Activities.Should().Contain(a => a is ComposeStatusAnswerActivity && a.Id == "Answer");
        flowchart.Activities.Should().Contain(a => a is VerifyStatusAnswerClaimsActivity && a.Id == "VerifyClaims");
        flowchart.Activities.Should().Contain(a => a is FixStaleStatusArtifactsActivity && a.Id == "FixStale");
        flowchart.Activities.Should().Contain(a => a is FlowJoin && a.Id == "FixStaleJoin");

        // Computed check loops back to Gather on failure (CanRetryGatherGate --True--> Gather).
        flowchart.Connections.Should().Contain(c =>
            c.Source.Activity.Id == "ClaimsVerifiedGate" && c.Source.Port == "False"
            && c.Target.Activity.Id == "CanRetryGatherGate");
        flowchart.Connections.Should().Contain(c =>
            c.Source.Activity.Id == "CanRetryGatherGate" && c.Source.Port == "True"
            && c.Target.Activity.Id == "Gather",
            "unsourced claim failure must loop back to Gather");

        // Zero human-wait / ask-person suspend activities anywhere in the graph.
        var allTypes = flowchart.Activities.Select(a => a.GetType()).ToList();
        allTypes.Should().NotContain(t => LifecycleBookmarks.CanonicalSuspendActivities.ContainsKey(t),
            "status-answer forbids agent.ask.person and must never suspend waiting on a person");
    }

    [Test]
    public void StatusAnswerActivities_AllCarryActivityAttribute()
    {
        var activityTypes = new[]
        {
            typeof(ClassifyStatusQuestionActivity),
            typeof(GatherLiveStatusSourcesActivity),
            typeof(ReconcileStatusSourcesActivity),
            typeof(ComposeStatusAnswerActivity),
            typeof(VerifyStatusAnswerClaimsActivity),
            typeof(FixStaleStatusArtifactsActivity),
        };

        foreach (var t in activityTypes)
        {
            t.GetCustomAttributes(typeof(Elsa.Workflows.Attributes.ActivityAttribute), inherit: false)
                .Should().ContainSingle($"{t.Name} must declare [Activity] directly");
        }
    }

    [Test]
    public void The_engine_gather_call_carries_the_question_and_never_a_client_built_classification()
    {
        var runId = Guid.NewGuid();
        var user = Guid.NewGuid();
        var classification = StatusAnswerFlowSelector.Classify("is acme/shop PR #42 merged & green?");

        var url = HttpStatusAnswerPorts.BuildGatherUrl("https://api.example", runId, user.ToString("D"), classification,
            new[] { StatusSourceKind.DecisionBoard, StatusSourceKind.PullRequest }, attempt: 2);

        url.Should().StartWith("https://api.example/api/engine/status-answer/gather?");
        url.Should().Contain($"runId={runId:D}")
            .And.Contain($"actingUserId={user:D}")
            .And.Contain("question=is%20acme%2Fshop%20PR%20%2342%20merged%20%26%20green%3F")
            .And.Contain("repository=acme%2Fshop")
            .And.Contain("pullRequestNumber=42")
            .And.Contain("attempt=2")
            .And.Contain("additionalSources=DecisionBoard%2CPullRequest");
    }
}
