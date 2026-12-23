using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Tests.AgentDispatch;

/// <summary>
/// Story 40-1 — the drift gate between the shipped runner template
/// (<c>apps/tamma-elsa/runner/github-actions/</c>) and the C# dispatch/collect
/// stack. The failure mode this exists to prevent is silent: a template whose
/// inputs or result keys have drifted from the dispatcher still runs green in
/// the customer's Actions and hands Tamma an unusable result.
///
/// <para>Text-based by necessity — the runner is YAML + shell and the two Api-side
/// filename defaults live in a project this one does not reference. Same posture as
/// <c>ScheduledTriggerSourcePinTests</c>: read the file, assert the literal.</para>
/// </summary>
[TestFixture]
public class RunnerContractTests
{
    // The read-only task lists in tamma-agent.yml (debug flows: investigate; db flow:
    // review-migration and the db-* steps).
    /// <summary>When the agent's job hands changes over: never for a task that only reads.</summary>
    private const string SaveSkip =
        "if: always() && (steps.agent.outcome == 'success' || steps.agent.outcome == 'failure') && !contains(fromJSON('[\"review\",\"security-scan\",\"deps-scan\",\"investigate\",\"review-migration\",\"db-read\",\"db-dry-run\",\"db-write\",\"db-apply\"]'), inputs.task)";

    /// <summary>The runner's home, relative to the apps/tamma-elsa root.</summary>
    private const string RunnerDir = "runner/github-actions";

