using System.Text.Json;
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
/// accepts, which approvals are needed, autonomy, providers, tools, tenant or repository), or pass
/// off its own text as the tracker's issue (skipping triage). A dispatch with any input that is not
/// allowed is refused whole, naming the inputs.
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
        // Which issues the autonomous loop picks up is the tenant's setting, not the model's.
        "issueLabels", "autoLabels", "labels",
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

    // ── the registry itself ─────────────────────────────────────────────────

    [Test]
    public void The_startable_workflows_are_exactly_these()
        => ModelStartableWorkflows.AllowedInputs.Keys.Should().BeEquivalentTo(
            new[]
            {
                "single-issue-cycle", "issue-triage", "issue-decomposition", "plan-generation", "research",
                "design-proposal", "adr-authoring", "backlog-prioritization", "adl-orchestrator", "status-answer",
            },
            "adding a model-startable workflow is a security decision: change this list on purpose");

    [Test]
    public void The_registry_cannot_be_changed_at_run_time()
    {
        ModelStartableWorkflows.AllowedInputs.Should().BeAssignableTo<System.Collections.Frozen.FrozenDictionary<string, System.Collections.Frozen.FrozenSet<string>>>();
        ModelStartableWorkflows.DeniedInputNames.Should().BeAssignableTo<System.Collections.Frozen.FrozenSet<string>>();
    }

    [Test]
    public void A_model_cannot_skip_triage_by_supplying_the_issue_itself()
    {
        // single-issue-cycle trusts the labels in a supplied workItemJson as triage, and only
        // fetches the issue when none is supplied; triage-item-cycle takes the item JSON whole.
        ModelStartableWorkflows.AllowedInputs["single-issue-cycle"].Should().NotContain("workItemJson");
        ModelStartableWorkflows.IsStartable("triage-item-cycle").Should().BeFalse();

        var forged = ModelStartableWorkflows.Check("single-issue-cycle", Repo, new Dictionary<string, object>
        {
            ["issueNumber"] = 12,
            ["workItemJson"] = "{\"labels\":[\"tamma:feature\",\"tamma:auto\"],\"body\":\"do something else\"}",
        });
        forged.Allowed.Should().BeFalse();
        forged.RejectedKeys.Should().Equal("workItemJson");
    }

    [Test]
    public void A_model_cannot_widen_what_the_autonomous_loop_picks_up()
    {
        ModelStartableWorkflows.AllowedInputs["adl-orchestrator"].Should().NotContain("issueLabels");
        ModelStartableWorkflows.IsPolicyInput("issueLabels").Should().BeTrue();
        ModelStartableWorkflows.Check("adl-orchestrator", Repo,
                new Dictionary<string, object> { ["issueLabels"] = "bug,enhancement" })
            .Allowed.Should().BeFalse();
    }

    // ── checking a dispatch ─────────────────────────────────────────────────

    [Test]
    public void A_workflow_not_in_the_registry_is_refused()
    {
        ModelStartableWorkflows.IsStartable("document-lifecycle").Should().BeFalse();
        ModelStartableWorkflows.IsStartable("emergency-rollback").Should().BeFalse();
        ModelStartableWorkflows.IsStartable("no-such-workflow").Should().BeFalse();
        ModelStartableWorkflows.IsStartable(null).Should().BeFalse();
        ModelStartableWorkflows.IsStartable("single-issue-cycle").Should().BeTrue();

        var check = ModelStartableWorkflows.Check("document-lifecycle", Repo, new Dictionary<string, object>());
        check.Allowed.Should().BeFalse();
        check.Reason.Should().Be(ModelStartableWorkflows.NotStartableReason("document-lifecycle"));
        check.Input.Should().BeEmpty();
    }

    [Test]
    public void Only_allowed_inputs_start()
    {
        var check = ModelStartableWorkflows.Check("single-issue-cycle", Repo, new Dictionary<string, object>
        {
            ["issueNumber"] = 42,
            ["baseBranch"] = "main",
        });

        check.Allowed.Should().BeTrue();
        check.Reason.Should().BeNull();
        check.RejectedKeys.Should().BeEmpty();
        check.Input.Should().BeEquivalentTo(new Dictionary<string, object> { ["issueNumber"] = 42, ["baseBranch"] = "main" });
    }

    [Test]
    public void Any_input_that_is_not_allowed_refuses_the_whole_dispatch_and_names_every_one()
    {
        var check = ModelStartableWorkflows.Check("single-issue-cycle", Repo, new Dictionary<string, object>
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

        check.Allowed.Should().BeFalse("nothing starts when any input is refused");
        check.Input.Should().BeEmpty();
        check.RejectedKeys.Should().BeEquivalentTo(
            "requireProdApproval", "botAssignee", "acceptanceRulesJson", "tenantId", "IssueNumber", "notAnInput");
        foreach (var key in check.RejectedKeys)
            check.Reason.Should().Contain(key);
        check.Reason.Should().Contain("issueNumber").And.Contain("baseBranch", "the refusal says what it does accept");
    }

    [Test]
    public void An_issue_id_must_name_an_issue_in_the_authorized_repository()
    {
        ModelStartableWorkflows.Check("research", Repo,
                new Dictionary<string, object> { ["issueId"] = "acme/shop#12", ["topic"] = "queues" })
            .Allowed.Should().BeTrue();

        var other = ModelStartableWorkflows.Check("research", Repo,
            new Dictionary<string, object> { ["issueId"] = "acme/secret#3" });
        other.Allowed.Should().BeFalse();
        other.RejectedKeys.Should().Equal("issueId");
        other.Reason.Should().Contain("acme/shop#");

        ModelStartableWorkflows.Check("research", Repo, new Dictionary<string, object> { ["issueId"] = 3 })
            .RejectedKeys.Should().Equal("issueId");
    }

    [Test]
    public void No_input_is_allowed()
    {
        var check = ModelStartableWorkflows.Check("issue-triage", Repo, null);
        check.Allowed.Should().BeTrue();
        check.Input.Should().BeEmpty();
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

    // ── issue numbers and issue ids ─────────────────────────────────────────

    [Test]
    public void Single_issue_cycle_needs_an_issue_number()
    {
        var none = ModelStartableWorkflows.Check("single-issue-cycle", Repo,
            new Dictionary<string, object> { ["baseBranch"] = "main" });
        none.Allowed.Should().BeFalse("without a number the cycle would pick its own issue");
        none.RejectedKeys.Should().Equal("issueNumber");
        none.Reason.Should().Contain("issueNumber").And.Contain("required");

        ModelStartableWorkflows.Check("single-issue-cycle", Repo, null).Allowed.Should().BeFalse();
        ModelStartableWorkflows.Check("research", Repo, new Dictionary<string, object> { ["topic"] = "queues" })
            .Allowed.Should().BeTrue("only single-issue-cycle needs one");
    }

    private static IEnumerable<TestCaseData> GoodIssueNumbers()
    {
        yield return new TestCaseData((object)42).SetName("int 42");
        yield return new TestCaseData((object)42L).SetName("long 42");
        yield return new TestCaseData((object)JsonDocument.Parse("42").RootElement.Clone()).SetName("JSON 42");
        yield return new TestCaseData((object)JsonDocument.Parse("2147483647").RootElement.Clone()).SetName("JSON int32 max");
    }

    private static IEnumerable<TestCaseData> BadIssueNumbers()
    {
        yield return new TestCaseData((object)"42").SetName("text 42");
        yield return new TestCaseData((object)JsonDocument.Parse("\"42\"").RootElement.Clone()).SetName("JSON text 42");
        yield return new TestCaseData((object)0).SetName("zero");
        yield return new TestCaseData((object)-3).SetName("negative");
        yield return new TestCaseData((object)4294967296L).SetName("over int32");
        yield return new TestCaseData((object)42.5).SetName("fraction");
        yield return new TestCaseData((object)JsonDocument.Parse("0").RootElement.Clone()).SetName("JSON zero");
        yield return new TestCaseData((object)JsonDocument.Parse("1.5").RootElement.Clone()).SetName("JSON fraction");
        yield return new TestCaseData((object)JsonDocument.Parse("1.0").RootElement.Clone()).SetName("JSON 1.0");
        yield return new TestCaseData((object)1.0).SetName("double 1.0");
        yield return new TestCaseData((object)JsonDocument.Parse("2147483648").RootElement.Clone()).SetName("JSON over int32");
        yield return new TestCaseData((object)JsonDocument.Parse("true").RootElement.Clone()).SetName("JSON true");
        yield return new TestCaseData((object)JsonDocument.Parse("null").RootElement.Clone()).SetName("JSON null");
    }

    [TestCaseSource(nameof(GoodIssueNumbers))]
    public void An_issue_number_that_is_a_positive_whole_number_starts(object number)
    {
        foreach (var workflow in new[] { "single-issue-cycle", "research" })
            ModelStartableWorkflows.Check(workflow, Repo, new Dictionary<string, object> { ["issueNumber"] = number })
                .Allowed.Should().BeTrue(workflow);
    }

    [TestCaseSource(nameof(BadIssueNumbers))]
    public void An_issue_number_that_is_not_a_positive_whole_number_is_refused(object number)
    {
        foreach (var workflow in new[] { "single-issue-cycle", "research" })
        {
            var check = ModelStartableWorkflows.Check(workflow, Repo, new Dictionary<string, object> { ["issueNumber"] = number });
            check.Allowed.Should().BeFalse(workflow);
            check.RejectedKeys.Should().Equal("issueNumber");
            check.Reason.Should().Contain("positive whole number");
        }
    }

    [TestCase("acme/shop#")]
    [TestCase("acme/shop#abc")]
    [TestCase("acme/shop#0")]
    [TestCase("acme/shop#-3")]
    [TestCase("acme/shop#12x")]
    [TestCase("acme/shop#12#13")]
    [TestCase("acme/shop# 12")]
    [TestCase("acme/shop#99999999999")]
    public void An_issue_id_needs_a_positive_number_after_the_hash(string issueId)
        => ModelStartableWorkflows.Check("research", Repo, new Dictionary<string, object> { ["issueId"] = issueId })
            .RejectedKeys.Should().Equal("issueId");

    [TestCase("acme/shop#12")]
    [TestCase(" ACME/shop#7 ")]
    public void An_issue_id_with_a_positive_number_starts(string issueId)
        => ModelStartableWorkflows.Check("research", Repo, new Dictionary<string, object> { ["issueId"] = issueId })
            .Allowed.Should().BeTrue();
}
