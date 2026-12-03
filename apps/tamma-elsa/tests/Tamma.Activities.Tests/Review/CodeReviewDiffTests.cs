using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.Review;
using Tamma.Activities.Tests.Workflows;
using Tamma.Api.Auth;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Review;

/// <summary>
/// Prompt audit 2026-12, open bug 4 — the code-review flow's senior review call gets the
/// branch diff, not only the comments other reviewers left.
/// </summary>
[TestFixture]
public class CodeReviewDiffTests
{
    private static GitFileChangeDto File(string path, string? patch, int add = 1, int del = 0) => new()
    {
        FilePath = path, ChangeType = "modified", Additions = add, Deletions = del, Patch = patch,
    };

    [Test]
    public void BuildUnifiedDiff_JoinsPatchesWithFileHeaders_ByteExact()
    {
        const string patch = "@@ -1 +1 @@\n-List<int> x;\n+List<string> x; // a < b && c > d";
        var diff = FetchBranchDiffActivity.BuildUnifiedDiff(new[] { File("src/A.cs", patch) });

        diff.Should().Be("diff --git a/src/A.cs b/src/A.cs\n" + patch + "\n");
    }

    [Test]
    public void BuildUnifiedDiff_FileWithoutPatch_GetsANote()
    {
        var diff = FetchBranchDiffActivity.BuildUnifiedDiff(new[]
        {
            File("src/A.cs", "@@ -1 +1 @@\n-a\n+b\n"),
            File("img/logo.png", null, 0, 0),
        });

        diff.Should().Contain("diff --git a/img/logo.png b/img/logo.png\n(no patch returned for this file: modified, +0 -0)");
    }

    [Test]
    public void BuildUnifiedDiff_NoPatchesAtAll_IsEmpty()
    {
        FetchBranchDiffActivity.BuildUnifiedDiff(new[] { File("a", null), File("b", "") }).Should().BeEmpty();
        FetchBranchDiffActivity.BuildUnifiedDiff(null).Should().BeEmpty();
    }

    [Test]
    public void BuildUnifiedDiff_OverBudget_KeepsWholeFilesAndListsTheRest()
    {
        var big = "@@ -1 +1 @@\n+" + new string('x', 60) + "\n";
        var diff = FetchBranchDiffActivity.BuildUnifiedDiff(
            new[] { File("a.cs", big), File("b.cs", big), File("c.cs", big) }, maxChars: 150);

        diff.Should().Contain("diff --git a/a.cs b/a.cs\n" + big);
        diff.Should().NotContain("diff --git a/b.cs");
        diff.Should().EndWith("[diff truncated: 2 more changed file(s) not shown: b.cs, c.cs]\n");
    }

    [Test]
    public void AnalyzeVariables_CarryTheDiffTheCommentsAndThePullRequest()
    {
        var vars = CodeReviewWorkflow.BuildAnalyzeVariables(
            42, "https://example.test/pr/42", "feature/x", "main", "[{\"body\":\"nit\"}]", "diff --git a/x b/x\n+1\n");

        vars["diff"].Should().Be("diff --git a/x b/x\n+1\n");
        vars["reviewCommentsJson"].Should().Be("[{\"body\":\"nit\"}]");
        vars["prDescription"].ToString().Should().Contain("PR #42").And.Contain("feature/x into main");
    }

    [Test]
    public void AnalyzeVariables_CoverEveryVariableTheTemplateDeclaresExceptConventions()
    {
        var cell = SystemPrompts.GetRoleAction("senior_developer", "code-review")!;
        var vars = CodeReviewWorkflow.BuildAnalyzeVariables(1, null, null, null, null, null);

        cell.Variables.Except(new[] { "conventions" }).Should().BeSubsetOf(vars.Keys);
    }

    [Test]
    public void Workflow_ReadsTheDiff_BeforeTheReviewCall()
    {
        var fc = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new CodeReviewWorkflow()));

        fc.Activities.Should().ContainSingle(a => a.Id == "FetchDiff" && a is FetchBranchDiffActivity);
        var fetch = (FetchBranchDiffActivity)fc.Activities.Single(a => a.Id == "FetchDiff");
        fetch.BaseBranch.Expression.Should().NotBeNull("the diff is taken against the PR's base, not the default branch");
        fc.Connections.Should().Contain(c => c.Source.Activity!.Id == "FetchDiff" && c.Target.Activity!.Id == "AnalyzeChanges");
        fc.Connections.Should().Contain(c => c.Source.Activity!.Id == "EmitIteration" && c.Target.Activity!.Id == "FetchDiff");
    }
}
