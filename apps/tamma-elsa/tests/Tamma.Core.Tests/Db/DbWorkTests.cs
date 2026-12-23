using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Actions;
using Tamma.Core.Db;

namespace Tamma.Core.Tests.Db;

[TestFixture]
public class DbWorkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [TestCase("local", "local")]
    [TestCase("Dev", "dev")]
    [TestCase("development", "dev")]
    [TestCase("qa", "qa")]
    [TestCase("stage", "staging")]
    [TestCase(" STAGING ", "staging")]
    [TestCase("prod", "prod")]
    [TestCase("production", "prod")]
    [TestCase("", "prod")]
    [TestCase(null, "prod")]
    [TestCase("uat", "prod")]
    public void Environment_Unlabelled_Or_Unknown_CountsAsProd(string? input, string expected)
        => DbEnvironments.Normalize(input).Should().Be(expected);

    [TestCase("read", "read")]
    [TestCase("UPDATE", "update")]
    [TestCase("delete", "delete")]
    [TestCase("migration", "migration")]
    [TestCase("schema-change", "migration")]
    [TestCase("apply", "apply")]
    [TestCase("drop", "")]
    [TestCase(null, "")]
    public void Kind_SchemaChange_IsAMigration_UnknownIsEmpty(string? input, string expected)
        => DbKinds.Normalize(input).Should().Be(expected);

    [TestCase("read", "local", null)]
    [TestCase("update", "local", null)]
    [TestCase("read", "prod", "effect:db.read")]
    [TestCase("update", "dev", "effect:db.write.dev")]
    [TestCase("delete", "prod", "effect:db.write.prod")]
    [TestCase("migration", "staging", "effect:db.migrate.staging")]
    [TestCase("apply", "qa", "effect:db.migrate.qa")]
    public void GateKey_FollowsTheAccessTable(string kind, string env, string? expected)
        => DbAccess.GateKey(kind, env).Should().Be(expected);

    [Test]
    public void EveryGateKey_IsACatalogRow()
    {
        foreach (var env in new[] { "dev", "qa", "staging", "prod" })
            foreach (var kind in new[] { "read", "update", "delete", "migration", "apply" })
            {
                var key = DbAccess.GateKey(kind, env)!;
                ActionCatalog.ByKey.Keys.Select(k => k.ToWire()).Should().Contain(key);
            }
    }

    [Test]
    public void ProdWrites_SitAboveStaging_AboveDev()
    {
        int Level(string wire) => ActionCatalog.All.Single(d => d.Key.ToWire() == wire).DefaultMinAutonomy;
        Level("effect:db.write.prod").Should().BeGreaterThan(Level("effect:db.write.staging"));
        Level("effect:db.write.staging").Should().BeGreaterThan(Level("effect:db.write.dev"));
        Level("effect:db.migrate.prod").Should().BeGreaterThan(Level("effect:db.migrate.staging"));
        Level("effect:db.read").Should().BeLessThan(Level("effect:db.write.dev"));
    }

    [TestCase("TAMMA_DB_PROD", true)]
    [TestCase("TAMMA_DB_STAGING_RO", true)]
    [TestCase("tamma_db_prod", false)]
    [TestCase("DATABASE_URL", false)]
    [TestCase("TAMMA_DB_", false)]
    [TestCase("TAMMA_DB_PROD_ADMIN", false)]
    [TestCase("TAMMA_DB_CREDENTIAL", false)]
    [TestCase("TAMMA_DB_A-B", false)]
    [TestCase("postgres://u:p@h/db", false)]
    [TestCase(null, false)]
    public void CredentialName_IsANameNeverAValue(string? name, bool ok)
        => DbAccess.IsValidCredentialName(name).Should().Be(ok);

    [TestCase("TAMMA_DB_PROD", "prod", true)]
    [TestCase("TAMMA_DB_PROD_RO", "prod", true)]
    [TestCase("TAMMA_DB_LOCAL", "local", true)]
    [TestCase("TAMMA_DB_PROD", "local", false)]
    [TestCase("TAMMA_DB_PROD_ADMIN", "prod", false)]
    [TestCase("TAMMA_DB_PROD_RO", "staging", false)]
    [TestCase("TAMMA_DB_PRODUCTION", "prod", false)]
    [TestCase("TAMMA_DB_STAGING", "prod", false)]
    [TestCase("TAMMA_DB_DEV", "staging", false)]
    public void Credential_MustBelongToTheGatedEnvironment(string name, string env, bool ok)
        => DbAccess.CredentialMatchesEnvironment(name, env).Should().Be(ok);

    [TestCase("update", "prod", true)]
    [TestCase("delete", "prod", true)]
    [TestCase("migration", "prod", true)]
    [TestCase("apply", "prod", true)]
    [TestCase("read", "prod", false)]
    [TestCase("update", "staging", false)]
    public void ProdChanges_AlwaysWaitForAPerson(string kind, string env, bool human)
        => DbAccess.AlwaysNeedsHuman(kind, env).Should().Be(human);

    [Test]
    public void ApplyMatches_OnlyTheCountedMigrations_WithAMatchingSchema()
    {
        var pre = new DbPreflightReport(2, new DbBackup(true, Now));
        DbWork.ApplyMatches(pre, new DbApplyReport(2, true, false, "")).Should().BeTrue();
        DbWork.ApplyMatches(pre, new DbApplyReport(3, true, false, "")).Should().BeFalse("a migration merged after the approval");
        DbWork.ApplyMatches(pre, new DbApplyReport(2, false, false, "")).Should().BeFalse();
        DbWork.ApplyMatches(null, new DbApplyReport(2, true, false, "")).Should().BeFalse();
    }

    [Test]
    public void ApplyPlan_CarriesThePreflightCount()
        => JsonNode.Parse(DbWork.StepPlanJson(DbWork.StepApply, "apply", "prod", "TAMMA_DB_PROD", "", null, 2))!["expectedRows"]!
            .GetValue<int>().Should().Be(2);

    [Test]
    public void Backup_OnlyStagingAndProd_NeedARecentOne()
    {
        DbWork.BackupOk("dev", null, Now).Should().BeTrue();
        DbWork.BackupOk("qa", null, Now).Should().BeTrue();
        DbWork.BackupOk("staging", null, Now).Should().BeFalse();
        DbWork.BackupOk("prod", new DbBackup(true, Now.AddHours(-2)), Now).Should().BeTrue();
        DbWork.BackupOk("prod", new DbBackup(true, Now.AddHours(-25)), Now).Should().BeFalse();
        DbWork.BackupOk("prod", new DbBackup(true, null), Now).Should().BeFalse();
        DbWork.BackupOk("prod", new DbBackup(false, Now), Now).Should().BeFalse();
    }

    [Test]
    public void StepPlan_CarriesTheCredentialName_AndTheReadOnlyFlags()
    {
        var plan = JsonNode.Parse(DbWork.StepPlanJson(DbWork.StepRead, "read", "prod", "TAMMA_DB_PROD", "count users"))!;
        plan["credentialName"]!.GetValue<string>().Should().Be("TAMMA_DB_PROD");
        plan["readOnly"]!.GetValue<bool>().Should().BeTrue();
        plan["noUserDataColumns"]!.GetValue<bool>().Should().BeTrue();
        plan["needsBackupCheck"]!.GetValue<bool>().Should().BeFalse();
        plan["statement"].Should().BeNull();

        var write = JsonNode.Parse(DbWork.StepPlanJson(DbWork.StepWrite, "update", "staging", "TAMMA_DB_STG", "fix", "UPDATE t SET a=1", 3))!;
        write["readOnly"]!.GetValue<bool>().Should().BeFalse();
        write["statement"]!.GetValue<string>().Should().Be("UPDATE t SET a=1");
        write["expectedRows"]!.GetValue<int>().Should().Be(3);

        var dry = JsonNode.Parse(DbWork.StepPlanJson(DbWork.StepDryRun, "update", "staging", "TAMMA_DB_STG", "fix"))!;
        dry["needsBackupCheck"]!.GetValue<bool>().Should().BeTrue();
        dry["readOnly"]!.GetValue<bool>().Should().BeTrue();
    }

    [Test]
    public void ParseDryRun_ReadsTheReport_AndTheBackup()
    {
        var r = DbWork.ParseDryRun("{\"statement\":\" DELETE FROM t WHERE id=1 \",\"rowsAffected\":1,\"tables\":[\"t\"],\"backup\":{\"found\":true,\"takenAt\":\"2026-12-02T10:00:00Z\"}}");
        r.Should().NotBeNull();
        r!.Statement.Should().Be("DELETE FROM t WHERE id=1");
        r.RowsAffected.Should().Be(1);
        r.Tables.Should().Equal("t");
        r.Backup.IsRecent(Now).Should().BeTrue();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("{\"rowsAffected\":1}")]
    [TestCase("{\"statement\":\"x\",\"rowsAffected\":-1}")]
    [TestCase("{\"statement\":\"x\",\"rowsAffected\":\"one\"}")]
    public void ParseDryRun_Unreadable_IsNull(string? json)
        => DbWork.ParseDryRun(json).Should().BeNull();

    [Test]
    public void ParseDryRun_NoBackupBlock_MeansNoBackup()
        => DbWork.ParseDryRun("{\"statement\":\"x\",\"rowsAffected\":0}")!.Backup.Found.Should().BeFalse();

    [Test]
    public void WriteMatches_OnlyWhenCommittedWithTheSameRowCount()
    {
        var dry = new DbDryRunReport("x", 3, [], new DbBackup(false, null));
        DbWork.WriteMatches(dry, new DbWriteReport(3, true)).Should().BeTrue();
        DbWork.WriteMatches(dry, new DbWriteReport(4, true)).Should().BeFalse();
        DbWork.WriteMatches(dry, new DbWriteReport(3, false)).Should().BeFalse();
        DbWork.WriteMatches(null, new DbWriteReport(3, true)).Should().BeFalse();
        DbWork.WriteMatches(dry, null).Should().BeFalse();
    }

    [Test]
    public void ParseMigration_PassNeedsFiles_AndDataLossDefaultsToTrue()
    {
        DbWork.ParseMigration("{\"plan\":\"add col\",\"files\":[],\"roundTrip\":\"pass\"}").Should().BeNull();
        var ok = DbWork.ParseMigration("{\"plan\":\"add col\",\"files\":[\"m/001.sql\"],\"roundTrip\":\"PASS\"}");
        ok!.RoundTripPassed.Should().BeTrue();
        ok.DataLoss.Should().BeTrue("an unstated data-loss flag fails closed");
        DbWork.ParseMigration("{\"files\":[],\"roundTrip\":\"fail\",\"detail\":\"down failed\"}")!.RoundTripPassed.Should().BeFalse();
        DbWork.ParseMigration("{\"files\":[\"a\"],\"roundTrip\":\"maybe\"}").Should().BeNull();
    }

    [Test]
    public void ParseReview_AnApprovalWithConcerns_IsNotAnApproval()
    {
        DbWork.ParseReview("{\"decision\":\"approve\",\"concerns\":[]}")!.Approved.Should().BeTrue();
        DbWork.ParseReview("{\"decision\":\"approve\",\"concerns\":[\"drops a column\"]}")!.Approved.Should().BeFalse();
        DbWork.ParseReview("{\"decision\":\"concerns\",\"concerns\":[\"x\"]}")!.Approved.Should().BeFalse();
        DbWork.ParseReview("{\"decision\":\"lgtm\"}").Should().BeNull();
    }

    [Test]
    public void ParsePreflight_And_ParseApply()
    {
        DbWork.ParsePreflight("{\"pending\":2,\"backup\":{\"found\":true,\"takenAt\":\"2026-12-02T11:00:00Z\"}}")!
            .Pending.Should().Be(2);
        DbWork.ParsePreflight("{\"pending\":-1}").Should().BeNull();
        var applied = DbWork.ParseApply("{\"applied\":2,\"schemaMatches\":true}");
        applied!.Applied.Should().Be(2);
        applied.RolledBack.Should().BeFalse();
        DbWork.ParseApply("{\"applied\":2}").Should().BeNull();
    }

    [Test]
    public void ParseRead_NeedsARowCount()
    {
        DbWork.ParseRead("{\"rowCount\":12,\"answer\":\"12 users signed up today\"}")!.RowCount.Should().Be(12);
        DbWork.ParseRead("{\"answer\":\"x\"}").Should().BeNull();
    }

    [Test]
    public void ApprovalComment_NamesTheEnvironment_TheStatement_AndHowToAnswer()
    {
        var dry = new DbDryRunReport("UPDATE t SET a=1 WHERE id=7", 1, ["t"], new DbBackup(true, Now));
        var text = DbWork.ApprovalComment(DbWork.StepWrite, "prod", "acme/app", 42, "ab12cd34", dry, null);
        text.Should().Contain("`prod`").And.Contain("**1** row(s) in `t`.").And.Contain("UPDATE t SET a=1 WHERE id=7");
        text.Should().Contain("/api/adl/db-approval/resume").And.Contain("\"issueNumber\":42").And.Contain("\"approvalId\":\"ab12cd34\"");

        DbWork.ApprovalComment(DbWork.StepApply, "staging", "acme/app", 42, "ab12cd34", null, new DbPreflightReport(3, new DbBackup(true, Now)))
            .Should().Contain("**3** merged migration(s)");
    }

    [Test]
    public void BackupFinding_SaysTammaKeepsNoCopy()
    {
        var (title, body) = DbWork.BackupFinding("prod", 9, new DbBackup(true, Now.AddDays(-3)));
        title.Should().Be("No recent database backup in prod");
        body.Should().Contain("issue #9").And.Contain("does not copy rows itself").And.Contain("2026-11-29");
        DbWork.BackupFinding("staging", 9, null).Body.Should().Contain("No backup was found.");
    }

    [Test]
    public void Events_FailureTypes_AndOutcomes()
    {
        DbEvents.IsFailure(DbEvents.BackupMissing).Should().BeTrue();
        DbEvents.IsFailure(DbEvents.AccessDenied).Should().BeTrue();
        DbEvents.IsFailure(DbEvents.WriteSucceeded).Should().BeFalse();
        DbEvents.IsFailure(DbEvents.Completed).Should().BeFalse();
        DbOutcome.IsFailure(DbOutcome.Done).Should().BeFalse();
        DbOutcome.IsFailure(DbOutcome.NoBackup).Should().BeTrue();
        DbOutcome.IsFailure(null).Should().BeTrue();
    }

    [Test]
    public void MigrationAndReviewPlans_CarryWhatTheAgentNeeds()
    {
        var plan = JsonNode.Parse(DbWork.MigrationPlanJson("add a column", "prod", "main", 2, "down step failed"))!;
        plan["attempt"]!.GetValue<int>().Should().Be(2);
        plan["previousProblem"]!.GetValue<string>().Should().Be("down step failed");
        JsonNode.Parse(DbWork.MigrationPlanJson("x", "dev", "main", 1, " "))!["previousProblem"].Should().BeNull();

        var review = JsonNode.Parse(DbWork.ReviewPlanJson("x", "main", "tamma/db-1",
            new DbMigrationReport("p", ["m/1.sql"], true, false, "")))!;
        review["files"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal("m/1.sql");
        review["branchName"]!.GetValue<string>().Should().Be("tamma/db-1");
    }
}
