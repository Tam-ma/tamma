using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Orchestrator.Tools;

namespace Tamma.Activities.Tests.Chat;

/// <summary>
/// The registry of workflows a model may start through <c>workflow_control</c> (a chat user's turn or
/// the orchestrator's own turns), and the inputs it may set for each. The model builds the dispatch,
/// so a prompt-injected model must not be able to start an internal workflow or set policy (who
/// accepts, which approvals are needed, autonomy, providers, tools, tenant or repository). Anything
/// not allowed is dropped and reported.
/// </summary>
[TestFixture]
public sealed class ModelStartableWorkflowsTests
{
    private const string Repo = "acme/shop";

    // The test's own deny list, so an edit to the registry cannot weaken the check by editing both.
    private static readonly string[] NeverAllowed =
    {
        "acceptanceRulesJson", "panelRulesJson", "panelDecisionRule", "reviewersJson", "reviewerIds",
        "reviewerRole", "reviewWorkflowDefinitionId", "deliveryWorkflowDefinitionId",
        "requireDevApproval", "requireStagingApproval", "requireProdApproval",
        "autonomyLevel", "dial", "providerChain", "allowedProviders", "provider", "model",
        "enableTools", "producerEnableTools", "tools", "allowedTools",
        "tenantId", "repository", "repositoryUrl", "repo",
        "configJson", "botAssignee", "sessionId", "initiatedBy", "conversationId", "chatTurnId",
        "decisionExpiryMinutes", "contextIds", "juniorId", "maxBasicRetries", "maxDebugRetries",
        "documentType", "producerRole", "producerAction", "producerVariablesJson", "feedbackVariableName",
        "validationContextJson", "parentDocumentId", "correlationId", "skillLevel",
    };

    // Policy-like name shapes. Any allowed input matching one is a mistake.
    private static readonly Regex[] PolicyShapes =
    {
        new("rules?(json)?$", RegexOptions.IgnoreCase),
        new("^require.*approval$", RegexOptions.IgnoreCase),
        new("autonom|dial", RegexOptions.IgnoreCase),
        new("provider|model", RegexOptions.IgnoreCase),
        new("tools?$|enabletools", RegexOptions.IgnoreCase),
        new("^(tenant|repo)", RegexOptions.IgnoreCase),
        new("config", RegexOptions.IgnoreCase),
        new("approv|reviewer|decider|acceptor", RegexOptions.IgnoreCase),
        new("definitionid$", RegexOptions.IgnoreCase),
    };

    // ── structure ────────────────────────────────────────────────────────────

    [Test]
    public void Every_chat_startable_workflow_is_also_tenant_startable()
        => ModelStartableWorkflows.AllowedInputs.Keys.Should().BeSubsetOf(TenantStartableWorkflows.Allowed);

    [Test]
    public void Workflows_that_touch_production_or_are_not_repo_scoped_are_not_startable_from_chat()
    {
        ModelStartableWorkflows.AllowedInputs.Keys.Should()
            .NotContain(new[] { "emergency-rollback", "incident-response", "mentorship" });
    }

