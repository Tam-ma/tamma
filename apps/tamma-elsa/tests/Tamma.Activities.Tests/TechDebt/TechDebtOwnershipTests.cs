using System.Text.Json;
using Elsa.Workflows;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Tamma.Activities.TechDebt;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.TechDebt;

/// <summary>
/// Story 41-11 — who owns a debt issue: the schedule that hands debt issues to the sweep, the
/// runs that hold a <c>tamma:triaging</c> mark, and the cleanup when a run ends badly.
/// </summary>
[TestFixture]
public class TechDebtOwnershipTests
{
    [Test]
    public void A_waiting_run_holds_its_issue_only_up_to_the_configured_limit()
    {
        var now = DateTimeOffset.UtcNow;
        var floor = MarkingRunHold.ItemDecisionWindow + MarkingRunHold.DecisionWindowMargin;
        MarkingRunHold.MaxWait(null).Should().Be(floor, "by default a run is held a little past its own decision window");
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TechDebt:MaxWaitHours"] = "48" }).Build();
        var limit = MarkingRunHold.MaxWait(config);
        limit.Should().Be(TimeSpan.FromHours(48));

        MarkingRunHold.IsLive(WorkflowSubStatus.Suspended, now.AddHours(-47), now, limit).Should().BeTrue();
        MarkingRunHold.IsLive(WorkflowSubStatus.Suspended, now.AddHours(-49), now, limit).Should().BeFalse();
        MarkingRunHold.IsLive(WorkflowSubStatus.Pending, now.AddHours(-49), now, limit).Should().BeFalse();
        MarkingRunHold.IsLive(WorkflowSubStatus.Executing, now.AddMinutes(-10), now, limit).Should().BeTrue();
        MarkingRunHold.IsLive(WorkflowSubStatus.Executing, now.AddHours(-1), now, limit).Should().BeFalse("a run mid-step for an hour has crashed");

        var bad = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TechDebt:MaxWaitHours"] = "0" }).Build();
        MarkingRunHold.MaxWait(bad).Should().Be(floor, "a limit of zero or less is ignored");
    }

    [TestCase("2")]
    [TestCase("24")]
    public void A_limit_at_or_below_the_decision_window_is_raised_past_it(string hours)
    {
        // A run at its decision gate is saved when the gate opens and waits up to the decision
        // window; a limit no longer than that would let a sweep take its issue while a person can
        // still decide.
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TechDebt:MaxWaitHours"] = hours }).Build();
        MarkingRunHold.MaxWait(config).Should().BeGreaterThan(MarkingRunHold.ItemDecisionWindow);
        MarkingRunHold.DecisionWindowMargin.Should().BePositive();
    }

    [Test]
    public void The_hold_knows_the_item_runs_decision_window()
        => MarkingRunHold.ItemDecisionWindow.Should().Be(
            TimeSpan.FromMinutes(Tamma.ElsaServer.Workflows.Helpers.LifecycleBindingHelper.DefaultDecisionExpiryMinutes),
            "the item run's gate uses the lifecycle default decision window");

    [TestCase("https://github.com/Acme/App")]
    [TestCase("https://github.com/acme/app.git")]
    [TestCase("github.com/acme/app/")]
    [TestCase(" acme/app ")]
    [TestCase("git@github.com:acme/app.git")]
    public void A_repository_url_names_the_same_run_as_owner_and_name(string repository)
    {
        MarkingRunHold.RunName("t1", repository, 7).Should().Be(MarkingRunHold.RunName("t1", "acme/app", 7));
        MarkingRunHold.SweepName("t1", repository).Should().Be(MarkingRunHold.SweepName("t1", "acme/app"));
        MarkingRunHold.TryRead(new Dictionary<string, object> { [MarkingRunHold.PropertyKey] = MarkingRunHold.Hold("t1", repository, 7) },
            "acme/app", "t1", out var n).Should().BeTrue();
        n.Should().Be(7);
    }

    [TestCase("a/x/app", "b/x/app")]
    [TestCase("http://gitea:3000/acme/app", "https://github.com/acme/app")]
    public void Two_repositories_never_share_a_sweep_or_a_run_name(string first, string second)
    {
        MarkingRunHold.SweepName("t1", first).Should().NotBe(MarkingRunHold.SweepName("t1", second));
        MarkingRunHold.RunName("t1", first, 7).Should().NotBe(MarkingRunHold.RunName("t1", second, 7));
        ClaimDebtSweepActivity.LockName("t1", first).Should().NotBe(ClaimDebtSweepActivity.LockName("t1", second));
        MarkingRunHold.TryRead(new Dictionary<string, object> { [MarkingRunHold.PropertyKey] = MarkingRunHold.Hold("t1", first, 7) },
            second, "t1", out _).Should().BeFalse();
    }

