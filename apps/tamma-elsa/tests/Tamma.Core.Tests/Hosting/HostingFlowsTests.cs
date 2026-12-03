using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Debugging;
using Tamma.Core.Hosting;

namespace Tamma.Core.Tests.Hosting;

[TestFixture]
public class HostingFlowsTests
{
    private const string GoodPlan = """
        {
          "host": "Hetzner VPS with Docker Compose",
          "secretStore": "GitHub environment secrets",
          "environments": [
            {"name": "prod", "domain": "app.example.com", "secrets": ["DATABASE_URL", "STRIPE_KEY"]},
            {"name": "dev", "domain": "dev.example.com", "secrets": ["DATABASE_URL"]},
            {"name": "staging", "domain": "", "secrets": []}
          ],
          "monthlyCost": "about $25 per month",
          "missing": ["backup", "logging", "unknown-thing"],
          "summary": "The repo already ships a compose file."
        }
        """;

    // ── Access table ──

    [TestCase("local", DebugAccess.Auto)]
    [TestCase("dev", DebugAccess.Ask)]
    [TestCase("qa", DebugAccess.Ask)]
    [TestCase("staging", DebugAccess.Human)]
    [TestCase("prod", DebugAccess.Human)]
    [TestCase("", DebugAccess.Human)]
    [TestCase("production-eu", DebugAccess.Human)]
    public void AccessTable_UnlabelledIsProd_AndProdIsNeverAutomatic(string env, DebugAccess expected)
    {
        HostingAccess.Change(env).Should().Be(expected);
        HostingAccess.NeedsPerson(env).Should().Be(expected != DebugAccess.Auto);
    }

    [TestCase(null, "setup")]
    [TestCase("", "setup")]
    [TestCase("Apply", "apply")]
    [TestCase("delete", null)]
    public void Mode_Normalizes(string? input, string? expected)
        => HostingFlows.Mode.Normalize(input).Should().Be(expected);

    // ── Plan ──

    [Test]
    public void ParsePlan_OrdersEnvironments_AndKeepsKnownPracticesOnly()
    {
        var plan = HostingFlows.ParsePlan(GoodPlan)!;
        plan.Should().NotBeNull();
        plan.Environments.Select(e => e.Name).Should().Equal("dev", "staging", "prod");
        plan.Environments.Single(e => e.Name == "prod").Secrets.Should().Equal("DATABASE_URL", "STRIPE_KEY");
        plan.Missing.Should().Equal("backup", "logging");
        plan.Host.Should().Be("Hetzner VPS with Docker Compose");
    }

    [Test]
    public void ParsePlan_UnlabelledEnvironmentIsProd()
    {
        var plan = HostingFlows.ParsePlan("""{"host":"h","environments":[{"name":"","secrets":[]}]}""")!;
        plan.Environments.Single().Name.Should().Be("prod");
    }

    [TestCase("""{"host":"h","environments":[{"name":"prod","secrets":["ghp_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}]}""")]
    [TestCase("""{"host":"h","environments":[{"name":"prod","secrets":["postgres://u:p@db/x"]}]}""")]
    [TestCase("""{"host":"h","environments":[{"name":"prod","secrets":["has space"]}]}""")]
    [TestCase("""{"host":"h","environments":[{"name":"prod","domain":"not a domain"}]}""")]
    [TestCase("""{"host":"h","environments":[{"name":"prod"},{"name":"production"}]}""")]
    [TestCase("""{"host":"h","environments":[{"name":"prod","domain":"xoxb-123456789012-abcdef.example.com"}]}""")]
    [TestCase("""{"host":"h","environments":[]}""")]
    [TestCase("""{"environments":[{"name":"prod"}]}""")]
    [TestCase("""{"host":"h","summary":"contact jane@example.com","environments":[{"name":"prod"}]}""")]
    [TestCase("not json")]
    [TestCase(null)]
    public void ParsePlan_FailsClosed(string? json) => HostingFlows.ParsePlan(json).Should().BeNull();

    [Test]
    public void PullRequestBody_HasSecretNames_GatesAndCost_NeverValues()
    {
        var plan = HostingFlows.ParsePlan(GoodPlan)!;
        var body = HostingFlows.PullRequestBody(plan, null);
        body.Should().Contain("Hosting setup");
        body.Should().Contain("`DATABASE_URL`").And.Contain("`STRIPE_KEY`");
        body.Should().Contain("about $25 per month");
        body.Should().Contain("Tamma never merges it");
        body.Should().Contain("| prod | app.example.com |");
        body.Should().Contain("a person's approval");
        HostingFlows.PullRequestBody(plan, "add a staging domain").Should().Contain("Hosting change");
    }

    [Test]
    public void WriteRunJson_CarriesThePlan_AndForbidsSecretValuesAndLiveChanges()
    {
        var json = HostingFlows.WriteRunJson(HostingFlows.ParsePlan(GoodPlan)!, "resize the worker");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("plan").GetProperty("environments").GetArrayLength().Should().Be(3);
        doc.RootElement.GetProperty("request").GetString().Should().Be("resize the worker");
        var instructions = doc.RootElement.GetProperty("instructions").GetString()!;
        instructions.Should().Contain(".tamma/config.json").And.Contain("never write a secret value");
        instructions.Should().Contain("Do not apply anything to a live environment");
    }