    [Test]
    public void Every_allowed_input_is_one_the_workflow_actually_reads()
    {
        var sources = Directory.GetFiles(Path.Combine(ElsaRoot(), "src", "Tamma.ElsaServer", "Workflows"), "*.cs",
                SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .ToList();

        foreach (var (workflow, inputs) in ModelStartableWorkflows.AllowedInputs)
        {
            var defined = sources
                .Where(s => Regex.IsMatch(s, $@"builder\.DefinitionId\s*=\s*""{Regex.Escape(workflow)}"""))
                .ToList();
            defined.Should().ContainSingle($"'{workflow}' must be a real workflow defined in exactly one file");

            var reads = Regex.Matches(defined[0], @"GetInput(?:<[^>]+>)?\(""([A-Za-z]+)""\)")
                .Select(m => m.Groups[1].Value)
                .ToHashSet(StringComparer.Ordinal);
            inputs.Should().BeSubsetOf(reads, $"every input chat may set for '{workflow}' must be one it reads");
        }
    }

    [Test]
    public void No_allowed_input_is_policy()
    {
        foreach (var (workflow, inputs) in ModelStartableWorkflows.AllowedInputs)
        {
            foreach (var input in inputs)
            {
                NeverAllowed.Should().NotContain(n => string.Equals(n, input, StringComparison.OrdinalIgnoreCase),
                    $"'{input}' on '{workflow}' is on the deny list");
                PolicyShapes.Should().NotContain(p => p.IsMatch(input),
                    $"'{input}' on '{workflow}' looks like policy");
                ModelStartableWorkflows.IsPolicyInput(input).Should().BeFalse($"'{input}' on '{workflow}'");
            }
        }
    }

    [Test]
    public void The_registry_denies_every_name_on_the_test_deny_list()
    {
        foreach (var name in NeverAllowed)
            ModelStartableWorkflows.IsPolicyInput(name).Should().BeTrue($"'{name}' is policy");
    }

    // ── filtering ────────────────────────────────────────────────────────────

    [Test]
    public void A_workflow_not_in_the_registry_cannot_be_started()
    {
        ModelStartableWorkflows.IsStartable("document-lifecycle").Should().BeFalse();
        ModelStartableWorkflows.IsStartable("emergency-rollback").Should().BeFalse();
        ModelStartableWorkflows.IsStartable("no-such-workflow").Should().BeFalse();
        ModelStartableWorkflows.IsStartable("single-issue-cycle").Should().BeTrue();

        var act = () => ModelStartableWorkflows.Filter("document-lifecycle", Repo, new Dictionary<string, object>());
        act.Should().Throw<InvalidOperationException>();
    }

    [Test]
    public void Allowed_inputs_are_kept_and_everything_else_is_dropped_and_named()
    {
        var result = ModelStartableWorkflows.Filter("single-issue-cycle", Repo, new Dictionary<string, object>
        {
            ["issueNumber"] = 42,
            ["baseBranch"] = "main",
            ["requireProdApproval"] = false,
            ["botAssignee"] = "someone-else",
            ["acceptanceRulesJson"] = "{}",
            ["tenantId"] = "other-tenant",
            ["IssueNumber"] = 7,
            ["notAnInput"] = "x",
        });

        result.Kept.Should().BeEquivalentTo(new Dictionary<string, object> { ["issueNumber"] = 42, ["baseBranch"] = "main" });
        result.Dropped.Should().BeEquivalentTo(
            "requireProdApproval", "botAssignee", "acceptanceRulesJson", "tenantId", "IssueNumber", "notAnInput");
    }

    [Test]
    public void An_issue_id_is_kept_only_for_the_authorized_repository()
    {
        var same = ModelStartableWorkflows.Filter("research", Repo,
            new Dictionary<string, object> { ["issueId"] = "acme/shop#12", ["topic"] = "queues" });
        same.Kept.Should().ContainKey("issueId").And.ContainKey("topic");
        same.Dropped.Should().BeEmpty();

        var other = ModelStartableWorkflows.Filter("research", Repo,
            new Dictionary<string, object> { ["issueId"] = "acme/secret#3" });
        other.Kept.Should().NotContainKey("issueId");
        other.Dropped.Should().Equal("issueId");

        var notAString = ModelStartableWorkflows.Filter("research", Repo,
            new Dictionary<string, object> { ["issueId"] = 3 });
        notAString.Dropped.Should().Equal("issueId");
    }

    [Test]
    public void A_missing_input_gives_an_empty_result()
    {
        var result = ModelStartableWorkflows.Filter("issue-triage", Repo, null);
        result.Kept.Should().BeEmpty();
        result.Dropped.Should().BeEmpty();
    }

    [Test]
    public void The_refusal_names_the_workflows_chat_can_start()
    {
        var text = ModelStartableWorkflows.NotStartableReason("document-lifecycle");
        text.Should().Contain("'document-lifecycle' can't be started from chat or by the orchestrator");
        foreach (var name in ModelStartableWorkflows.AllowedInputs.Keys)
            text.Should().Contain(name);
    }

    private static string ElsaRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the test must run from within the apps/tamma-elsa tree");
        return dir!.FullName;
    }
}
