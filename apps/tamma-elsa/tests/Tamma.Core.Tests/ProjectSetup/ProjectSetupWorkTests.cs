using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.ProjectSetup;

namespace Tamma.Core.Tests.ProjectSetup;

[TestFixture]
public class ProjectSetupWorkTests
{
    [TestCase(new[] { "Widgets.sln", "src" }, "csharp")]
    [TestCase(new[] { "api.csproj" }, "csharp")]
    [TestCase(new[] { "go.mod", "main.go" }, "go")]
    [TestCase(new[] { "Cargo.toml" }, "rust")]
    [TestCase(new[] { "pubspec.yaml" }, "dart-flutter")]
    [TestCase(new[] { "build.gradle.kts" }, "kotlin")]
    [TestCase(new[] { "pom.xml" }, "java")]
    [TestCase(new[] { "Gemfile" }, "ruby-rails")]
    [TestCase(new[] { "composer.json" }, "php-laravel")]
    [TestCase(new[] { "manage.py", "requirements.txt" }, "python-django")]
    [TestCase(new[] { "pyproject.toml" }, "python")]
    [TestCase(new[] { "package.json", "vite.config.ts" }, "typescript-react")]
    [TestCase(new[] { "package.json", "app.json" }, "typescript-react-native")]
    [TestCase(new[] { "package.json", "tsconfig.json" }, "typescript-node")]
    [TestCase(new[] { "CMakeLists.txt" }, "cpp")]
    [TestCase(new[] { "main.c", "Makefile" }, "c")]
    public void Suggest_picks_the_template_from_root_markers(string[] files, string expected)
        => StackDetector.Suggest(files).Should().Be(expected);

    [Test]
    public void Suggest_returns_null_without_markers()
    {
        StackDetector.Suggest(["README.md", "LICENSE"]).Should().BeNull();
        StackDetector.Suggest([]).Should().BeNull();
        StackDetector.Suggest(null).Should().BeNull();
    }

    [Test]
    public void Environments_default_to_local_and_prod_and_are_normalized()
    {
        ProjectEnvironments.Normalize(null).Should().Equal("local", "prod");
        ProjectEnvironments.Normalize([" ", null]).Should().Equal("local", "prod");
        ProjectEnvironments.Normalize(["Local", "dev", "DEV", " prod "]).Should().Equal("local", "dev", "prod");
    }

    [Test]
    public void Environments_validate_names_and_count()
    {
        ProjectEnvironments.Validate(["local", "uat-2"]).Should().BeNull();
        ProjectEnvironments.Validate(["prod env"]).Should().Contain("prod env");
        ProjectEnvironments.Validate(Enumerable.Range(0, 11).Select(i => $"e{i}").ToList()).Should().NotBeNull();
    }

    [Test]
    public void Merge_keeps_other_fields_and_sets_the_setup_fields()
    {
        var merged = ProjectConfig.Merge("""{ "release": { "schedule": "weekly" }, "conventions": "old" }""",
            "Use tabs.", "go", ["local", "prod"]);
        using var doc = JsonDocument.Parse(merged!);
        doc.RootElement.GetProperty("release").GetProperty("schedule").GetString().Should().Be("weekly");
        doc.RootElement.GetProperty("conventions").GetString().Should().Be("Use tabs.");
        doc.RootElement.GetProperty("conventionTemplate").GetString().Should().Be("go");
        doc.RootElement.GetProperty("environments").EnumerateArray().Select(e => e.GetString()).Should().Equal("local", "prod");
    }

    [Test]
    public void Merge_starts_a_new_file_and_refuses_a_broken_one()
    {
        ProjectConfig.Merge(null, "x", "go", ["prod"]).Should().NotBeNull();
        ProjectConfig.Merge("[1,2]", "x", "go", ["prod"]).Should().BeNull("not an object: a person fixes it");
        ProjectConfig.Merge("{ broken", "x", "go", ["prod"]).Should().BeNull();
    }

    [Test]
    public void Merge_is_stable_so_a_rerun_with_the_same_answer_changes_nothing()
    {
        var first = ProjectConfig.Merge(null, "text", "go", ["local", "prod"]);
        ProjectConfig.Merge(first, "text", "go", ["local", "prod"]).Should().Be(first);
    }