    [Test]
    public void A_sweep_is_named_for_its_tenant_and_repository()
        => MarkingRunHold.SweepName(" T1 ", "Acme/App").Should().Be(MarkingRunHold.SweepName("t1", "acme/app"));

    private static readonly Guid Tenant = Guid.Parse("0192a8b0-0000-7000-8000-000000000042");

    // ── the schedule that hands debt issues to the sweep ─────────────────

    private static ScheduledDebtSweepLookup Lookup(bool schedulerOn, params ScheduledTrigger[] rows)
    {
        var repo = new Mock<IScheduledTriggerRepository>();
        repo.Setup(r => r.ListEnabledConcreteTriggersAsync(It.Is<IReadOnlyList<Guid>>(ids => ids.Count == 1 && ids[0] == Tenant), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rows);
        var services = new ServiceCollection().AddScoped(_ => repo.Object).BuildServiceProvider();
        return new ScheduledDebtSweepLookup(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TenantScheduledTriggerOptions { Enabled = schedulerOn }));
    }

    private static ScheduledTrigger Row(string definitionId, string repository)
        => new() { TenantId = Tenant, DefinitionId = definitionId, Name = "weekly", InputJson = JsonSerializer.Serialize(new { repository }) };

    [Test]
    public async Task An_enabled_sweep_schedule_for_the_repository_hands_it_debt_issues()
        => (await Lookup(true, Row("tech-debt-triage", "Acme/App")).HasActiveSweepAsync(Tenant.ToString("D"), "acme/app", default))
            .Should().BeTrue();

    [Test]
    public async Task A_schedule_for_another_repository_or_workflow_does_not()
    {
        (await Lookup(true, Row("tech-debt-triage", "acme/other"), Row("issue-triage", "acme/app"))
            .HasActiveSweepAsync(Tenant.ToString("D"), "acme/app", default)).Should().BeFalse();
    }

    [Test]
    public async Task A_schedule_never_fires_while_the_scheduler_is_off_so_it_does_not_count()
        => (await Lookup(false, Row("tech-debt-triage", "acme/app")).HasActiveSweepAsync(Tenant.ToString("D"), "acme/app", default))
            .Should().BeFalse();

    [TestCase("")]
    [TestCase("not-a-guid")]
    public async Task No_tenant_means_no_schedule(string tenant)
        => (await Lookup(true, Row("tech-debt-triage", "acme/app")).HasActiveSweepAsync(tenant, "acme/app", default))
            .Should().BeFalse();

    // ── which issue an active run holds ──────────────────────────────────

    private static Dictionary<string, object> RunInput(string repository, string tenant, string key, string itemJson)
        => new() { ["repository"] = repository, ["tenantId"] = tenant, [key] = itemJson };

    [Test]
    public void An_item_run_and_an_issue_triage_run_name_the_issue_they_hold()
    {
        FindActiveDebtRunsActivity.TryReadRunIssue("tech-debt-item-triage",
            RunInput("acme/app", Tenant.ToString("D"), "debtItemJson", "{\"number\":7}"), "Acme/App", Tenant.ToString("D"), out var item)
            .Should().BeTrue();
        item.Should().Be(7);

        FindActiveDebtRunsActivity.TryReadRunIssue("triage-item-cycle",
            RunInput("acme/app", Tenant.ToString("D"), "itemJson", "{\"Type\":\"issue\",\"Number\":8}"), "acme/app", Tenant.ToString("D"), out var cycle)
            .Should().BeTrue();
        cycle.Should().Be(8);
    }