    [Test]
    public void PlanRunJson_LetsTheAgentPickTheHost()
    {
        var instructions = JsonDocument.Parse(HostingFlows.PlanRunJson(null)).RootElement.GetProperty("instructions").GetString()!;
        instructions.Should().Contain("already uses").And.Contain("never read, print or copy a secret value");
        instructions.Should().Contain("do not build a substitute");
    }

    // ── Secret check ──

    [Test]
    public void ParseSecretsCheck_CountsMissingNames()
    {
        var check = HostingFlows.ParseSecretsCheck(
            """{"secretStore":"Doppler","environments":[{"name":"prod","missingSecrets":["STRIPE_KEY"]},{"name":"dev","missingSecrets":[]}]}""")!;
        check.Environments.Select(e => e.Environment).Should().Equal("dev", "prod");
        check.MissingCount.Should().Be(1);

        var issue = HostingFlows.MissingSecretsIssueJson(check);
        issue.Should().Contain("STRIPE_KEY").And.Contain("tamma:hosting").And.Contain("mode: apply");
    }

    [Test]
    public void ParseSecretsCheck_FailsClosed_OnValuesAndUncheckedEnvironments()
    {
        HostingFlows.ParseSecretsCheck("""{"environments":[{"name":"dev","missingSecrets":[]},{"name":"prod"}]}""")
            .Should().BeNull("an environment without the list was not checked");
        HostingFlows.ParseSecretsCheck("""{"environments":[{"name":"prod","missingSecrets":null}]}""").Should().BeNull();
        HostingFlows.ParseSecretsCheck("""{"environments":[{"name":"dev","missingSecrets":["sk-live: abc"]}]}""").Should().BeNull();
        HostingFlows.ParseSecretsCheck("""{"environments":[]}""").Should().BeNull();
    }

    // ── Verify ──

    [Test]
    public void ParseVerify_FailsAnythingNotOk_AndNeedsEveryEnvironment()
    {
        var report = """
            {"environments":[
              {"name":"dev","dns":"ok","tls":"ok","health":"ok"},
              {"name":"staging","dns":"none","tls":"none","health":"ok"},
              {"name":"prod","dns":"failed","tls":"ok","health":"ok","note":"point app.example.com at the server"}
            ]}
            """;
        var checks = HostingFlows.ParseVerify(report, HostingFlows.PipelineEnvironments)!;
        checks.Select(c => c.Ok).Should().Equal(true, true, false);
        checks[2].Failed.Should().Be("DNS");
        HostingFlows.DomainIssueJson(checks.Where(c => !c.Ok)).Should().Contain("point app.example.com");

        HostingFlows.ParseVerify("""{"environments":[{"name":"dev","dns":"ok","tls":"ok","health":"ok"}]}""",
            HostingFlows.PipelineEnvironments).Should().BeNull("staging and prod are missing");
        HostingFlows.ParseVerify("""{"environments":[{"name":"prod","dns":"failed","tls":"ok","health":"ok"},{"name":"production","dns":"ok","tls":"ok","health":"ok"}]}""",
            new[] { "prod" }).Should().BeNull("two rows for one environment");
    }

    [Test]
    public void PipelineCovers_NeedsDevStagingAndProd()
    {
        HostingFlows.PipelineCovers(new[] { "dev", "qa", "staging", "prod" }).Should().BeTrue();
        HostingFlows.PipelineCovers(new[] { "staging", "prod" }).Should().BeFalse();
    }

    // ── Findings ──

    [Test]
    public void PracticeFindings_LoggingGoesToObservability()
    {
        var json = HostingFlows.PracticeFindingsJson(new[] { "backup", "logging", "ci" });
        var items = JsonDocument.Parse(json).RootElement.EnumerateArray().ToList();
        items.Should().HaveCount(3);
        items[1].GetProperty("labels")[0].GetString().Should().Be("tamma:observability");
        items[0].GetProperty("labels")[0].GetString().Should().Be("tamma:hosting");
    }

    [Test]
    public void MergeDrafts_JoinsArrays_AndIgnoresEmpty()
    {
        var a = HostingFlows.PracticeFindingsJson(new[] { "ci" });
        var b = HostingFlows.PracticeFindingsJson(new[] { "backup" });
        JsonDocument.Parse(HostingFlows.MergeDrafts(a, null, "", b)).RootElement.GetArrayLength().Should().Be(2);
        HostingFlows.MergeDrafts(null, "").Should().BeEmpty();
    }

    [TestCase("DATABASE_URL", true)]
    [TestCase("prod/stripe.key", true)]
    [TestCase("", false)]
    [TestCase("1BAD", false)]
    [TestCase("a=b", false)]
    public void IsSecretName(string name, bool ok) => HostingFlows.IsSecretName(name).Should().Be(ok);

    [Test]
    public void Events_FailuresAreMarked()
    {
        HostingEvents.IsFailure(HostingEvents.SecretMissing).Should().BeTrue();
        HostingEvents.IsFailure(HostingEvents.SetupCompleted).Should().BeFalse();
        HostingEvents.IsFailure(HostingEvents.ConfigChanged).Should().BeFalse();
    }
}