    [Test]
    public void Read_returns_the_existing_choices()
    {
        var (key, envs) = ProjectConfig.Read("""{ "conventionTemplate": "rust", "environments": ["local","staging"] }""");
        key.Should().Be("rust");
        envs.Should().Equal("local", "staging");
        var (badKey, badEnvs) = ProjectConfig.Read("nope");
        badKey.Should().BeNull("an unreadable file prefills nothing");
        badEnvs.Should().BeEmpty();
    }

    [Test]
    public void AnswerValid_needs_a_template_text_and_good_environments()
    {
        ProjectSetupWork.AnswerValid("go", "text", ["prod"]).Should().BeNull();
        ProjectSetupWork.AnswerValid("", "text", ["prod"]).Should().NotBeNull();
        ProjectSetupWork.AnswerValid("go", " ", ["prod"]).Should().NotBeNull();
        ProjectSetupWork.AnswerValid("go", new string('a', ProjectConfig.MaxConventionsChars + 1), ["prod"]).Should().NotBeNull();
        ProjectSetupWork.AnswerValid("go", "text", ["Bad Name"]).Should().NotBeNull();
    }

    [Test]
    public void InputsValid_needs_owner_repo_and_a_tenant()
    {
        var t = Guid.NewGuid().ToString();
        ProjectSetupWork.InputsValid("acme/widgets", t).Should().BeNull();
        ProjectSetupWork.InputsValid("widgets", t).Should().NotBeNull();
        ProjectSetupWork.InputsValid("acme/widgets", "").Should().NotBeNull();
        ProjectSetupWork.InputsValid("acme/widgets", Guid.Empty.ToString()).Should().NotBeNull();
    }

    [Test]
    public void ParseCheck_reads_a_report_and_fails_closed()
    {
        var r = ProjectSetupWork.ParseCheck("""{ "ci": "missing", "ciFiles": [], "gitignore": "incomplete", "notes": "no node_modules" }""");
        r.Should().NotBeNull();
        r!.CiPresent.Should().BeFalse();
        r.GitignoreOk.Should().BeFalse();
        r.Notes.Should().Be("no node_modules");

        ProjectSetupWork.ParseCheck("""{ "ci": "maybe", "gitignore": "ok" }""").Should().BeNull();
        ProjectSetupWork.ParseCheck("""{ "ci": "present" }""").Should().BeNull();
        ProjectSetupWork.ParseCheck("").Should().BeNull();
        ProjectSetupWork.ParseCheck("not json").Should().BeNull();
    }

    [Test]
    public void FollowUpIssues_files_one_issue_per_missing_practice()
    {
        var both = new ProjectCiCheckReport(false, [], false, "");
        ProjectSetupWork.FollowUpIssues(both, "go").Select(i => i.Title)
            .Should().Equal("Set up CI for pull requests", "Make .gitignore cover build output and local secrets");

        ProjectSetupWork.FollowUpIssues(new ProjectCiCheckReport(true, [".github/workflows/ci.yml"], true, ""), "go").Should().BeEmpty();

        using var doc = JsonDocument.Parse(ProjectSetupWork.FollowUpIssuesJson(new ProjectCiCheckReport(false, [], true, ""), "go"));
        var issue = doc.RootElement.EnumerateArray().Single();
        issue.GetProperty("labels")[0].GetString().Should().Be(ProjectSetupWork.FindingLabel);
    }

    [Test]
    public void CheckPlan_is_data_only_the_prompt_holds_the_task()
    {
        using var doc = JsonDocument.Parse(ProjectSetupWork.CheckPlanJson("go", ["local", "prod"]));
        doc.RootElement.GetProperty("conventionTemplate").GetString().Should().Be("go");
        doc.RootElement.GetProperty("environments").EnumerateArray().Select(e => e.GetString()).Should().Equal("local", "prod");
        doc.RootElement.TryGetProperty("ask", out _).Should().BeFalse("devops/check-project-setup carries the task and the report shape");
    }

    [Test]
    public void CorrelationId_is_per_tenant_and_repository_case_insensitive()
        => ProjectSetupWork.CorrelationId("T", "Acme/Widgets").Should().Be(ProjectSetupWork.CorrelationId("t", "acme/widgets"));
}