    /// <summary>Walk up from the test bin dir to the apps/tamma-elsa root
    /// (the directory containing Tamma.sln).</summary>
    private static string ElsaRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the test must run from within the apps/tamma-elsa tree");
        return dir!.FullName;
    }

    /// <summary>The monorepo root — where the dogfood install of the template lives.</summary>
    private static string MonorepoRoot()
    {
        var dir = new DirectoryInfo(ElsaRoot());
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "pnpm-workspace.yaml")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the monorepo root carries pnpm-workspace.yaml");
        return dir!.FullName;
    }

    private static string RunnerPath(params string[] parts) =>
        Path.Combine(new[] { ElsaRoot() }.Concat(RunnerDir.Split('/')).Concat(parts).ToArray());

    private static string ReadRunnerFile(params string[] parts)
    {
        var path = RunnerPath(parts);
        File.Exists(path).Should().BeTrue($"the shipped runner file is expected at {path}");
        return File.ReadAllText(path);
    }

    // ================================================================
    // AC1 — the workflow's declared inputs ARE the dispatcher's inputs
    // ================================================================

    /// <summary>
    /// Indentation-scoped read of the <c>workflow_dispatch.inputs</c> block. Deliberately
    /// small rather than a YAML dependency; if a reformat breaks it, fix the reader — do
    /// not relax the assertions it feeds.
    /// </summary>
    private static Dictionary<string, Dictionary<string, string>> WorkflowDispatchInputs()
    {
        var lines = ReadRunnerFile("tamma-agent.yml").Split('\n');
        var inputs = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        var inInputs = false;
        string? current = null;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.TrimStart().StartsWith('#') || line.Trim().Length == 0) continue;

            if (!inInputs)
            {
                if (line == "    inputs:") inInputs = true;
                continue;
            }

            var indent = line.Length - line.TrimStart(' ').Length;
            if (indent <= 4) break; // left the inputs block

            if (indent == 6 && line.TrimEnd().EndsWith(':'))
            {
                current = line.Trim().TrimEnd(':');
                inputs[current] = new Dictionary<string, string>(StringComparer.Ordinal);
            }
            else if (indent == 8 && current is not null)
            {
                var parts = line.Trim().Split(':', 2);
                if (parts.Length == 2) inputs[current][parts[0].Trim()] = parts[1].Trim().Trim('\'', '"');
            }
        }

        return inputs;
    }

    [Test]
    public async Task WorkflowInputs_AreExactly_WhatTheDispatcherSends()
    {
        // The dispatcher composes its inputs privately; go through the real
        // DispatchAsync so the pin tracks what actually goes on the wire.
        var api = new FakeTammaApiClient
        {
            OnDispatch = (_, _, _) => new AgentDispatchRunApiResponse { Success = true, DispatchedAt = DateTime.UtcNow }
        };
        await new AgentDispatchService(api).DispatchAsync(new AgentExecutionRequest(
            Repository: "acme/widgets",
            BranchName: "tamma/issue-42",
            IssueNumber: 42,
            IssueTitle: "Fix it",
            Task: "implement",
            PlanJson: "{}",
            SessionId: "sess_abc",
            AgentProvider: "claude-code",
            AgentConfigJson: null,
            WorkflowFileName: null,
            TimeoutMinutes: 30));

        var sent = api.DispatchCalls.Single().Request.Inputs.Keys.ToHashSet(StringComparer.Ordinal);
        var declared = WorkflowDispatchInputs().Keys.ToHashSet(StringComparer.Ordinal);

        declared.Should().BeEquivalentTo(sent,
            "an input the runner does not declare is rejected by GitHub with a 422, and an "
            + "input the runner declares but Tamma never sends is dead weight in the contract");
    }

    [Test]
    public void WorkflowInputs_AreAllStringTyped()
    {
        // workflow_dispatch inputs are string-only over the REST API — a `number`
        // or `boolean` declaration makes GitHub reject Tamma's dispatch payload.
        foreach (var (name, props) in WorkflowDispatchInputs())
            props.Should().ContainKey("type").WhoseValue.Should().Be("string", $"input '{name}'");
    }

    [Test]
    public void Workflow_TriggersOnlyOnWorkflowDispatch()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml");
        var triggers = Regex.Matches(yaml, @"(?m)^  ([a-z_]+):$")
            .Select(m => m.Groups[1].Value)
            .Where(t => t is "push" or "pull_request" or "pull_request_target" or "schedule" or "issue_comment")
            .ToArray();
        triggers.Should().BeEmpty(
            "an agent runner that can be triggered by anything other than a deliberate "
            + "dispatch executes agent code on attacker-controlled events");
    }

    // ================================================================
    // AC1 — the filename default is pinned at ALL SIX behavioural sites
    // ================================================================

    /// <summary>
    /// The six places that hardcode the runner's filename, each with the exact
    /// surrounding text so a rename at ONE site fails on that site alone.
    /// (Story 40-1 D8 would collapse these into one shared constant; that edit
    /// spans two projects and six files, so the story's stated alternative —
    /// pin all six — is what runs here.)
    /// </summary>
    private static (string Path, string Snippet)[] FilenameDefaultSites(string basename) => new[]
    {
        ("src/Tamma.Activities/AgentDispatch/AgentDispatchService.cs", $"? \"{basename}\""),
        ("src/Tamma.Activities/AgentDispatch/ExecuteAgentActivity.cs", $"WorkflowFileName: \"{basename}\""),
        // Story 40-2 — the durable agent-run wait builds the same request.
        ("src/Tamma.Activities/AgentDispatch/WaitForAgentRunActivity.cs", $"WorkflowFileName: \"{basename}\""),
        ("src/Tamma.Activities/AgentDispatch/DispatchAgentWorkflowActivity.cs", $"new(\"{basename}\")"),
        ("src/Tamma.Activities/LlmCall/Models/TammaApiModels.cs", $"WorkflowFileName {{ get; init; }} = \"{basename}\""),
        ("src/Tamma.Api/Services/AgentDispatch/AgentDispatchRequests.cs", $"WorkflowFileName {{ get; init; }} = \"{basename}\""),
        ("src/Tamma.Api/Services/AgentDispatch/AgentDispatchMediationService.cs", $"DefaultWorkflowFile = \"{basename}\""),
    };

    [Test]
    public void ShippedWorkflowBasename_IsTheDefault_AtAllSixSites()
    {
        var basename = Path.GetFileName(RunnerPath("tamma-agent.yml"));
        foreach (var (relative, snippet) in FilenameDefaultSites(basename))
        {
            var path = Path.Combine(ElsaRoot(), relative.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(path).Should().BeTrue($"expected {relative}");
            File.ReadAllText(path).Should().Contain(snippet,
                $"{relative} must default to the SHIPPED runner filename — a dispatch to a "
                + "file the customer does not have fails the pre-check with WorkflowNotFound");
        }
    }

    [Test]
    public void NoSeventhSite_HardcodesTheRunnerFilename()
    {
        // Pinned sweep: the six behavioural defaults above plus two prose-only
        // mentions. A NEW file naming the runner is a seventh default that the
        // pin above would not see. Add it to one of the two lists, with a reason.
        var basename = Path.GetFileName(RunnerPath("tamma-agent.yml"));
        var proseOnly = new[]
        {
            "src/Tamma.Platforms.Abstractions/Models/WorkflowDispatchRequest.cs",
            "src/Tamma.Api/Services/AgentDispatch/AgentDispatchRequests.cs", // doc comment + the default
        };
        var expected = FilenameDefaultSites(basename).Select(s => s.Path)
            .Concat(proseOnly)
            .Select(p => p.Replace('/', Path.DirectorySeparatorChar))
            .ToHashSet(StringComparer.Ordinal);

        var root = ElsaRoot();
        var actual = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains(basename, StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(root, f))
            .ToHashSet(StringComparer.Ordinal);

        actual.Should().BeEquivalentTo(expected,
            "every production mention of the runner filename is either one of the six pinned "
            + "defaults or a documented prose mention");
    }

    // ================================================================
    // AC3 — the result artifact matches the parser, three ways
    // ================================================================

    /// <summary>snake_case names the parser reads, derived from the record itself so
    /// adding a field to <see cref="AgentResultArtifact"/> reddens the schema + script.</summary>
    private static HashSet<string> ParserReadKeys() =>
        typeof(AgentResultArtifact).GetConstructors().Single().GetParameters()
            .Select(p => Regex.Replace(p.Name!, "(?<!^)([A-Z])", "_$1").ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

    [Test]
    public void GoldenFixture_RoundTripsThroughTheParser_WithEveryFieldPopulated()
    {
        var artifact = AgentResultArtifactParser.ParseResultJson(ReadRunnerFile("result.example.json"));

        artifact.Should().NotBeNull("the shipped golden fixture must parse");
        artifact!.Success.Should().BeTrue();
        artifact.Task.Should().Be("implement");
        artifact.IssueNumber.Should().Be(42);
        artifact.BranchName.Should().Be("tamma/issue-42-login-flow");
        artifact.TammaSessionId.Should().Be("adl-42-task-0");
        artifact.FilesChanged.Should().BeEquivalentTo(new[] { "src/auth/login.ts", "src/auth/login.test.ts" });
        artifact.PrNumber.Should().Be(118);
        artifact.CommitSha.Should().Be("9f2c1a7d4b6e8c05f31a2b4d6e8f0a1c3d5e7f90");
        artifact.ErrorMessage.Should().BeNull();
        artifact.AgentLogSummary.Should().NotBeNullOrEmpty();
        artifact.TokensUsed.Should().Be(48219);
        artifact.DurationSeconds.Should().Be(412);
        artifact.AgentProvider.Should().Be("claude-code");
        artifact.AgentVersion.Should().Be("1.0.0");
        artifact.Hygiene.Should().Be(new AgentHygieneReceipt("git-commit-push", "hygiene-check", "clean", "pushed", 0));
    }

    [Test]
    public void BlockedSecretResult_ParsesAsAFailedRun_WithTheHygieneReceipt()
    {
        var json = ReadRunnerFile("result.example.json")
            .Replace("\"success\": true", "\"success\": false")
            .Replace("\"outcome\": \"clean\"", "\"outcome\": \"secret-staged\"")
            .Replace("\"workflow_outcome\": \"pushed\"", "\"workflow_outcome\": \"blocked-secret\"")
            .Replace("\"secret\": 0", "\"secret\": 2");

        var artifact = AgentResultArtifactParser.ParseResultJson(json);

        artifact!.Success.Should().BeFalse();
        artifact.Hygiene.Should().Be(new AgentHygieneReceipt("git-commit-push", "hygiene-check", "secret-staged", "blocked-secret", 2));
    }

    [TestCase("quota_exhausted", "quota_exhausted")]
    [TestCase("rate_limited", "rate_limited")]
    [TestCase("model_unavailable", "model_unavailable")]
    [TestCase("missing_tool", "missing_tool")]
    [TestCase("agent_failed", "agent_failed")]
    [TestCase("something_else", null)]
    public void FailureKind_ParsesOnlyTheKnownWords(string written, string? read)
    {
        var json = ReadRunnerFile("result.example.json")
            .Replace("\"success\": true", "\"success\": false")
            .Replace("\"failure_kind\": null", $"\"failure_kind\": \"{written}\"");

        AgentResultArtifactParser.ParseResultJson(json)!.FailureKind.Should().Be(read);
    }

    [Test]
    public void Phases_AreReadInOrder()
        => AgentResultArtifactParser.ParseResultJson(ReadRunnerFile("result.example.json"))!.Phases.Should().Equal(
            new AgentRunPhase("setup", 21400), new AgentRunPhase("prepare", 1800), new AgentRunPhase("agent", 384100),
            new AgentRunPhase("push", 3900), new AgentRunPhase("collect", 1200));

    [TestCase("""[{"phase":"agent","ms":5},{"phase":"setup","ms":1}]""")]
    [TestCase("""[{"phase":"tests","ms":5}]""")]
    [TestCase("""[{"phase":"agent","ms":-1}]""")]
    [TestCase("""[{"phase":"agent","ms":1.5}]""")]
    [TestCase("""[{"phase":"agent"}]""")]
    [TestCase("""[]""")]
    [TestCase("null")]
    public void Phases_ThatAreNotReadable_AreNull(string phases)
    {
        var json = System.Text.RegularExpressions.Regex.Replace(ReadRunnerFile("result.example.json"),
            @"""phases"": \[[^\]]*\]", $"\"phases\": {phases}");
        json.Should().Contain(phases);
        AgentResultArtifactParser.ParseResultJson(json)!.Phases.Should().BeNull();
    }

    // ── Desktop #553/#574: the tests the runner measured after red and after green ──

    [Test]
    public void Tests_AreRead_PerPhase()
    {
        var tests = AgentResultArtifactParser.ParseResultJson(ReadRunnerFile("result.example.json"))!.Tests;
        tests.Should().NotBeNull();
        tests!.Select(t => t.Phase).Should().Equal("red", "green");
        var red = tests[0];
        red.Source.Should().Be("report");
        red.Reason.Should().BeNull();
        red.Format.Should().Be("jest-json");
        red.ExitCode.Should().Be(1);
        red.TimedOut.Should().BeFalse();
        (red.PassedCount, red.FailedCount, red.SkippedCount).Should().Be((11, 1, 0));
        red.Failed.Should().Equal("src/auth/login.test.ts > login rejects a wrong password");
        red.Tail.Should().Be("Tests: 1 failed, 11 passed, 12 total");
        tests[1].PassedCount.Should().Be(12);
    }

    [Test]
    public void Tests_KeepOnlyTheKnownShape()
    {
        var names = string.Join(",", Enumerable.Range(0, 150).Select(i => $"\"t{i}\""));
        var tail = new string('x', 2500) + " token=ghp_abcdefghijklmnopqrstuvwxyz0123456789";
        var json = ExampleWith("tests", $$"""
            [
              {"phase":"other","source":"report"},
              {"phase":"green","source":"made-up","reason":"because","format":"rm -rf","exit_code":"0","timed_out":"yes",
               "counts":{"passed":-1,"failed":2.5},"passed":[{{names}}],"failed":[1,"x"],"tail":"{{tail}}"},
              "not an object"
            ]
            """);
        json.Should().Contain("made-up");

        var t = AgentResultArtifactParser.ParseResultJson(json)!.Tests!.Single();
        t.Phase.Should().Be("green");
        t.Source.Should().Be("none");
        t.Reason.Should().BeNull();
        t.Format.Should().BeNull();
        t.ExitCode.Should().BeNull();
        t.TimedOut.Should().BeFalse();
        (t.PassedCount, t.FailedCount, t.SkippedCount).Should().Be((0, 0, 0));
        t.Passed.Should().HaveCount(AgentTestMeasurement.MaxNames);
        t.Failed.Should().Equal("x");
        t.Tail.Length.Should().BeLessThanOrEqualTo(AgentTestMeasurement.MaxTailChars);
        t.Tail.Should().NotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789");
    }

    [Test]
    public void Tests_ANonePhase_SaysWhy()
    {
        var json = ExampleWith("tests", """
            [{"phase":"red","source":"none","reason":"parser_unavailable","format":"trx","exit_code":0,"timed_out":false,
              "counts":{"passed":0,"failed":0,"skipped":0},"passed":[],"failed":[],"skipped":[],"tail":""}]
            """);
        var t = AgentResultArtifactParser.ParseResultJson(json)!.Tests!.Single();
        (t.Source, t.Reason).Should().Be(("none", "parser_unavailable"));
    }

    private static AgentTestMeasurement ReadOneTest(string phaseJson)
        => AgentResultArtifactParser.ParseResultJson(ExampleWith("tests", $"[{phaseJson}]"))!.Tests!.Single();

    [Test]
    public void Tests_AReadPhase_HasNoReason()
    {
        var t = ReadOneTest("""{"phase":"red","source":"report","reason":"parser_failed","counts":{},"tail":""}""");
        (t.Source, t.Reason).Should().Be(("report", (string?)null));
    }

    [Test]
    public void Tests_AreRedactedBeforeTheyAreCut()
    {
        // A credential that straddles the point where the tail is cut is still removed: the
        // cut falls after "https://", which cutting first would leave as "user:<password>@...".
        var tail = new string('a', 600) + " https://user:supersecretvalue@db.internal/x " + new string('b', 1965);
        var name = new string('n', 180) + " https://user:supersecretvalue@db.internal";
        var t = ReadOneTest($$"""{"phase":"red","source":"report","counts":{},"failed":["{{name}}"],"tail":"{{tail}}"}""");
        t.Tail.Should().NotContain("supersecr");
        t.Tail.Length.Should().BeLessThanOrEqualTo(AgentTestMeasurement.MaxTailChars);
        t.Failed.Single().Should().NotContain("supersecr");
        t.Failed.Single().Length.Should().BeLessThanOrEqualTo(AgentTestMeasurement.MaxNameChars);
    }

    [Test]
    public void Tests_NamesAreNeverCutInsideACharacter()
    {
        // An emoji (two UTF-16 units) across the 200-character cap is dropped whole: half of
        // it cannot be stored in Postgres.
        var name = new string('x', 199) + "\uD83D\uDE00 more";
        var t = ReadOneTest($$"""{"phase":"red","source":"report","counts":{},"failed":["{{name}}"],"tail":""}""");
        t.Failed.Single().Should().Be(new string('x', 199));
    }

    [TestCase("[]")]
    [TestCase("null")]
    [TestCase("\"red\"")]
    [TestCase("[{\"phase\":\"tests\"}]")]
    public void Tests_ThatAreNotReadable_AreNull(string tests)
    {
        AgentResultArtifactParser.ParseResultJson(ExampleWith("tests", tests))!.Tests.Should().BeNull();
    }

    [Test]
    public void Tests_KeepAtMostFourPhases()
    {
        var phase = """{"phase":"red","source":"report","counts":{"passed":1,"failed":0,"skipped":0},"passed":["a"],"failed":[],"skipped":[],"tail":""}""";
        var json = ExampleWith("tests", "[" + string.Join(",", Enumerable.Repeat(phase, 6)) + "]");
        AgentResultArtifactParser.ParseResultJson(json)!.Tests.Should().HaveCount(AgentTestMeasurement.MaxPhases).And.HaveCount(4);
    }

    // ── Desktop #553/#574: the runner's red and green checks ──

    [Test]
    public void TestCheck_IsRead()
    {
        var check = AgentResultArtifactParser.ParseResultJson(ReadRunnerFile("result.example.json"))!.TestCheck;
        check.Should().NotBeNull();
        check!.Red!.Outcome.Should().Be("passed");
        check.Red.Attempts.Should().Be(1);
        check.Red.NewFailing.Should().Equal("src/auth/login.test.ts > login rejects a wrong password");
        check.Green!.Outcome.Should().Be("passed");
        check.Green.Failing.Should().BeEmpty();
    }

    [Test]
    public void TestCheck_KeepsOnlyTheKnownShape()
    {
        var names = string.Join(",", Enumerable.Range(0, 150).Select(i => $"\"t{i}\""));
        var check = AgentResultArtifactParser.ParseResultJson(ExampleWith("test_check", $$$"""
            {"red":{"outcome":"refused","attempts":2,"reasons":["already_passing","made_up",7],
                    "new_failing":[],"broken":[{{{names}}}],"environment":"x","already_passing":["a token=ghp_abcdefghijklmnopqrstuvwxyz0123456789"],"guards":[]},
             "green":{"outcome":"sort of","failing":["b"]}}
            """))!.TestCheck!;
        check.Red!.Outcome.Should().Be("refused");
        check.Red.Reasons.Should().Equal("already_passing");
        check.Red.Broken.Should().HaveCount(AgentTestMeasurement.MaxNames);
        check.Red.Environment.Should().BeEmpty();
        check.Red.AlreadyPassing.Single().Should().NotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789");
        check.Green.Should().BeNull("an unknown outcome is not read");
    }

    [TestCase("null")]
    [TestCase("\"passed\"")]
    [TestCase("{}")]
    [TestCase("{\"red\":{\"outcome\":\"maybe\"},\"green\":null}")]
    public void TestCheck_ThatIsNotReadable_IsNull(string value)
        => AgentResultArtifactParser.ParseResultJson(ExampleWith("test_check", value))!.TestCheck.Should().BeNull();

    [Test]
    public void Unavailable_IsRead_AndKeepsOnlyTheKnownShape()
    {
        AgentResultArtifactParser.ParseResultJson(ReadRunnerFile("result.example.json"))!.Unavailable
            .Should().Equal(new AgentUnavailable("src/db/store.test.ts > keeps a row", "docker"));
        AgentResultArtifactParser.ParseResultJson(ExampleWith("unavailable", """
            [{"name":"a token=ghp_abcdefghijklmnopqrstuvwxyz0123456789","needs":"sudo"},{"name":"b","needs":"luck"},{"needs":"docker"},7]
            """))!.Unavailable.Should().ContainSingle().Which.Name.Should().NotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789");
        foreach (var value in new[] { "null", "[]", "\"docker\"", "[{}]" })
            AgentResultArtifactParser.ParseResultJson(ExampleWith("unavailable", value))!.Unavailable.Should().BeNull();
    }

    [Test]
    public void RefusedAddresses_AreRead_AndKeepOnlyTheKnownShape()
    {
        AgentResultArtifactParser.ParseResultJson(ReadRunnerFile("result.example.json"))!.RefusedAddresses
            .Should().Equal("*.api.example.com:443");
        AgentResultArtifactParser.ParseResultJson(ExampleWith("refused_addresses",
            $$"""["a.test:443","a b:1","c.test","[x](http://y):80","{{new string('d', 61)}}:443","e.test:80\n",7,"b?.test:5432"]"""))!
            .RefusedAddresses.Should().Equal("a.test:443", "b?.test:5432");
        AgentResultArtifactParser.ParseResultJson(ExampleWith("refused_addresses",
            "[" + string.Join(",", Enumerable.Range(0, 30).Select(n => $"\"h{n}:1\"")) + "]"))!.RefusedAddresses.Should().HaveCount(20);
        foreach (var value in new[] { "null", "[]", "\"a:1\"", "[{}]" })
            AgentResultArtifactParser.ParseResultJson(ExampleWith("refused_addresses", value))!.RefusedAddresses.Should().BeNull();
    }

    // ── Desktop #574 round 5: exact strings shown at runtime ──

    [Test]
    public void ExactCheck_IsNotPartOfTheResult_ItIsItsOwnArtifact()
    {
        // The check runs the branch's code, so it cannot write into the result a review's
        // verdict travels in: neither script reads it, and it starts only after the report
        // is handed over.
        ReadRunnerFile("scripts", "collect-results.sh").Should().NotContain("exact_check");
        ReadRunnerFile("scripts", "deliver-changes.sh").Should().NotContain("exact_check");
        var yaml = ReadRunnerFile("tamma-agent.yml");
        yaml.Should().Contain($"name: {AgentResultArtifactParser.ExactCheckArtifactName}");
        yaml.Should().Contain(AgentResultArtifactParser.ExactCheckFileName);
        ReadRunnerFile("scripts", "run-claude-code.sh").Should().Contain(AgentResultArtifactParser.ExactCheckFileName);
    }

    [Test]
    public void ExactCheck_KeepsOnlyTheKnownShape()
    {
        var names = string.Join(",", Enumerable.Range(0, 30).Select(i => $"\"t{i}\""));
        var runs = string.Join(",", Enumerable.Range(0, 12).Select(_ => "{\"place\":1,\"point\":\"first\",\"caught\":true}"));
        var report = AgentResultArtifactParser.ParseExactCheckJson($$$"""
            {"ms":1234,"exact_check":
            [{"id":"ASK-2.1","outcome":"proven","places":1,"cap_hit":false,"text":"Moved.",
              "runs":[{"place":1,"point":"inner","caught":true,"failing_count":30,"failing":[{{{names}}}],"ms":40},
                      {"place":7,"point":"middle","caught":"yes","failing":["a token=ghp_abcdefghijklmnopqrstuvwxyz0123456789"],"ms":-1}]},
             {"id":"rm -rf /","outcome":"proven"},
             {"id":"AC-1.1","outcome":"looks fine","places":2,"cap_hit":true,"runs":[{{{runs}}}]}]}
            """)!;
        report.Ms.Should().Be(1234);
        var check = report.Strings;
        check.Select(c => c.Id).Should().Equal("ASK-2.1", "AC-1.1");
        check[0].Outcome.Should().Be("proven");
        check[0].Runs[0].Should().BeEquivalentTo(new { Place = 1, Point = "inner", Caught = true, FailingCount = 30, Ms = 40L });
        check[0].Runs[0].Failing.Should().HaveCount(AgentExactCheck.MaxNames);
        check[0].Runs[1].Should().BeEquivalentTo(new { Place = 0, Point = (string?)null, Caught = false, Ms = 0L });
        check[0].Runs[1].Failing.Single().Should().NotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789");
        check[1].Outcome.Should().Be("not_measured", "an unknown outcome is never proven");
        check[1].CapHit.Should().BeTrue();
        check[1].Runs.Should().HaveCount(AgentExactCheck.MaxRuns);
    }

    [Test]
    public void ExactCheck_ReadsTheHashesForReuse()
    {
        var sha = new string('a', 64);
        var change = new string('c', 64);
        var check = AgentResultArtifactParser.ParseExactCheckJson($$"""
            {"exact_check":[{"id":"ASK-2.1","outcome":"proven","places":1,"cap_hit":false,"runs":[],"reused":true,"text_sha256":"{{sha}}",
              "change_sha256":"{{change}}","files":[{"path":"src/a.js","sha256":"{{sha}}"},{"path":"src/b.js","sha256":"ABC"},{"path":"","sha256":"{{sha}}"}]},
             {"id":"ASK-2.2","outcome":"proven","text_sha256":"not a hash"}]}
            """)!.Strings;
        check[0].Reused.Should().BeTrue();
        check[0].TextSha256.Should().Be(sha);
        check[0].ChangeSha256.Should().Be(change);
        check[1].ChangeSha256.Should().BeNull();
        check[0].Files.Should().Equal(new AgentExactFile("src/a.js", sha));
        check[1].TextSha256.Should().BeNull();
        check[1].Files.Should().BeEmpty();
        check[1].Reused.Should().BeFalse();
        check[0].Outcome.Should().Be("proven", "a kept proof ran no test this time");
        check[1].Outcome.Should().Be("not_proven", "a new proof needs a run that caught the change");
    }

    // Port of tamma-desktop #627 (runner 1.24.0): a string the code builds at run time is proven
    // through the expected value in the change's added test lines, and the check says so.
    [Test]
    public void ExactCheck_ReadsWhetherTheStringWasProvenThroughTheTests()
    {
        var check = AgentResultArtifactParser.ParseExactCheckJson("""
            {"exact_check":[{"id":"AC-28.1","outcome":"proven","places":1,"in_tests":true,"runs":[{"place":1,"point":"first","caught":true}]},
             {"id":"AC-28.2","outcome":"proven","in_tests":"yes","runs":[{"place":1,"point":"first","caught":true}]},
             {"id":"AC-28.3","outcome":"no_literal"}]}
            """)!.Strings;
        check.Select(c => c.InTests).Should().Equal(true, false, false);
    }

    [TestCase("""{"id":"ASK-2.1","outcome":"proven","reused":true}""")]
    [TestCase("""{"id":"ASK-2.1","outcome":"proven","reused":true,"text_sha256":"{{sha}}","files":[]}""")]
    [TestCase("""{"id":"ASK-2.1","outcome":"proven","reused":true,"text_sha256":"{{sha}}","change_sha256":"{{sha}}","files":[{"path":"a.js","sha256":"{{sha}}"}],"runs":[{"caught":false}]}""")]
    // Kept without the change it was kept for (runner 1.18.0: the same test command and diff).
    [TestCase("""{"id":"ASK-2.1","outcome":"proven","reused":true,"text_sha256":"{{sha}}","files":[{"path":"a.js","sha256":"{{sha}}"}],"runs":[]}""")]
    [TestCase("""{"id":"ASK-2.1","outcome":"proven","reused":true,"text_sha256":"{{sha}}","change_sha256":"no","files":[{"path":"a.js","sha256":"{{sha}}"}],"runs":[]}""")]
    public void ExactCheck_AReuseClaimWithoutWhatItWasKeptFor_IsNotAProof(string entry)
    {
        var check = AgentResultArtifactParser.ParseExactCheckJson(
            "{\"exact_check\":[" + entry.Replace("{{sha}}", new string('a', 64)) + "]}")!.Strings.Single();
        check.Reused.Should().BeFalse();
        check.Outcome.Should().Be("not_proven");
    }

    [Test]
    public void ExactCheck_ANotMeasuredClaimingReuse_IsNotReused()
        => AgentResultArtifactParser.ParseExactCheckJson($$"""
            {"exact_check":[{"id":"ASK-2.1","outcome":"not_measured","reused":true,"text_sha256":"{{new string('a', 64)}}","files":[{"path":"a.js","sha256":"{{new string('a', 64)}}"}]}]}
            """)!.Strings.Single().Reused.Should().BeFalse();

    [TestCase("""[{"id":"ASK-2.1","outcome":"proven","runs":[]}]""")]
    [TestCase("""[{"id":"ASK-2.1","outcome":"proven"}]""")]
    [TestCase("""[{"id":"ASK-2.1","outcome":"proven","runs":[{"place":1,"point":"first","caught":false}]}]""")]
    public void ExactCheck_ProvenWithoutARunThatCaughtTheChange_IsNotProven(string strings)
        => AgentResultArtifactParser.ParseExactCheckJson($$"""{"exact_check":{{strings}}}""")!
            .Strings.Single().Outcome.Should().Be("not_proven");

    [TestCase("null")]
    [TestCase("{}")]
    [TestCase("[]")]
    [TestCase("""{"exact_check":[]}""")]
    [TestCase("""{"exact_check":[{"id":7,"outcome":"proven"}]}""")]
    [TestCase("""[{"id":"ASK-2.1","outcome":"proven"}]""")]
    public void ExactCheck_ThatIsNotReadable_IsNull(string value)
        => AgentResultArtifactParser.ParseExactCheckJson(value).Should().BeNull();

    [TestCase("""{"ms":-5,"exact_check":[{"id":"ASK-2.1","outcome":"no_literal"}]}""")]
    [TestCase("""{"ms":"soon","exact_check":[{"id":"ASK-2.1","outcome":"no_literal"}]}""")]
    public void ExactCheck_ABadTime_IsNotReported(string value)
        => AgentResultArtifactParser.ParseExactCheckJson(value)!.Ms.Should().BeNull();

    /// <summary>The golden example with one top-level key set to <paramref name="valueJson"/>.</summary>
    private static string ExampleWith(string key, string valueJson)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(ReadRunnerFile("result.example.json"))!.AsObject();
        root[key] = System.Text.Json.Nodes.JsonNode.Parse(valueJson);
        return root.ToJsonString();
    }

    // ── Desktop #503: the model a run used, and the model a review is asked to use ──

    [Test]
    public void AgentModel_IsRead()
        => AgentResultArtifactParser.ParseResultJson(ReadRunnerFile("result.example.json"))!.AgentModel.Should().Be("claude-opus-5-5");

    [TestCase("\"opus model\"")]
    [TestCase("\"--model=x\"")]
    [TestCase("\"\"")]
    [TestCase("7")]
    [TestCase("null")]
    public void AgentModel_ThatIsNotAModelId_IsNull(string model)
    {
        var json = ReadRunnerFile("result.example.json").Replace("\"agent_model\": \"claude-opus-5-5\"", $"\"agent_model\": {model}");
        json.Should().Contain($"\"agent_model\": {model}");
        AgentResultArtifactParser.ParseResultJson(json)!.AgentModel.Should().BeNull();
    }

    [TestCase("""{"modelUsage":{"claude-haiku-4-5":{"outputTokens":50},"claude-opus-5-5[1m]":{"outputTokens":900}}}""", "", "claude-opus-5-5[1m]")]
    [TestCase("""{"result":"done"}""", "claude-sonnet-5-5", "claude-sonnet-5-5")]
    [TestCase("""{"result":"done"}""", "", "")]
    [TestCase("""{"modelUsage":{"bad model\"":{"outputTokens":9}}}""", "", "")]
    [TestCase("""{"modelUsage":"opus"}""", "", "")]
    [TestCase("""{"modelUsage":{"bad model":{"outputTokens":999},"claude-sonnet-5-5":{"outputTokens":5}}}""", "", "claude-sonnet-5-5")]
    [TestCase("""{"modelUsage":{"bad model":{"outputTokens":999}}}""", "claude-opus-5-5", "claude-opus-5-5")]
    public void TheRunner_RecordsTheModelThatDidTheWork(string output, string requested, string expected)
    {
        RequireJq();
        var (exit, stdout) = RunModelSeam("--agent-model", "agent-output.json", output, requested);
        exit.Should().Be(0);
        stdout.Trim().Should().Be(expected);
    }

    [TestCase("""{"model":"claude-sonnet-5-5","reviewPrompt":"x"}""", 0, "claude-sonnet-5-5")]
    [TestCase("""{"reviewPrompt":"x"}""", 0, "")]
    [TestCase("""[1]""", 0, "")]
    [TestCase("""{"model":"--dangerously-skip-permissions"}""", 64, "")]
    [TestCase("""{"model":"opus; rm -rf /"}""", 64, "")]
    [TestCase("""{"model":"claude-sonnet-5-5\n--dangerously-skip-permissions"}""", 64, "")]
    [TestCase("""{"model":7}""", 64, "")]
    public void AReviewPlan_CanOnlyNameAModel(string plan, int expectedExit, string expected)
    {
        RequireJq();
        var (exit, stdout) = RunModelSeam("--review-model", "plan.json", plan, null);
        exit.Should().Be(expectedExit);
        stdout.Trim().Should().Be(expected);
    }

    [Test]
    public void TheReviewInstructions_ListTheErrorHandlingCategory()
    {
        var category = "bug|security|safety|error-handling|performance|convention|test-coverage";
        ReadRunnerFile("tamma-agent.yml").Should().Contain($"\"category\":\"{category}\"");
    }

    private static (int Exit, string Stdout) RunModelSeam(string seam, string fileName, string content, string? extra)
    {
        var dir = Directory.CreateTempSubdirectory("tamma-model-seam-");
        try
        {
            var file = Path.Combine(dir.FullName, fileName);
            File.WriteAllText(file, content);
            var psi = new System.Diagnostics.ProcessStartInfo("bash")
            {
                WorkingDirectory = dir.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(RunnerPath("scripts", "run-claude-code.sh"));
            psi.ArgumentList.Add(seam);
            psi.ArgumentList.Add(file);
            if (extra is not null) psi.ArgumentList.Add(extra);
            psi.Environment["TAMMA_DIR"] = dir.FullName;
            using var p = System.Diagnostics.Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            p.WaitForExit(60_000).Should().BeTrue("the model read must finish quickly");
            return (p.ExitCode, stdout.Result);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public void FailureKinds_AreTheSame_InTheSchema_TheRunner_AndTheEngine()
    {
        var kinds = typeof(AgentFailureKinds).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();
        using var schema = JsonDocument.Parse(ReadRunnerFile("result.schema.json"));
        schema.RootElement.GetProperty("properties").GetProperty("failure_kind").GetProperty("enum").EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString())
            .Should().BeEquivalentTo(kinds, "a kind the schema lacks is not a valid result");
        foreach (var script in new[] { "collect-results.sh", "deliver-changes.sh" })
            Regex.Match(ReadRunnerFile("scripts", script), @"\((quota_exhausted[a-z_|]*)\) : ;;").Groups[1].Value.Split('|')
                .Should().BeEquivalentTo(kinds, $"{script} drops any other word");
    }

    [Test]
    public void GoldenFixture_HasNoFailureKind()
        => AgentResultArtifactParser.ParseResultJson(ReadRunnerFile("result.example.json"))!.FailureKind.Should().BeNull();

    // ================================================================
    // Port of tamma-desktop #539 — a run stopped by a provider limit keeps its work
    // ================================================================

    /// <summary>One job's text, without the comment block that introduces the next one.</summary>
    private static string Job(string name, string? next)
    {
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");
        var start = yaml.IndexOf($"\n  {name}:\n", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, $"the workflow has a {name} job");
        return next is null ? yaml[start..] : yaml[start..yaml.IndexOf($"\n  {next}:\n", start, StringComparison.Ordinal)];
    }

    private static string AgentJob() => Job("tamma-agent", "tamma-deliver");

    private static string DeliveryJob() => Job("tamma-deliver", null);

    private static string[] Permissions(string job) =>
        Regex.Match(job, @"\n    permissions:\n((?:      [a-z-]+: [a-z]+\n)+)").Groups[1].Value
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string FailureKindOf(string? errorResult, string stderr)
    {
        var dir = Directory.CreateTempSubdirectory("tamma-failure-kind-");
        try
        {
            var output = Path.Combine(dir.FullName, "agent-output.json");
            var errors = Path.Combine(dir.FullName, "agent-stderr.txt");
            File.WriteAllText(output, errorResult is null
                ? JsonSerializer.Serialize(new { type = "result", is_error = false, result = "Hit the rate limit handler in src/limits.ts; usage limit tests pass." })
                : JsonSerializer.Serialize(new { type = "result", is_error = true, result = errorResult }));
            File.WriteAllText(errors, stderr);

            var psi = new System.Diagnostics.ProcessStartInfo("bash")
            {
                WorkingDirectory = dir.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[] { RunnerPath("scripts", "run-claude-code.sh"), "--failure-kind", output, errors })
                psi.ArgumentList.Add(a);
            psi.Environment["TAMMA_DIR"] = dir.FullName;

            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            proc.WaitForExit(30_000).Should().BeTrue();
            proc.ExitCode.Should().Be(0, stderrTask.Result);
            return stdout.Result.Trim();
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [TestCase("Claude AI usage limit reached|1767225600", "", "quota_exhausted")]
    [TestCase("Credit balance is too low", "", "quota_exhausted")]
    [TestCase(null, "API Error: 429 {\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\"}}", "rate_limited")]
    [TestCase("API Error: 529 Overloaded", "", "rate_limited")]
    [TestCase("API Error: 404 {\"type\":\"error\",\"error\":{\"type\":\"not_found_error\",\"message\":\"model: claude-x\"}}", "", "model_unavailable")]
    [TestCase("The model claude-x is not available on your plan", "", "model_unavailable")]
    [TestCase("5-hour limit reached ∙ resets 3pm", "", "quota_exhausted")]
    [TestCase("You've hit your limit", "", "quota_exhausted")]
    [TestCase("There's an issue with the selected model (claude-x). It may not exist or you may not have access to it.", "", "model_unavailable")]
    [TestCase("Tests failed in src/app.test.ts", "", "agent_failed")]
    [TestCase("The tests for the data model were not found in the repo", "", "agent_failed")]
    [TestCase("Request timed out after 429ms", "", "agent_failed")]
    [TestCase(null, "", "agent_failed")]
    public void FailureKind_IsReadFromTheErrorText(string? errorResult, string stderr, string expected)
    {
        RequireJq();
        FailureKindOf(errorResult, stderr).Should().Be(expected);
    }

    [Test]
    public void FallbackResult_WhenTheDeliveryScriptsDoNotMatch_HasTheContractKeys()
    {
        // The delivery step's fallback writes result.json by hand; it must carry the
        // same keys as deliver-changes.sh.
        var step = DeliveryJob()[DeliveryJob().IndexOf("- name: Deliver changes and write the result", StringComparison.Ordinal)..];
        var open = step.IndexOf("'{", StringComparison.Ordinal);
        var close = step.IndexOf("}'", open, StringComparison.Ordinal);
        var keys = Regex.Matches(step[(open + 2)..close], @"(?<![\w""$])([a-z_]+):")
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

        var expected = Regex.Match(ReadRunnerFile("scripts", "deliver-changes.sh"), "TAMMA_RESULT_KEYS=\"([^\"]+)\"").Groups[1].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        keys.Should().BeEquivalentTo(expected);
    }

    [Test]
    public void PartialWork_IsPushedOnlyForAProviderLimitOrAQuestion_AndNeverForAConflictResolution()
    {
        // Both jobs decide it. What each does is tested by running it: partial-push.test.sh and deliver-changes.test.sh.
        var yaml = ReadRunnerFile("tamma-agent.yml");
        yaml.Should().Contain(SaveSkip, "changes are saved after a failed agent too, so a provider-limit stop can keep its work");
        var save = yaml[yaml.IndexOf("- name: Save changes", StringComparison.Ordinal)..];
        var add = save.IndexOf("git add -A", StringComparison.Ordinal);
        // A question for the person (tamma-desktop #578) keeps its work too: the step runs again with the answer.
        save.IndexOf("quota_exhausted|rate_limited|model_unavailable|waiting_on_person) ;;", StringComparison.Ordinal)
            .Should().BeGreaterThan(0).And.BeLessThan(add);
        save.IndexOf("so nothing is handed over.\"; exit 0", StringComparison.Ordinal)
            .Should().BeGreaterThan(0).And.BeLessThan(add, "any other failure stops before anything is staged");
        save.IndexOf("A conflict resolution that did not finish is never pushed.", StringComparison.Ordinal)
            .Should().BeGreaterThan(0).And.BeLessThan(add);

        var deliver = ReadRunnerFile("scripts", "deliver-changes.sh");
        deliver.Should().Contain("[ \"$TASK\" != \"resolve-conflicts\" ]; then\n  case \"$FAILURE_KIND\" in (quota_exhausted|rate_limited|model_unavailable|waiting_on_person) PARTIAL=\"$FAILURE_KIND\" ;; esac");
        deliver.Should().Contain("Tamma-Partial: ${PARTIAL}");
    }

    [Test]
    public void TheSecretCheck_RunsBeforeAnythingIsHandedOver_AndAgainBeforeTheCommit()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml");
        var add = yaml.IndexOf("git add -A", StringComparison.Ordinal);
        var check = yaml.IndexOf("check-secret-paths.sh\"; then", StringComparison.Ordinal);
        var patch = yaml.IndexOf("git diff --cached --binary", StringComparison.Ordinal);
        add.Should().BeGreaterThan(0);
        check.Should().BeGreaterThan(add, "the check reads the staged paths");
        patch.Should().BeGreaterThan(check, "no patch is made before the check passes");

        var deliver = ReadRunnerFile("scripts", "deliver-changes.sh");
        var body = deliver[deliver.IndexOf("\ndeliver() {", StringComparison.Ordinal)..];
        var apply = body.IndexOf("apply --cached", StringComparison.Ordinal);
        var again = body.IndexOf("\n  hygiene\n", StringComparison.Ordinal);
        var commit = body.IndexOf("commit-tree", StringComparison.Ordinal);
        var push = body.IndexOf("remote push", StringComparison.Ordinal);
        apply.Should().BeGreaterThan(0);
        again.Should().BeGreaterThan(apply);
        commit.Should().BeGreaterThan(again, "nothing is committed before the check passes");
        push.Should().BeGreaterThan(commit);
    }

    [Test]
    public void ResultSchema_KeySet_EqualsTheParserReadSet()
    {
        using var schema = JsonDocument.Parse(ReadRunnerFile("result.schema.json"));
        var required = schema.RootElement.GetProperty("required").EnumerateArray()
            .Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
        var properties = schema.RootElement.GetProperty("properties").EnumerateObject()
            .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        required.Should().BeEquivalentTo(ParserReadKeys(),
            "the runner must emit exactly what AgentResultArtifactParser reads — a key it "
            + "drops silently becomes a default value on Tamma's side");
        properties.Should().BeEquivalentTo(required, "every declared property is required");
    }

    [Test]
    public void DeliveryScript_KeySet_EqualsTheSchemaKeySet()
    {
        var script = ReadRunnerFile("scripts", "deliver-changes.sh");
        var match = Regex.Match(script, "(?m)^TAMMA_RESULT_KEYS=\"([^\"]+)\"");
        match.Success.Should().BeTrue("deliver-changes.sh declares its emitted key set as TAMMA_RESULT_KEYS");

        var scriptKeys = match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        scriptKeys.Should().BeEquivalentTo(ParserReadKeys(),
            "the script self-checks its output against this list at runtime, so the list is "
            + "the contract the customer's run enforces");

        // The literal jq object the script builds must name them too — the list
        // alone would pass while the emitted JSON drifted.
        foreach (var key in scriptKeys)
            script.Should().Contain($"    {key}: ", $"the jq result object must set '{key}'");
    }

    [Test]
    public void DeliveryScript_ReadsOnlyWhatTheAgentsReportHolds()
    {
        var report = Regex.Match(ReadRunnerFile("scripts", "collect-results.sh"), "(?m)^TAMMA_REPORT_KEYS=\"([^\"]+)\"")
            .Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        report.Should().NotBeEmpty();
        var deliver = ReadRunnerFile("scripts", "deliver-changes.sh");
        Regex.Matches(deliver, @"\$r\.([a-z_]+)|said '\.([a-z_]+)")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Distinct()
            .Should().BeSubsetOf(report, "a key the report does not carry would always be empty");
    }

    [Test]
    public void DeliveryScript_TakesNoFactFromTheAgentsReport()
    {
        // These say what happened, so they come from Git, GitHub and the job itself.
        var deliver = ReadRunnerFile("scripts", "deliver-changes.sh");
        foreach (var fact in new[] { "success", "task", "issue_number", "branch_name", "tamma_session_id", "files_changed", "pr_number", "commit_sha", "duration_seconds", "agent_provider" })
        {
            var line = Regex.Match(deliver, $"(?m)^    {fact}: (.+)$").Groups[1].Value;
            line.Should().NotBeEmpty().And.NotContain("$r.", $"'{fact}' is not the agent's to say");
        }
    }

    [Test]
    public void Workflow_UploadsTheArtifactNameAndPath_TheAggregatorReads()
    {
        // ActionsResultAggregator lives in Tamma.Api, which this project does not
        // reference (the dependency runs the other way), so pin its constants as text.
        var aggregator = File.ReadAllText(Path.Combine(ElsaRoot(),
            "src", "Tamma.Api", "Services", "AgentDispatch", "ActionsResultAggregator.cs"));
        var artifactName = Regex.Match(aggregator, "ResultArtifactName = \"([^\"]+)\"").Groups[1].Value;
        var fileName = Regex.Match(aggregator, "ResultArtifactFileName = \"([^\"]+)\"").Groups[1].Value;
        artifactName.Should().NotBeEmpty();
        fileName.Should().NotBeEmpty();

        var yaml = ReadRunnerFile("tamma-agent.yml");
        yaml.Should().Contain($"name: {artifactName}",
            "the collector downloads the artifact BY NAME; a rename makes every run look empty");
        yaml.Should().Contain($"path: ${{{{ runner.temp }}}}/tamma-out/{fileName}",
            "the collector opens the zip entry ending in this filename");
        ReadRunnerFile("scripts", "deliver-changes.sh").Should().Contain($"RESULT_PATH=\"${{OUT_DIR}}/{fileName}\"");
    }

    // ================================================================
    // AC7 / AC9 — the install is a matched, versioned set
    // ================================================================

    [Test]
    public void AllRunnerFiles_CarryTheSameVersionMarker()
    {
        var files = new[]
        {
            RunnerPath("tamma-agent.yml"),
            RunnerPath("scripts", "run-claude-code.sh"),
            RunnerPath("scripts", "run-security-scan.sh"),
            RunnerPath("scripts", "collect-results.sh"),
            RunnerPath("scripts", "deliver-changes.sh"),
            RunnerPath("scripts", "check-secret-paths.sh"),
            RunnerPath("scripts", "tamma-channel.sh"),
            RunnerPath("scripts", "agent-user.sh"),
            RunnerPath("scripts", "agent-network.sh"),
            RunnerPath("install-runner.sh"),
        };

        var versions = files.ToDictionary(
            f => Path.GetFileName(f),
            f => Regex.Match(File.ReadAllText(f), "(?m)^# tamma-runner-version: (.+)$").Groups[1].Value.Trim());

        versions.Values.Should().OnlyContain(v => v.Length > 0, "every runner file carries the marker");
        versions.Values.Distinct().Should().ContainSingle(
            "the workflow refuses to run against scripts whose marker differs from its own, so a "
            + $"split version is a broken install: {string.Join(", ", versions.Select(kv => $"{kv.Key}={kv.Value}"))}");

        // The workflow also exports it, and the runtime check compares against that.
        ReadRunnerFile("tamma-agent.yml").Should().Contain($"TAMMA_RUNNER_VERSION: '{versions.Values.First()}'");
    }

    [Test]
    public void TammasOwnInstall_IsByteIdentical_ToTheCanonicalRunner()
    {
        // Tamma develops Tamma, so this repo is also a customer repo: its install
        // is the first consumer of the template and the cheapest drift detector.
        var repo = MonorepoRoot();
        var pairs = new (string Canonical, string Installed)[]
        {
            (RunnerPath("tamma-agent.yml"), Path.Combine(repo, ".github", "workflows", "tamma-agent.yml")),
            (RunnerPath("scripts", "run-claude-code.sh"), Path.Combine(repo, ".github", "tamma", "scripts", "run-claude-code.sh")),
            (RunnerPath("scripts", "run-security-scan.sh"), Path.Combine(repo, ".github", "tamma", "scripts", "run-security-scan.sh")),
            (RunnerPath("scripts", "collect-results.sh"), Path.Combine(repo, ".github", "tamma", "scripts", "collect-results.sh")),
            (RunnerPath("scripts", "deliver-changes.sh"), Path.Combine(repo, ".github", "tamma", "scripts", "deliver-changes.sh")),
            (RunnerPath("scripts", "check-secret-paths.sh"), Path.Combine(repo, ".github", "tamma", "scripts", "check-secret-paths.sh")),
            (RunnerPath("scripts", "secret-paths.v1.json"), Path.Combine(repo, ".github", "tamma", "scripts", "secret-paths.v1.json")),
            (RunnerPath("scripts", "tamma-channel.sh"), Path.Combine(repo, ".github", "tamma", "scripts", "tamma-channel.sh")),
            (RunnerPath("scripts", "agent-user.sh"), Path.Combine(repo, ".github", "tamma", "scripts", "agent-user.sh")),
            (RunnerPath("scripts", "agent-network.sh"), Path.Combine(repo, ".github", "tamma", "scripts", "agent-network.sh")),
        };

        foreach (var (canonical, installed) in pairs)
        {
            File.Exists(installed).Should().BeTrue(
                $"{installed} is Tamma's own install of the runner — re-run runner/github-actions/install-runner.sh");
            File.ReadAllText(installed).Should().Be(File.ReadAllText(canonical),
                $"{Path.GetFileName(installed)} drifted from the canonical template; "
                + "re-run install-runner.sh --upgrade instead of editing the installed copy");
        }
    }

    // ================================================================
    // task=review — read-only, no commit, verdict required
    // ================================================================

    [Test]
    public void ReviewRun_IsReadOnly_NeverCommits_AndMustReturnAVerdict()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml");
        // db flow: the read-only task list grows by review-migration and the db-* steps.
        yaml.Should().Contain(SaveSkip, "a review, a scan or a database step hands over no changes");
        ReadRunnerFile("scripts", "deliver-changes.sh").Should().Contain(
            "review|security-scan|deps-scan|investigate|review-migration|db-read|db-dry-run|db-write|db-apply) COMMITS=false ;;",
            "the delivery job decides it again from the dispatched task");
        yaml.Should().Contain("This is a READ-ONLY review",
            "a review gets review instructions, not \"implement the plan slice\"");
        yaml.Should().Contain("jq -r '.reviewPrompt // \"\"'", "the rendered code-review prompt drives the review");

        var agent = ReadRunnerFile("scripts", "run-claude-code.sh");
        agent.Should().Contain("rules=\"Bash,BashOutput,KillShell,TaskOutput,TaskStop,Edit,Write,MultiEdit,NotebookEdit,WebFetch,WebSearch,Task,Agent,Skill,SlashCommand,EnterPlanMode,ExitPlanMode,AskUserQuestion\"",
            "a review gets only read tools, and TAMMA_CLAUDE_EXTRA_ARGS cannot widen them");
        agent.Should().Contain("--setting-sources user",
            "a review must not load the untrusted branch's .claude/settings.json hooks");
        agent.Should().Contain("The review run modified the working tree",
            "a review that changed files fails instead of passing as a review");
        agent.Should().Contain("The review run moved HEAD",
            "a commit leaves the tree clean, so HEAD is checked too");
        agent.Should().Contain("did not end with a valid verdict");

        var collect = ReadRunnerFile("scripts", "collect-results.sh");
        collect.Should().Contain("The review run produced no verdict.",
            "a review without a verdict is reported as a failed run, never success");
        ReadRunnerFile("scripts", "deliver-changes.sh").Should().Contain("moved on the remote during the $2")
            .And.Contain("still_there \"$head\" \"$what\" \"$result\" && SUCCESS=true", "a push during the review fails it");
    }

    [Test]
    public void TheAgentJob_CanOnlyRead_AndKeepsNoCredentials()
    {
        var agent = AgentJob();
        Permissions(agent).Should().Equal("contents: read");
        agent.Should().Contain("persist-credentials: false").And.NotContain("persist-credentials: ${{")
            .And.NotContain("persist-credentials: true");
        agent.Should().NotContain("git push").And.NotContain("git commit");
        agent.Should().NotContain("name: tamma-result", "only the delivery job writes the result Tamma reads");
        ReadRunnerFile("tamma-agent.yml").Should().NotContain("tamma-review:", "a review runs in the same read-only job");
    }

    [Test]
    public void TheDeliveryJob_AloneCanWrite_AndRunsOnlyTheDefaultBranchsScripts()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");
        var deliver = DeliveryJob();
        Permissions(deliver).Should().Equal("contents: write", "issues: write", "pull-requests: write");
        yaml.Replace(deliver, "").Should().NotContain("contents: write").And.NotContain("issues: write").And.NotContain("pull-requests: write");

        deliver.Should().Contain("needs: tamma-agent\n    if: ${{ always() }}", "a cancelled or timed-out run still reports a result");
        deliver.Should().Contain("ref: ${{ github.event.repository.default_branch }}").And.Contain("persist-credentials: false");
        deliver.Should().NotContain("ref: ${{ inputs.branch_name }}", "the working branch is never checked out here");
        deliver.Should().NotContain("secrets.", "the delivery job needs no model or database key");
        var pinned = deliver.IndexOf("\"$(sha256 \"$path\")\" != \"${entry#*=}\"", StringComparison.Ordinal);
        pinned.Should().BeGreaterThan(0).And.BeLessThan(deliver.IndexOf("bash \"${TAMMA_SCRIPTS_DIR}/deliver-changes.sh\"", StringComparison.Ordinal),
            "the script runs only when it is the pinned one");
        Regex.Matches(deliver, @"(?m)^\s+uses: (.+)$").Select(m => m.Groups[1].Value).Should().Equal(
            "actions/checkout@v4", "actions/download-artifact@v4", "actions/upload-artifact@v4");

        var script = ReadRunnerFile("scripts", "deliver-changes.sh");
        script.Should().Contain("git init -q --bare").And.NotContain("--force")
            .And.Contain("GIT_CONFIG_KEY_0=core.hooksPath GIT_CONFIG_VALUE_0=/dev/null");
    }

    [Test]
    public void TheDeliveryJob_RunsOnGitHubsMachines_UnlessItsOwnLabelIsSet()
        => Regex.Match(DeliveryJob(), @"(?m)^    runs-on: (.+)$").Groups[1].Value.Trim()
            .Should().Be("${{ vars.TAMMA_PUSH_RUNNER_LABEL || 'ubuntu-latest' }}", "the agent's label never applies to it");

    [Test]
    public void TheResultUpload_ReplacesAnEarlierOne()
        => Regex.IsMatch(DeliveryJob(), @"name: tamma-result\n\s+path: \S.*result\.json\n\s+overwrite: true\n").Should().BeTrue(
            "Tamma refuses a run with two results");

    [Test]
    public void BothJobs_LeaveTheSameConflictsToAPerson()
    {
        static string Paths(string text) => Regex.Replace(
            Regex.Match(text, @"\*/migrations/\*\|[^)]*\)").Value, @"[\s\\]", "");
        var workflow = Paths(ReadRunnerFile("tamma-agent.yml"));
        workflow.Should().Contain("*/.github/workflows/*").And.Contain("*/infra/*");
        Paths(ReadRunnerFile("scripts", "deliver-changes.sh")).Should().Be(workflow);
    }

    /// <summary>The key goes to the key proxy (agent-user.sh); the agent and what follows it run as another user.</summary>
    [Test]
    public void TheProviderKey_IsInOneStep_AndTheAgentsStepsRunAsItsOwnUser()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");
        Regex.Matches(yaml, @"secrets\.(?!TAMMA_DB_)\w+").Select(m => m.Value).Should().Equal("secrets.ANTHROPIC_API_KEY");

        var steps = Regex.Split(AgentJob(), @"(?m)^      - (?=name: )").Skip(1)
            .ToDictionary(s => s[6..s.IndexOf('\n')], s => s);
        var user = steps["Give the agent its own user"];
        user.Should().Contain("PROVIDER_KEY: ${{ inputs.agent_provider == 'claude-code' && inputs.task != 'security-scan' && secrets.ANTHROPIC_API_KEY || '' }}")
            .And.Contain("agent-user.sh\" start");

        var names = steps.Keys.ToList();
        var after = names.Skip(names.IndexOf("Give the agent its own user") + 1).ToList();
        after.Where(n => steps[n].Contains("        shell: as-tamma-agent {0}\n")).Should().Equal(
            "Open Tamma channel", "Run coding agent", "Run security scan", "Save changes", "Collect the agent's report",
            "Close Tamma channel", "Check exact strings");
        // The runner's own user only uploads, or calls agent-user.sh: nothing of the branch.
        foreach (var name in after.Where(n => steps[n].Contains("        run: |\n") && !steps[n].Contains("shell: as-tamma-agent")))
            steps[name].Should().MatchRegex(@"agent-user\.sh"" (stop-proxy|take|finish)|agent-network\.sh"" report", name);
        names.IndexOf("Stop the key proxy").Should().Be(names.IndexOf("Run coding agent") + 1);
        names[^1].Should().Be("Remove the agent's user");
    }

    /// <summary>The list's variable reaches the step that limits the network, and what was refused reaches the result.</summary>
    [Test]
    public void TheAgentsNetwork_IsWired_FromTheVariableToTheResult()
    {
        var job = AgentJob();
        var user = Regex.Split(job, @"(?m)^      - (?=name: )").Single(s => s.StartsWith("name: Give the agent its own user\n", StringComparison.Ordinal));
        user.Should().Contain("          TAMMA_ALLOWED_HOSTS: ${{ vars.TAMMA_ALLOWED_HOSTS }}\n")
            .And.Contain("          TAMMA_TASK: ${{ inputs.task }}\n")
            .And.Contain("          TAMMA_SCAN_NPM_REGISTRY: ${{ vars.TAMMA_SCAN_NPM_REGISTRY }}\n");
        job.Should().Contain("      refused: ${{ steps.network.outputs.refused }}\n")
            .And.Contain("      - name: Show refused connections\n        id: network\n        if: always()\n");
        job.IndexOf("agent-network.sh\" report", StringComparison.Ordinal)
            .Should().BeLessThan(job.IndexOf("agent-user.sh\" finish", StringComparison.Ordinal), "the clean-up removes what the report reads");
        DeliveryJob().Should().Contain("          TAMMA_REFUSED: ${{ needs.tamma-agent.outputs.refused }}\n");

        // The limit is there before the agent's shell is, and before the checkout is the agent's.
        var script = ReadRunnerFile("scripts", "agent-user.sh").Replace("\r", "");
        var limited = script.IndexOf("/agent-network.sh\" start \"$AGENT_USER\" \"$GATE_USER\"", StringComparison.Ordinal);
        limited.Should().BeGreaterThan(0)
            .And.BeLessThan(script.IndexOf("chown -hR \"${AGENT_USER}:", StringComparison.Ordinal))
            .And.BeLessThan(script.IndexOf(">> \"$GITHUB_PATH\"", StringComparison.Ordinal))
            .And.BeLessThan(script.IndexOf("as_user \"$AGENT_USER\" sudo -n true", StringComparison.Ordinal));
    }

    [Test]
    public void TheKeyProxy_TakesItsAddressFromTheDefaultBranch()
    {
        ReadRunnerFile("tamma-agent.yml").Should().Contain("\n  TAMMA_ANTHROPIC_ADDRESS: 'https://api.anthropic.com'\n");
        ReadRunnerFile("scripts", "agent-user.sh").Should().Contain("git show \"refs/remotes/origin/${DEFAULT_BRANCH:?}:${path}\"");
    }

    /// <summary>A job gets only the secrets its workflow names, so no name is worked out at run time.</summary>
    [Test]
    public void TheWorkflow_NamesEverySecretItUses()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");
        Regex.IsMatch(yaml, @"secrets\s*\[|toJSON\(\s*secrets", RegexOptions.IgnoreCase).Should().BeFalse();
        var steps = Regex.Matches(yaml, @"(?m)^          TAMMA_DB_CREDENTIAL: >-\n((?:            .*\n)+)");
        steps.Should().HaveCount(2, "the agent's step, and the step that removes its value from the report");
        foreach (Match step in steps)
        {
            var named = Regex.Matches(step.Value, @"credentialName == '(\w+)' && secrets\.(\w+)");
            named.Should().OnlyContain(m => m.Groups[1].Value == m.Groups[2].Value);
            named.Select(m => m.Groups[1].Value).Should().Equal(
                Tamma.Core.Db.DbEnvironments.All.SelectMany(Tamma.Core.Db.DbAccess.CredentialNames));
        }
    }

    [Test]
    public void Investigate_IsReadOnly_NoTokenAndNoPush()
    {
        // The debug flows' read-only runs (runner 1.8.0): the answer is .tamma/report.json.
        var yaml = ReadRunnerFile("tamma-agent.yml");
        yaml.Should().Contain(SaveSkip, "an investigation hands over no changes");
        yaml.Should().Contain("Read only: change no file in the repository.");
        yaml.Should().Contain("if: always() && !contains(fromJSON('[\"review\",\"security-scan\",\"investigate\",\"review-migration\",\"db-read\",\"db-dry-run\",\"db-write\",\"db-apply\"]'), inputs.task)",
            "an investigation or a database step posts no issue comment");
    }

    [Test]
    public void ReviewPrepare_FailsOnAMissingOrEmptyDiff_AndMarksATruncatedOne()
    {
        var yaml = ReadRunnerFile("tamma-agent.yml");
        yaml.Should().Contain("there is nothing to review", "an empty diff fails the review");
        yaml.Should().Contain("cannot find the base branch", "a missing base fails the review");
        yaml.Should().Contain("review.diff.truncated", "a cut diff is marked for the verdict check");
        yaml.Should().Contain("TRUNCATED: only the first");
    }

    [Test]
    public void ReviewVerdict_IsOneContract_InTheRunner_AndTheFilter()
    {
        ReadRunnerFile("tamma-agent.yml").Should().Contain("\"summary\":{\"decision\":\"APPROVE|REQUEST_CHANGES\"");
        ReadRunnerFile("scripts", "run-claude-code.sh").Should().Contain(".summary.decision");
    }

    // ================================================================
    // task=review — the real verdict filter, run with jq
    // ================================================================

    private static (int Exit, string? Review, string Error) RunVerdictFilter(string answer, bool truncated = false)
    {
        var dir = Directory.CreateTempSubdirectory("tamma-verdict-");
        try
        {
            var output = Path.Combine(dir.FullName, "agent-output.json");
            var review = Path.Combine(dir.FullName, "review.json");
            File.WriteAllText(output, JsonSerializer.Serialize(new { type = "result", is_error = false, result = answer }));

            var psi = new System.Diagnostics.ProcessStartInfo("bash")
            {
                WorkingDirectory = dir.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in new[] { RunnerPath("scripts", "run-claude-code.sh"), "--extract-verdict", output, review, truncated ? "true" : "false" })
                psi.ArgumentList.Add(a);
            psi.Environment["TAMMA_DIR"] = dir.FullName;

            using var p = System.Diagnostics.Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            p.WaitForExit(60_000).Should().BeTrue("the filter must finish quickly");
            var error = File.Exists(Path.Combine(dir.FullName, "agent-error.txt"))
                ? File.ReadAllText(Path.Combine(dir.FullName, "agent-error.txt")) : stdout.Result + stderr.Result;
            return (p.ExitCode, File.Exists(review) ? File.ReadAllText(review) : null, error);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static void RequireJq()
    {
        foreach (var tool in new[] { "bash", "jq" })
        {
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tool, "--version")
                    { RedirectStandardOutput = true, RedirectStandardError = true })!;
                p.WaitForExit();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Ignore($"{tool} is not installed; the runner's verdict filter needs it");
            }
        }
    }

    private static JsonElement Verdict(string answer, bool truncated = false)
    {
        var (exit, review, error) = RunVerdictFilter(answer, truncated);
        exit.Should().Be(0, error);
        review.Should().NotBeNullOrWhiteSpace();
        return JsonDocument.Parse(review!).RootElement;
    }

    private const string PromptShapedApprove =
        """{"issues":[],"summary":{"decision":"APPROVE","text":"Looks right.","filesReviewed":3,"issuesBySeverity":{"critical":0,"major":0,"minor":0,"style":0}}}""";

    [Test]
    public void VerdictFilter_ReadsTheVerdictAlone()
    {
        RequireJq();
        var v = Verdict(PromptShapedApprove);
        v.GetProperty("decision").GetString().Should().Be("approve");
        v.GetProperty("summary").GetString().Should().Be("Looks right.");
        v.GetProperty("comments").GetArrayLength().Should().Be(0);
    }

    [Test]
    public void VerdictFilter_ReadsTheVerdict_AfterProseWithBraces_AndInACodeFence()
    {
        RequireJq();
        var answer = """
            I read `void Bar() { return; }` and the stray { brace in Foo, plus a "quote.

            ```json
            {"issues":[{"file":"src/a.cs","line":"12","severity":"Major","category":"bug","issue":"Closes over } in a loop","fix":"Copy the variable"}],
             "summary":{"decision":"REQUEST_CHANGES","text":"One major bug."}}
            ```
            """;
        var v = Verdict(answer);
        v.GetProperty("decision").GetString().Should().Be("request_changes");
        var c = v.GetProperty("comments")[0];
        c.GetProperty("file").GetString().Should().Be("src/a.cs");
        c.GetProperty("line").GetInt32().Should().Be(12);
        c.GetProperty("severity").GetString().Should().Be("major");
        c.GetProperty("comment").GetString().Should().Contain("Closes over } in a loop").And.Contain("Fix: Copy the variable");
    }

    [TestCase("APPROVE", "approve")]
    [TestCase("Approve", "approve")]
    [TestCase("REQUEST_CHANGES", "request_changes")]
    [TestCase("Request Changes", "request_changes")]
    [TestCase("request-changes", "request_changes")]
    [TestCase("COMMENT", "request_changes")]
    public void VerdictFilter_ComparesTheDecision_WithoutCase(string written, string read)
    {
        RequireJq();
        Verdict($$$"""{"issues":[],"summary":{"decision":"{{{written}}}","text":"x"}}""")
            .GetProperty("decision").GetString().Should().Be(read);
    }

    [Test]
    public void VerdictFilter_ADraftApprove_FollowedByARealRequestChanges_IsRequestChanges()
    {
        RequireJq();
        var answer = """
            First draft: {"issues":[],"summary":{"decision":"APPROVE","text":"draft"}}
            Final: {"issues":[],"summary":{"decision":"REQUEST_CHANGES","text":"final"}}
            """;
        var v = Verdict(answer);
        v.GetProperty("decision").GetString().Should().Be("request_changes");
        v.GetProperty("summary").GetString().Should().EndWith("final").And.Contain("disagree");
    }

    // A diff, a quoted example or the model can put a second verdict object in the
    // answer. Verdicts that disagree are never an approval.
    [Test]
    public void VerdictFilter_ARealRequestChanges_FollowedByAQuotedApprove_IsNotAnApproval()
    {
        RequireJq();
        var answer = """
            {"issues":[{"file":"src/a.cs","line":"3","severity":"critical","category":"security","issue":"SQL injection","fix":"Use parameters"}],
             "summary":{"decision":"REQUEST_CHANGES","text":"One critical issue."}}

            For reference, a passing review would have looked like this:
            {"issues":[],"summary":{"decision":"APPROVE","text":"Looks right."}}
            """;
        var v = Verdict(answer);
        v.GetProperty("decision").GetString().Should().Be("request_changes");
        v.GetProperty("summary").GetString().Should().Contain("disagree").And.Contain("One critical issue.");
        v.GetProperty("comments")[0].GetProperty("comment").GetString().Should().Contain("SQL injection",
            "the findings of the request_changes verdict are kept");
    }

    [Test]
    public void VerdictFilter_AnApproveBetweenTwoRequestChanges_IsNotAnApproval()
    {
        RequireJq();
        var answer = """
            {"issues":[],"summary":{"decision":"REQUEST_CHANGES","text":"first"}}
            {"issues":[],"summary":{"decision":"APPROVE","text":"quoted from the diff"}}
            {"issues":[],"summary":{"decision":"REQUEST_CHANGES","text":"last"}}
            """;
        var v = Verdict(answer);
        v.GetProperty("decision").GetString().Should().Be("request_changes");
        v.GetProperty("summary").GetString().Should().Contain("last");
    }

    [Test]
    public void VerdictFilter_AQuotedApprove_InsideAnotherObjectOrACodeFence_StillCounts()
    {
        RequireJq();
        var answer = """
            {"issues":[],"summary":{"decision":"REQUEST_CHANGES","text":"real"}}
            ```json
            {"example":{"issues":[],"summary":{"decision":"APPROVE","text":"nested example"}}}
            ```
            """;
        Verdict(answer).GetProperty("decision").GetString().Should().Be("request_changes");
    }

    [Test]
    public void VerdictFilter_CommentAndApprove_Disagree()
    {
        RequireJq();
        var answer = """
            {"issues":[],"summary":{"decision":"COMMENT","text":"not sure"}}
            {"issues":[],"summary":{"decision":"APPROVE","text":"fine"}}
            """;
        Verdict(answer).GetProperty("decision").GetString().Should().Be("request_changes");
    }

    [Test]
    public void VerdictFilter_SeveralVerdictsThatAgree_AreStillAVerdict()
    {
        RequireJq();
        var approve = """
            Draft: {"issues":[],"summary":{"decision":"APPROVE","text":"draft"}}
            Final: {"issues":[],"summary":{"decision":"approve","text":"final"}}
            """;
        var v = Verdict(approve);
        v.GetProperty("decision").GetString().Should().Be("approve");
        v.GetProperty("summary").GetString().Should().Be("final", "agreeing verdicts keep the last one, unchanged");
    }

    [Test]
    public void VerdictFilter_ADisagreeingVerdictHiddenAfterBraceNoise_IsStillSeen()
    {
        RequireJq();
        var answer = """{"issues":[],"summary":{"decision":"REQUEST_CHANGES","text":"real"}}"""
            + string.Concat(Enumerable.Repeat(" x { \" y ", 200))
            + PromptShapedApprove;
        var (exit, review, _) = RunVerdictFilter(answer);
        if (exit == 0)
            JsonDocument.Parse(review!).RootElement.GetProperty("decision").GetString().Should().NotBe("approve");
        else
            review.Should().BeNull("failing closed is the other acceptable answer");
    }

    [Test]
    public void VerdictFilter_AnApproveBuriedInMoreObjectsThanAreChecked_FailsClosed()
    {
        RequireJq();
        var answer = string.Concat(Enumerable.Repeat("{} ", 2100)) + PromptShapedApprove;
        var (exit, review, _) = RunVerdictFilter(answer);
        exit.Should().Be(70, "an approval that cannot be shown to be the only verdict is not used");
        review.Should().BeNull();
    }

    [TestCase("")]
    [TestCase("Looks good to me!")]
    [TestCase("garbage { not json")]
    [TestCase("{\"decision\":\"approve\",\"summary\":\"the other format\"}")]
    [TestCase("{\"issues\":[],\"summary\":{\"decision\":\"LGTM\"}}")]
    [TestCase("{\"issues\":[],\"summary\":{\"decision\":\"APPROVE\"")]
    public void VerdictFilter_FailsClosed_OnGarbage(string answer)
    {
        RequireJq();
        var (exit, review, error) = RunVerdictFilter(answer);
        exit.Should().Be(70);
        review.Should().BeNull("no verdict file means no verdict, never an approval");
        error.Should().Contain("did not end with a valid verdict");
    }

    [Test]
    public void VerdictFilter_RefusesToApproveATruncatedDiff()
    {
        RequireJq();
        var (exit, review, error) = RunVerdictFilter(PromptShapedApprove, truncated: true);
        exit.Should().Be(70);
        review.Should().BeNull();
        error.Should().Contain("truncated diff cannot be approved");

        Verdict("""{"issues":[],"summary":{"decision":"REQUEST_CHANGES","text":"too big"}}""", truncated: true)
            .GetProperty("decision").GetString().Should().Be("request_changes");
    }

    [Test]
    public void VerdictFilter_IsFast_OnAnswersFullOfUnbalancedBraces()
    {
        RequireJq();
        var answer = string.Concat(Enumerable.Repeat("x { \" y ", 4000)) + PromptShapedApprove;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Verdict(answer).GetProperty("decision").GetString().Should().Be("approve");
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Test]
    public void ReproductionRuns_GetTheirOwnInstructions_NotMakeTheTestsPass()
    {
        // Prompt audit 2026-12, open bug 13: the debug reproduction run's result is a
        // failing test, so it must not get the generic "make them pass" step.
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");
        var start = yaml.IndexOf("if [ \"$AGENT_ACTION\" = \"write-regression-test\" ] || [ \"$AGENT_ACTION\" = \"generate-test-data\" ]; then", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, "the reproduction actions are matched in the instructions step");
        var elseAt = yaml.IndexOf("\n                el", start, StringComparison.Ordinal);
        var branch = yaml[start..elseAt];

        branch.Should().Contain("Leave it failing").And.Contain("Do not make it pass").And.Contain("Do not fix it");
        branch.Should().NotContain("make them pass");
        yaml[elseAt..].Should().Contain("Run the repo's tests and make them pass.", "other write runs keep the generic step");
    }

    [Test]
    public void DebugFixRuns_GetTheChecklistAndReceiptInstructions()
    {
        // The SaaS debugging fix (developer / implement-fix, plan kind debug-fix) runs in the
        // runner, which commits; it must record the checklist evidence in .tamma/report.json.
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");
        var start = yaml.IndexOf("elif [ \"$AGENT_ACTION\" = \"implement-fix\" ] && [ \"$(jq -r '.kind // \"\"' \"$PLAN_SLICE\" 2>/dev/null)\" = \"debug-fix\" ]; then", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, "debug-fix runs are matched in the instructions step");
        var elseAt = yaml.IndexOf("\n                else\n", start, StringComparison.Ordinal);
        var branch = yaml[start..elseAt];

        branch.Should().Contain("root cause").And.Contain("checklist").And.Contain("afterTheFix")
            .And.Contain(".tamma/report.json").And.Contain("regression test").And.Contain("the runner does that");
        Tamma.Core.Debugging.DebugFixRun.FixPlanKind.Should().Be("debug-fix");
    }

    [Test]
    public void QualityFixRuns_GetTheChecklistAndReceiptInstructions()
    {
        // The testing-pipeline auto-fix (developer / implement-fix, plan kind quality-fix) runs in
        // the runner, which commits; it must record the checklist evidence in .tamma/report.json.
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");
        var start = yaml.IndexOf("elif [ \"$AGENT_ACTION\" = \"implement-fix\" ] && [ \"$(jq -r '.kind // \"\"' \"$PLAN_SLICE\" 2>/dev/null)\" = \"quality-fix\" ]; then", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, "quality-fix runs are matched in the instructions step");
        var elseAt = yaml.IndexOf("\n                else\n", start, StringComparison.Ordinal);
        var branch = yaml[start..elseAt];

        branch.Should().Contain("checklist").And.Contain(".tamma/report.json").And.Contain("lint-disable")
            .And.Contain("Do not skip, weaken or delete a test").And.Contain("the runner does that");
        Tamma.Core.Debugging.DebugFixRun.QualityFixPlanKind.Should().Be("quality-fix");
    }

    [Test]
    public void ADebugFixThatDeletesTheRegressionTest_FailsTheRunAndPushesNothing()
    {
        // A fix that removed the regression test would turn CI green without fixing anything.
        var yaml = ReadRunnerFile("tamma-agent.yml").Replace("\r", "");
        var agentStep = yaml[yaml.IndexOf("- name: Run coding agent", StringComparison.Ordinal)..yaml.IndexOf("- name: Save changes", StringComparison.Ordinal)];
        agentStep.Should().Contain("= \"debug-fix\" ]; then")
            .And.Contain(".regressionTestFiles // [] | .[] | strings")
            .And.Contain("regression-test-removed:")
            .And.Contain("exit 1");

        // The delivery job checks it again, against the dispatched plan and before the commit.
        var deliver = ReadRunnerFile("scripts", "deliver-changes.sh");
        var body = deliver[deliver.IndexOf("\ndeliver() {", StringComparison.Ordinal)..];
        body.IndexOf("fail \"regression-test-removed:", StringComparison.Ordinal)
            .Should().BeGreaterThan(0).And.BeLessThan(body.IndexOf("commit-tree", StringComparison.Ordinal));
        deliver.Should().Contain(".inputs.plan_json").And.Contain("GITHUB_EVENT_PATH");
    }
}
