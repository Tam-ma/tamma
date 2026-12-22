using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Blocker;
using Tamma.Activities.Tests.Workflows;
using Tamma.Core.Acceptance;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;
using Tamma.Core.Release;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.ReplyFields;

/// <summary>
/// <c>contracts/reply-fields.v1.json</c>: the fields and values the engine reads from each role and action's reply. The
/// flows repo checks its prompts against it. After a reader changes, run these tests with <c>TAMMA_UPDATE_REPLY_FIELDS=1</c>
/// and change the prompt there too.
/// </summary>
[TestFixture]
public class ReplyFieldsFile
{
    private const string FileName = "contracts/reply-fields.v1.json";
    private static readonly string s_root = Root();

    private static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Tamma.sln"))) folder = folder.Parent;
        return folder!.FullName;
    }

    internal static string Source(string path) => File.ReadAllText(Path.Combine(s_root, "src", path));

    // ── the shapes ──────────────────────────────────────────────────────

    /// <summary>The replies in here only have to be accepted; their texts are never exported.</summary>
    private static readonly Dictionary<string, ReplyShape> Shapes = DocumentShapes().Concat(OtherShapes()).ToDictionary(s => s.Key, s => s.Value);

    private static IEnumerable<KeyValuePair<string, ReplyShape>> DocumentShapes()
    {
        foreach (var type in DocumentTypeRegistry.All.Where(t => t is not (ClarificationDocumentType or ReviewDocumentType or TestSpecDocumentType or AcceptanceCriteriaDocumentType or AmbiguityAssessmentDocumentType or FindingsDocumentType)))
            yield return new(type.Key, ReplyShape.Of(type, type.PayloadClrType.Name));
        yield return new("acceptance-criteria", ReplyShape.Of(new AcceptanceCriteriaDocumentType(), "AcceptanceCriteria",
            """{"issueId":"1","criteria":[{"id":"AC-1","form":"given-when-then","given":"x","when":"x","then":"x","verifiable":true}]}""",
            """{"issueId":"1","criteria":[{"id":"AC-1","form":"checklist","statement":"x","verifiable":true}]}"""));
        yield return new("ambiguity-assessment", ReplyShape.Of(new AmbiguityAssessmentDocumentType(), "AmbiguityAssessment",
            """{"score":0.5,"confidence":0.5,"rationale":"x","ambiguities":[{"type":"vague","description":"x","severity":"low","recommendation":"x"}]}"""));
        yield return new("findings", ReplyShape.Of(new FindingsDocumentType(), "Findings",
            """{"topic":"x","summary":"x","overallConfidence":0.5,"findings":[{"rank":1,"title":"x","summary":"x","relevance":0.5,"confidence":0.5,"citations":["x"],"blocker":{"issueId":"1","owningRole":"developer"}}]}"""));
        yield return new("test-spec", ReplyShape.Of(new TestSpecDocumentType(), "TestSpec", """{"testCases":[{"taskId":"1","behavior":"x"}]}"""));
        yield return new("clarification-questions", ReplyShape.Of(new ClarificationDocumentType(), "Clarification",
            """{"phase":"questions","questions":["What?"]}""",
            """{"phase":"questions","questions":["What?"],"resolutions":[{"questionId":"Q-1","requirement":"x"}]}"""));
        yield return new("clarification-resolution", ReplyShape.Of(new ClarificationDocumentType(), "Clarification",
            """{"phase":"resolution","clarifiedRequirement":"x","questions":["What?"],"resolutions":[{"questionId":"Q-1","requirement":"x"}],"remainingAmbiguities":[],"resolved":true}"""));

        // A reviewer's reply is read by ReviewProducerHelper: the review document, or one of the two older verdicts.
        var review = ReplyShape.Of(new ReviewDocumentType(), "Review");
        string[] sources = ["Tamma.Core/Documents/Types/Review.cs", "Tamma.Core/Documents/Types/ReviewDocumentType.cs", "Tamma.Core/Documents/DocumentTypeKey.cs"];
        yield return new("review", new()
        {
            Reader = review.Reader, Fields = review.Fields, Good = review.Good, Refusals = review.Refusals, Sources = sources,
        });
        var issues = new Dictionary<string, string>
        {
            ["issues"] = "array", ["issues[]"] = "object", ["issues[].severity"] = "string", ["issues[].category"] = "string",
            ["issues[].issue"] = "string", ["issues[].description"] = "string", ["issues[].recommendation"] = "string",
            ["issues[].suggestedFix"] = "string", ["issues[].task"] = "string", ["issues[].file"] = "string", ["issues[].line"] = "string",
        };
        yield return new("review-verdict", new()
        {
            Reader = "ReviewProducerHelper.MapReviewerReply", Refusals = Reviewer, Sources = sources,
            Fields = new Dictionary<string, string>(issues)
            {
                ["verdict"] = "object", ["verdict.decision"] = "string", ["verdict.summary"] = "string",
                ["verdict.blockingIssues"] = "array", ["verdict.blockingIssues[]"] = "string",
            },
            Refused = ["verdict.blockingIssues[]"], // Read as an issue without a suggested fix.
            Good = ["""{"verdict":{"decision":"REQUEST_CHANGES","summary":"x"},"issues":[{"severity":"major","category":"style","issue":"x","recommendation":"x"}]}"""],
        });
        yield return new("review-verdict-text", new()
        {
            Reader = "ReviewProducerHelper.MapReviewerReply", Refusals = Reviewer, Sources = sources,
            Fields = new Dictionary<string, string>(issues) { ["verdict"] = "string", ["comments"] = "string" },
            Good = ["""{"verdict":"REQUEST_CHANGES","comments":"x","issues":[{"severity":"major","category":"style","issue":"x","recommendation":"x"}]}"""],
        });
    }

    private static readonly ReviewSubject Subject = new() { Kind = "diff", Repository = "a/b", PrNumber = 1 };

    private static IReadOnlyCollection<string> Reviewer(string json)
        => ReviewProducerHelper.MapReviewerReply(json, Subject).Violations.Select(v => v.Code).ToHashSet();

    private static object Triage(string json) => ReviewFeedbackPlan.ParseTriage(json, """[{"id":"t","path":"a","comments":[]}]""").Single();

    private static IReadOnlyCollection<string> Refused(bool refused) => refused ? ["refused"] : [];

    private static IEnumerable<KeyValuePair<string, ReplyShape>> OtherShapes()
    {
        yield return new("stage-status", new()
        {
            Reader = "DeploymentPipelineWorkflow.ParseStageStatus",
            Fields = new Dictionary<string, string> { ["status"] = "string" },
            Good = ["""{"status":"success"}"""],
            Refusals = json => Refused(DeploymentPipelineWorkflow.ParseStageStatus(new Dictionary<string, object> { ["llmResponse"] = json }).Status != "success"),
            Sources = ["Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow.cs"],
            Otherwise = new Dictionary<string, string> { ["status"] = "failed" },
        });
        yield return new("question-list", new()
        {
            Reader = "AssessmentWorkflow.ParseQuestionsResult",
            Fields = new Dictionary<string, string> { ["[]"] = "string" },
            Good = ["""["x"]"""],
            Refusals = json => Refused(AssessmentWorkflow.ParseQuestions(json, 1) is null),
            Sources = [],
        });
        yield return new("questions", new()
        {
            Reader = "AssessmentWorkflow.ParseQuestionsResult",
            Fields = new Dictionary<string, string> { ["questions"] = "array", ["questions[]"] = "string" },
            Good = ["""{"questions":["x"]}"""],
            Refusals = json => Refused(AssessmentWorkflow.ParseQuestions(json, 1) is null),
            Sources = [],
        });
        yield return new("assessment-analysis", new()
        {
            Reader = "AssessmentWorkflow.ParseAnalysisResult",
            Fields = new Dictionary<string, string>
            {
                ["confidence"] = "number", ["rationale"] = "string", ["gaps"] = "array", ["gaps[]"] = "string",
                ["strengths"] = "array", ["strengths[]"] = "string",
            },
            Good = ["""{"confidence":0.5,"rationale":"x","gaps":["x"],"strengths":["x"]}"""],
            Refusals = json => Refused(AssessmentWorkflow.ParseAnalysis(json) is null),
            Sources = [],
        });
        yield return new("acceptance-decision", new()
        {
            Reader = "FinalAcceptance.ReadDecision",
            Fields = new Dictionary<string, string>
            {
                ["decision"] = "string", ["summary"] = "string", ["gaps"] = "array", ["gaps[]"] = "object",
                ["gaps[].criterionId"] = "string", ["gaps[].missing"] = "string",
            },
            Good = ["""{"decision":"gaps","gaps":[{"criterionId":"x","missing":"x"}],"summary":"x"}"""],
            // A gap without an id or a text is left out.
            Refusals = json => Refused(FinalAcceptance.ReadDecision(json) is not { Gaps.Count: > 0 }),
            Sources = ["Tamma.Core/Acceptance/FinalAcceptance.cs"],
        });
        yield return new("stakeholder-summary", new()
        {
            Reader = "ContextGatheringWorkflow.ExtractPO", Lenient = true,
            Fields = new Dictionary<string, string> { ["summary"] = "string", ["links"] = "array" },
            Good = ["""{"summary":"x","links":[]}"""],
            Refusals = _ => [],
            Sources = [],
        });
        yield return new("review-threads", new()
        {
            Reader = "ReviewFeedbackPlan.ParseTriage",
            Fields = new Dictionary<string, string>
            {
                ["threads"] = "array", ["threads[]"] = "object", ["threads[].threadId"] = "string",
                ["threads[].decision"] = "string", ["threads[].reply"] = "string",
            },
            Good = ["""{"threads":[{"threadId":"t","decision":"answer","reply":"mine"}]}"""],
            Refusals = json => Refused(Triage(json).Equals(Triage("{}"))),
            Ids = ["threads[].threadId"],
            Sources = ["Tamma.Activities/ADL/ReviewFeedbackPlan.cs"],
            Otherwise = new Dictionary<string, string> { ["threads[].decision"] = "needs-human" },
        });
        yield return new("release-plan", new()
        {
            Reader = "ReleasePlan.ParsePlan",
            Fields = new Dictionary<string, string> { ["bump"] = "string", ["blockers"] = "array", ["blockers[]"] = "string", ["summary"] = "string" },
            Good = ["""{"bump":"minor","blockers":["x"],"summary":"x"}"""],
            Refusals = json => Refused(ReleasePlan.ParsePlan(json, "patch") is null),
            Sources = ["Tamma.Core/Release/ReleasePlan.cs"],
        });
        yield return new("blocker", new()
        {
            Reader = "ClassifyBlockerActivity.ParseAIDiagnosis", Lenient = true,
            Fields = new Dictionary<string, string>
            {
                ["blocker_type"] = "string", ["confidence"] = "number", ["root_cause"] = "string", ["recommended_approach"] = "string",
                ["recommended_intervention"] = "string", ["evidence"] = "array", ["evidence[]"] = "string",
            },
            Good = ["""{"blocker_type":"environment_issue"}"""],
            Refusals = json =>
            {
                var type = JsonNode.Parse(json)!["blocker_type"]!.GetValue<string>();
                return Refused(ClassifyBlockerActivity.MapStringToBlockerCategory(type) == ClassifyBlockerActivity.MapStringToBlockerCategory("")
                               && !type.Equals("technicalknowledgegap", StringComparison.OrdinalIgnoreCase));
            },
            Sources = ["Tamma.Activities/Blocker/ClassifyBlockerActivity.cs"],
            Otherwise = new Dictionary<string, string> { ["blocker_type"] = "technicalknowledgegap" },
        });
    }

    /// <summary>What the pairs without a fail-closed reader read. An empty list: the reply is used as text.</summary>
    private static readonly Dictionary<string, string[]> Unbound = new()
    {
        ["senior_developer/mentor-feedback"] = [], ["senior_developer/code-review"] = [], ["tech_writer/summarize-changes"] = [],
        ["tech_writer/write-release-notes"] = [], ["developer/context-scan"] = [], ["tester/context-scan"] = [],
        ["security/context-scan"] = [], ["devops/context-scan"] = [], ["architect/context-scan"] = [],
        ["product_owner/review-acceptance"] = ["acceptance-decision"], ["product_owner/summarize-stakeholder"] = ["stakeholder-summary"],
        ["senior_developer/triage-pr"] = ["review-threads"], ["project_manager/coordinate-release"] = ["release-plan"],
        ["senior_developer/resolve-blocker"] = ["blocker"],
    };

    /// <summary>The readers that also take, or fall back to, the whole reply as text.</summary>
    private static readonly HashSet<string> AlsoText = ["product_owner/summarize-stakeholder"];

    private static readonly string[] ReviewShapes = ["review", "review-verdict", "review-verdict-text"];

    // ── the file ────────────────────────────────────────────────────────

    private static string Build()
    {
        var reviewers = ReviewerSelectionHelper.AllDispatchablePairs.Select(p => $"{p.Role}/{p.Action}").ToHashSet();
        var cells = new JsonObject();
        foreach (var (role, action, parser, expected) in ContractBindingTests.ReplyReaders().OrderBy(r => $"{r.Role}/{r.Action}", StringComparer.Ordinal))
        {
            var cell = $"{role}/{action}";
            string[] own = cell == "product_owner/clarify-requirements" ? ["clarification-questions"]
                : cell == "product_owner/incorporate-answers" ? ["clarification-resolution"]
                : parser is not null ? Shapes.Where(s => s.Value.Reader == parser).Select(s => s.Key).ToArray()
                : Unbound.TryGetValue(cell, out var read) ? read
                : reviewers.Contains(cell) ? [] : throw new InvalidOperationException($"Say in {nameof(Unbound)} what reads the reply of {cell}.");
            if (parser is not null && own.Length == 0) throw new InvalidOperationException($"No shape for {parser} ({cell}).");
            var shapes = own.Concat(reviewers.Contains(cell) ? ReviewShapes : []).Distinct().Order(StringComparer.Ordinal).ToList();
            // A name the reader never reads is not asked for.
            var known = shapes.SelectMany(s => Names(Shapes[s])).ToHashSet();
            cells[cell] = new JsonObject
            {
                ["shapes"] = new JsonArray(shapes.Select(s => (JsonNode)s).ToArray()),
                ["text"] = AlsoText.Contains(cell) || (Unbound.TryGetValue(cell, out var none) && none.Length == 0),
                ["askFor"] = new JsonArray(expected.Where(known.Contains).Select(f => (JsonNode)f).ToArray()),
            };
        }
        var file = new JsonObject
        {
            ["schema"] = "tamma.reply-fields.v1",
            ["cells"] = cells,
            ["shapes"] = new JsonObject(Shapes.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => KeyValuePair.Create(s.Key, (JsonNode?)s.Value.Export()))),
        };
        return file.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
    }

    private static IEnumerable<string> Names(ReplyShape shape)
        => shape.Fields.Keys.Select(p => p.Split('.')[^1].Replace("[]", "")).Where(n => n.Length > 0).Distinct();

    [Test]
    public void The_file_says_what_the_code_reads()
    {
        var path = Path.Combine(s_root, FileName);
        var built = Build();
        if (Environment.GetEnvironmentVariable("TAMMA_UPDATE_REPLY_FIELDS") == "1") File.WriteAllText(path, built);
        File.ReadAllText(path).Should().Be(built, $"{FileName} is written by this test with TAMMA_UPDATE_REPLY_FIELDS=1");
    }

    [Test]
    public void The_replies_used_to_probe_a_reader_are_accepted_and_have_every_field()
    {
        foreach (var (name, shape) in Shapes)
        {
            shape.Good.Should().NotBeEmpty(name);
            shape.Good.Should().OnlyContain(g => shape.Refusals(g).Count == 0, name);
        }
        Shapes.SelectMany(s => s.Value.NotProbed().Select(field => $"{s.Key}: {field}")).Should().BeEmpty();
    }

    /// <summary>These readers have no record to take the names from, so the names come from their code.</summary>
    [TestCase("Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow.cs", "ParseStageStatus(IDictionary", "stage-status")]
    [TestCase("Tamma.ElsaServer/Workflows/AssessmentWorkflow.cs", "ParseAnalysis(string", "assessment-analysis")]
    [TestCase("Tamma.Core/Acceptance/FinalAcceptance.cs", "ParseDecision(JsonElement", "acceptance-decision")]
    [TestCase("Tamma.ElsaServer/Workflows/ContextGatheringWorkflow.cs", "Id = \"ExtractPO\"", "stakeholder-summary")]
    [TestCase("Tamma.Activities/ADL/ReviewFeedbackPlan.cs", "ReadModelDecisions(string?", "review-threads")]
    [TestCase("Tamma.Core/Release/ReleasePlan.cs", "ParsePlan(string?", "release-plan")]
    [TestCase("Tamma.Activities/Blocker/ClassifyBlockerActivity.cs", "ParseAIDiagnosis(\n        string", "blocker")]
    [TestCase("Tamma.Core/Documents/Types/Review.cs", "FromLegacyVerdictJson(string", "review-verdict", "review-verdict-text",
        "Tamma.ElsaServer/Workflows/Helpers/ReviewProducerHelper.cs", "MapLegacyCellShape(string")]
    public void A_reader_without_a_record_reads_exactly_the_listed_names(string source, string method, params string[] more)
    {
        var read = NamesReadBy(source, method).ToList();
        if (more.Length > 2) read.AddRange(NamesReadBy(more[2], more[3]));
        read.Distinct().Should().BeEquivalentTo(more.Take(more.Length > 2 ? 2 : 1).SelectMany(s => Names(Shapes[s])).Distinct());
    }

    private static IEnumerable<string> NamesReadBy(string source, string method)
    {
        var text = Source(source).ReplaceLineEndings("\n");
        var start = text.IndexOf(method, StringComparison.Ordinal);
        start.Should().BePositive($"{method} is in {source}");
        var depth = 0;
        var end = text.IndexOf('{', start);
        for (var i = end; i < text.Length; i++)
        {
            if (text[i] == '{' && text[i - 1] != '\'') depth++;
            else if (text[i] == '}' && text[i - 1] != '\'' && --depth == 0) { end = i; break; }
        }
        return Regex.Matches(text[start..end], @"(?:TryGetProperty|Text|Str|GetString|ExtractStringList)\((?:\w+, )?""(\w+)""").Select(m => m.Groups[1].Value);
    }
}
