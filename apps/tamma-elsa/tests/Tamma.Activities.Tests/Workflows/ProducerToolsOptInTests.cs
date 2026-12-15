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
        // Considered and left OFF: ThreatModelWorkflow (security/threat-model). The model may credit
        // only the mitigations the plan contains; reading the code would let it credit ones the plan
        // does not, and hide open risk from the person who must accept it. Its template also says
        // enableTools: false.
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
        // The evaluated value cannot show a computed opt-in (a variable that happens to be true
        // in the test, false here, true in production). So this reads the source: the key may
        // appear only in an opted-in binding, and only as the literal `= true`.
        var sources = Directory.EnumerateFiles(ElsaServerRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => Path.GetFileName(f) != "DocumentLifecycleWorkflow.cs") // the lifecycle reads the input
            .Select(f => (Path.GetFileNameWithoutExtension(f), File.ReadAllText(f)));

        FindUnpinnedOptIns(sources, OptedIn).Should().BeEmpty();
    }

    [TestCase("[\"producerEnableTools\"] = flag,", "PlanGenerationWorkflow", true)]
    [TestCase("[\"producerEnableTools\"] = ctx.GetInput<bool>(\"x\"),", "PlanGenerationWorkflow", true)]
    [TestCase("[\"producerEnableTools\"] = false,", "PlanGenerationWorkflow", true)]
    [TestCase("const string K = \"producerEnableTools\";", "PlanGenerationWorkflow", true)]
    [TestCase("[\"producerEnableTools\"] = true,", "ResearchWorkflow", true)]
    [TestCase("[\"producerEnableTools\"] = true,", "PlanGenerationWorkflow", false)]
    [TestCase("[\"producerEnableTools\"]   =  true }", "PlanGenerationWorkflow", false)]
    [TestCase("// no key here", "ResearchWorkflow", false)]
    public void TheSourceCheck_FlagsAnyUseThatIsNotAPinnedLiteralTrue(string line, string file, bool flagged)
    {
        FindUnpinnedOptIns(new[] { (file, line) }, OptedIn).Should().HaveCount(flagged ? 1 : 0);
    }

    /// <summary>Each use of the key that is not the literal <c>= true</c> in an opted-in binding.</summary>
    internal static List<string> FindUnpinnedOptIns(IEnumerable<(string File, string Text)> sources, IReadOnlyCollection<string> optedIn)
    {
        var key = new System.Text.RegularExpressions.Regex("\"producerEnableTools\"");
        var literalTrue = new System.Text.RegularExpressions.Regex("^\\[\"producerEnableTools\"\\]\\s*=\\s*true\\s*[,}]");
        var problems = new List<string>();
        foreach (var (file, text) in sources)
        {
            foreach (System.Text.RegularExpressions.Match m in key.Matches(text))
            {
                var start = m.Index > 0 && text[m.Index - 1] == '[' ? m.Index - 1 : m.Index;
                var pinned = optedIn.Contains(file) && literalTrue.IsMatch(text.AsSpan(start).ToString());
                if (!pinned)
                {
                    var lineNo = text.AsSpan(0, m.Index).Count('\n') + 1;
                    problems.Add($"{file}:{lineNo}: producerEnableTools used outside a pinned literal `= true`");
                }
            }
        }
        return problems;
    }

    private static string ElsaServerRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Tamma.ElsaServer");
            if (Directory.Exists(candidate)) return candidate;
            var nested = Path.Combine(dir.FullName, "apps", "tamma-elsa", "src", "Tamma.ElsaServer");
            if (Directory.Exists(nested)) return nested;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not find src/Tamma.ElsaServer above " + AppContext.BaseDirectory);
    }
}