    [Test]
    public void A_run_in_another_repository_or_tenant_or_without_an_issue_holds_nothing_here()
    {
        FindActiveDebtRunsActivity.TryReadRunIssue("tech-debt-item-triage",
            RunInput("acme/other", Tenant.ToString("D"), "debtItemJson", "{\"number\":7}"), "acme/app", Tenant.ToString("D"), out _).Should().BeFalse();
        FindActiveDebtRunsActivity.TryReadRunIssue("tech-debt-item-triage",
            RunInput("acme/app", Guid.NewGuid().ToString("D"), "debtItemJson", "{\"number\":7}"), "acme/app", Tenant.ToString("D"), out _).Should().BeFalse();
        FindActiveDebtRunsActivity.TryReadRunIssue("triage-item-cycle",
            RunInput("acme/app", Tenant.ToString("D"), "itemJson", "{\"Type\":\"dependabot-alert\"}"), "acme/app", Tenant.ToString("D"), out _).Should().BeFalse();
        FindActiveDebtRunsActivity.TryReadRunIssue("single-issue-cycle",
            RunInput("acme/app", Tenant.ToString("D"), "itemJson", "{\"Number\":8}"), "acme/app", Tenant.ToString("D"), out _).Should().BeFalse();
    }

    // ── a run that ends badly ────────────────────────────────────────────

    [TestCase("tech-debt-item-triage", WorkflowSubStatus.Faulted, "faulted")]
    [TestCase("tech-debt-item-triage", WorkflowSubStatus.Cancelled, "cancelled")]
    [TestCase("tech-debt-triage", WorkflowSubStatus.Faulted, "faulted")]
    [TestCase("tech-debt-triage", WorkflowSubStatus.Cancelled, "cancelled")]
    public void A_faulted_or_cancelled_run_is_cleaned_up(string definitionId, WorkflowSubStatus subStatus, string outcome)
        => TechDebtRunEndedHandler.BadEnd(definitionId, WorkflowStatus.Finished, subStatus).Should().Be(outcome);

    [TestCase("tech-debt-item-triage", WorkflowStatus.Finished, WorkflowSubStatus.Finished)]
    [TestCase("tech-debt-item-triage", WorkflowStatus.Running, WorkflowSubStatus.Suspended)]
    [TestCase("triage-item-cycle", WorkflowStatus.Finished, WorkflowSubStatus.Faulted)]
    public void A_normal_end_or_another_workflow_is_left_alone(string definitionId, WorkflowStatus status, WorkflowSubStatus subStatus)
        => TechDebtRunEndedHandler.BadEnd(definitionId, status, subStatus).Should().BeNull();

    // Elsa does not save a run's inputs, so a marking run records the issue it holds in its
    // properties when it starts, and the sweep reads it back from there.
    [Test]
    public void A_marking_run_records_the_issue_it_holds_and_it_reads_back()
    {
        var properties = new Dictionary<string, object>();
        MarkingRunHold.Remember("tech-debt-item-triage", new Dictionary<string, object>
        {
            ["repository"] = "Org/Repo", ["tenantId"] = "T1", ["debtItemJson"] = "{\"number\":7}",
        }, properties);

        properties.Should().ContainKey(MarkingRunHold.PropertyKey);
        MarkingRunHold.TryRead(properties, "org/repo", "t1", out var n).Should().BeTrue();
        n.Should().Be(7);
        MarkingRunHold.TryRead(properties, "org/other", "t1", out _).Should().BeFalse("another repository's run");
        MarkingRunHold.TryRead(properties, "org/repo", "t2", out _).Should().BeFalse("another tenant's run");
    }

    [Test]
    public void A_hold_read_back_from_the_store_as_JSON_still_reads()
    {
        var properties = new Dictionary<string, object>();
        MarkingRunHold.Remember("triage-item-cycle", new Dictionary<string, object>
        {
            ["repository"] = "org/repo", ["tenantId"] = "t1", ["itemJson"] = "{\"Number\":3}",
        }, properties);
        var stored = JsonSerializer.SerializeToElement(properties[MarkingRunHold.PropertyKey]);

        MarkingRunHold.TryRead(new Dictionary<string, object> { [MarkingRunHold.PropertyKey] = stored }, "org/repo", "t1", out var n)
            .Should().BeTrue();
        n.Should().Be(3);
    }

    [Test]
    public void Other_workflows_and_runs_without_an_issue_record_nothing()
    {
        var properties = new Dictionary<string, object>();
        MarkingRunHold.Remember("issue-triage", new Dictionary<string, object>
        {
            ["repository"] = "org/repo", ["tenantId"] = "t1", ["itemJson"] = "{\"Number\":3}",
        }, properties);
        MarkingRunHold.Remember("tech-debt-item-triage", new Dictionary<string, object>
        {
            ["repository"] = "org/repo", ["tenantId"] = "t1",
        }, properties);

        properties.Should().BeEmpty();
        MarkingRunHold.TryRead(properties, "org/repo", "t1", out _).Should().BeFalse();
    }
}
