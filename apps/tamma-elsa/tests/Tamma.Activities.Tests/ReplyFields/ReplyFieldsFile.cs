using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Blocker;
using Tamma.Activities.Tests.Workflows;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Acceptance;
using Tamma.Core.CiHealth;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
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
    private static readonly Dictionary<string, ReplyShape> Shapes = DocumentShapes().Concat(OtherShapes()).Concat(OrchestratorShapes()).Concat(EscalationShapes()).ToDictionary(s => s.Key, s => s.Value);

    private static IEnumerable<KeyValuePair<string, ReplyShape>> DocumentShapes()
    {
        foreach (var type in DocumentTypeRegistry.All.Where(t => t is not (ClarificationDocumentType or ReviewDocumentType or TestSpecDocumentType or AcceptanceCriteriaDocumentType or AmbiguityAssessmentDocumentType or FindingsDocumentType
                     or TriageDecisionDocumentType or ThreatModelDocumentType or DiagnosisDocumentType)))
            yield return new(type.Key, ReplyShape.Of(type, type.PayloadClrType.Name));
        yield return new("acceptance-criteria", ReplyShape.Of(new AcceptanceCriteriaDocumentType(), "AcceptanceCriteria",
            """{"issueId":"1","criteria":[{"id":"AC-1","form":"given-when-then","given":"x","when":"x","then":"x","verifiable":true}]}""",
            """{"issueId":"1","criteria":[{"id":"AC-1","form":"checklist","statement":"x","verifiable":true}]}""") with
        {
            Rules = new Dictionary<string, ReplyShape.Rule>
            {
                ["criteria[].given"] = new("criteria[].form", ["given-when-then"]),
                ["criteria[].when"] = new("criteria[].form", ["given-when-then"]),
                ["criteria[].then"] = new("criteria[].form", ["given-when-then"]),
                ["criteria[].statement"] = new("criteria[].form", ["checklist"]),
            },
        });
        yield return new("triage-decision", ReplyShape.Of(new TriageDecisionDocumentType(), "TriageDecision",
            """{"kind":"chore","type":"chore","priority":"p2","complexity":"simple","automation":"auto","reasoning":"x","labels":["x"],"comment":"x","split":true,"splitReason":"x"}""",
            """{"type":"chore","priority":"p2","complexity":"simple","automation":"auto","reasoning":"x"}""") with
        {
            Rules = new Dictionary<string, ReplyShape.Rule> { ["kind"] = new(OrElse: ["type"]), ["splitReason"] = new("split", ["true"]) },
        });
        yield return new("threat-model", ReplyShape.Of(new ThreatModelDocumentType(), "ThreatModel",
            """{"assets":[{"id":"A1","name":"x"}],"threats":[{"id":"T1","assetRef":"A1","category":"spoofing","description":"x","mitigation":"x","residualRisk":"high"}],"escalation":"x"}""",
            """{"assets":[{"id":"A1","name":"x"}],"threats":[{"id":"T1","assetRef":"A1","category":"spoofing","description":"x","mitigation":"x","residualRisk":"low"}]}""") with
        {
            Rules = new Dictionary<string, ReplyShape.Rule> { ["escalation"] = new("threats[].residualRisk", ["high", "critical"]) },
        });
        yield return new("diagnosis", ReplyShape.Of(new DiagnosisDocumentType(), "Diagnosis",
            """{"analysisSummary":"x","hypotheses":[{"rank":1,"description":"x","confidence":0.5,"suggestedFix":"x","affectedFiles":["x"]}]}""",
            """{"analysisSummary":"x","hypotheses":[{"rank":1,"description":"x","confidence":0.5}]}""") with
        {
            Rules = new Dictionary<string, ReplyShape.Rule> { ["hypotheses[].affectedFiles"] = new("hypotheses[].suggestedFix") },
        });
        yield return new("ambiguity-assessment", ReplyShape.Of(new AmbiguityAssessmentDocumentType(), "AmbiguityAssessment",
            """{"score":0.5,"confidence":0.5,"rationale":"x","ambiguities":[{"type":"vague","description":"x","severity":"low","recommendation":"x"}]}"""));
        yield return new("findings", ReplyShape.Of(new FindingsDocumentType(), "Findings",
            """{"topic":"x","summary":"x","overallConfidence":0.5,"findings":[{"rank":1,"title":"x","summary":"x","relevance":0.5,"confidence":0.5,"citations":["x"],"blocker":{"issueId":"1","owningRole":"developer"}}]}"""));
        yield return new("test-spec", ReplyShape.Of(new TestSpecDocumentType(), "TestSpec", """{"testCases":[{"taskId":"1","behavior":"x"}]}"""));
        yield return new("clarification-questions", ReplyShape.Of(new ClarificationDocumentType(), "Clarification",
            """{"phase":"questions","questions":["What?"]}""",
            """{"phase":"questions","questions":["What?"],"resolutions":[{"questionId":"Q-1","requirement":"x"}]}"""));
        yield return new("clarification-resolution", ReplyShape.Of(new ClarificationDocumentType(), "Clarification",
            """{"phase":"resolution","clarifiedRequirement":"x","remainingAmbiguities":["x"],"resolved":true}""",
            """{"phase":"resolution","clarifiedRequirement":"x","questions":["What?"],"resolutions":[{"questionId":"Q-1","requirement":"x"}],"remainingAmbiguities":[],"resolved":true}""") with
        {
            Rules = new Dictionary<string, ReplyShape.Rule> { ["questions"] = new("resolutions[]") },
        });

        // A reviewer's reply is read by ReviewProducerHelper: the review document, the code-review prompts' shape, or one
        // of the two older verdicts.
        var review = ReplyShape.Of(new ReviewDocumentType(), "Review");
        string[] sources = ["Tamma.Core/Documents/Types/Review.cs", "Tamma.Core/Documents/Types/ReviewDocumentType.cs", "Tamma.Core/Documents/DocumentTypeKey.cs"];
        const string onCommit = """{"subject":{"kind":"diff","repository":"a/b","commitSha":"x"},"decision":"approve","summary":"x","issues":[]}""";
        yield return new("review", review with
        {
            Good = [.. review.Good, onCommit],
            Sources = sources,
            Rules = new Dictionary<string, ReplyShape.Rule>
            {
                ["subject.repository"] = new("subject.kind", ["diff"]),
                ["subject.prNumber"] = new("subject.kind", ["diff"], ["subject.commitSha"]),
                ["subject.documentId"] = new("subject.kind", ["document"]),
                ["subject.documentType"] = new("subject.kind", ["document"]),
            },
        });
        var issues = new Dictionary<string, string>
        {
            ["issues"] = "array", ["issues[]"] = "object", ["issues[].severity"] = "string", ["issues[].category"] = "string",
            ["issues[].issue"] = "string", ["issues[].description"] = "string", ["issues[].recommendation"] = "string",
            ["issues[].suggestedFix"] = "string", ["issues[].fix"] = "string", ["issues[].task"] = "string", ["issues[].file"] = "string", ["issues[].line"] = "string",
        };
        var fix = new Dictionary<string, ReplyShape.Rule> { ["issues[].recommendation"] = new(OrElse: ["issues[].suggestedFix", "issues[].fix"]) };
        string[] Good(string head) => new[] { "recommendation", "suggestedFix", "fix" }
            .Select(f => $$"""{{{head}},"issues":[{"severity":"major","category":"style","issue":"x","{{f}}":"x"}]}""").ToArray();
        yield return new("review-summary", new()
        {
            Reader = "ReviewProducerHelper.MapReviewerReply", Refusals = Reviewer, Sources = sources, Rules = fix,
            Fields = new Dictionary<string, string>(issues)
            {
                ["summary"] = "object", ["summary.decision"] = "string", ["summary.text"] = "string",
            },
            Good = Good(""" "summary":{"decision":"REQUEST_CHANGES","text":"x"} """),
        });
        yield return new("review-verdict", new()
        {
            Rules = fix, Reader = "ReviewProducerHelper.MapReviewerReply", Refusals = Reviewer, Sources = sources,
            Fields = new Dictionary<string, string>(issues)
            {
                ["verdict"] = "object", ["verdict.decision"] = "string", ["verdict.summary"] = "string",
                ["verdict.blockingIssues"] = "array", ["verdict.blockingIssues[]"] = "string",
            },
            Refused = ["verdict.blockingIssues[]"], // Read as an issue without a suggested fix.
            Good = Good(""" "verdict":{"decision":"REQUEST_CHANGES","summary":"x"} """),
        });
        yield return new("review-verdict-text", new()
        {
            Rules = fix, Reader = "ReviewProducerHelper.MapReviewerReply", Refusals = Reviewer, Sources = sources,
            Fields = new Dictionary<string, string>(issues) { ["verdict"] = "string", ["comments"] = "string" },
            Good = Good(""" "verdict":"REQUEST_CHANGES","comments":"x" """),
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
        yield return new("ci-diagnosis", new()
        {
            Reader = "CiHealthPlan.ParseDiagnosis",
            Fields = new Dictionary<string, string>
            {
                ["status"] = "string", ["summary"] = "string", ["data"] = "object", ["data.class"] = "string", ["data.intermittent"] = "boolean",
                ["data.suspect_change"] = "object", ["data.suspect_change.ref"] = "string",
            },
            Good = ["""{"status":"succeeded","summary":"x","data":{"class":"code","intermittent":false,"suspect_change":{"ref":"abcdef1"}}}"""],
            Refusals = json => Refused(CiHealthPlan.ParseDiagnosis(json).Cause is "unknown" or "not-diagnosed"),
            Sources = ["Tamma.Core/CiHealth/CiHealthPlan.cs"],
            Otherwise = new Dictionary<string, string> { ["data.class"] = "cannot_classify" },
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

    // ── the Orchestrator's answer to an acceptance request ──────────────

    private const string OrchestratorReader = "Tamma.Api/Services/Orchestrator/OrchestratorTurnOutcome.cs";

    private static IEnumerable<KeyValuePair<string, ReplyShape>> OrchestratorShapes()
    {
        yield return new("acceptance-self", new()
        {
            Reader = "OrchestratorOutcomeParser.ParseAcceptanceOutcome",
            Fields = new Dictionary<string, string>
            {
                ["routing"] = "string", ["reasoningSummary"] = "string", ["decision"] = "object",
                ["decision.kind"] = "string", ["decision.notes"] = "string", ["decision.reason"] = "string", ["decision.detail"] = "string",
            },
            Good =
            [
                """{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":"x"}""",
                """{"routing":"decide-self","decision":{"kind":"request-revision","notes":"x"},"reasoningSummary":"x"}""",
                """{"routing":"decide-self","decision":{"kind":"escalate","reason":"rounds-exhausted","detail":"x"},"reasoningSummary":"x"}""",
            ],
            Refusals = json => NotRead<OrchestratorTurnOutcome.DecideSelf>(json, o => o.ReasoningSummary),
            Sources = [OrchestratorReader, "Tamma.Core/Documents/Policy/AcceptanceDecision.cs"],
            Rules = new Dictionary<string, ReplyShape.Rule>
            {
                ["decision.notes"] = new("decision.kind", ["request-revision"]),
                ["decision.reason"] = new("decision.kind", ["escalate"]),
                ["decision.detail"] = new("decision.kind", ["escalate"]),
            },
        });
        yield return new("acceptance-handover", new()
        {
            Reader = "OrchestratorOutcomeParser.ParseAcceptanceOutcome",
            Fields = new Dictionary<string, string>
            {
                ["routing"] = "string", ["reasoningSummary"] = "string", ["roleWire"] = "string", ["basis"] = "string",
            },
            Good = ["""{"routing":"assign-to-role","roleWire":"admin","basis":"repo-access","reasoningSummary":"x"}"""],
            Refusals = json => NotRead<OrchestratorTurnOutcome.AssignToRole>(json, o => o.ReasoningSummary),
            Sources = [OrchestratorReader, "Tamma.Api/Authorization/TenantRoleHierarchy.cs"],
        });
    }

    private static IEnumerable<KeyValuePair<string, ReplyShape>> EscalationShapes()
    {
        yield return new("escalation-disposition", new()
        {
            Reader = "OrchestratorOutcomeParser.ParseEscalationOutcome", RefusesOtherFields = true,
            Fields = new Dictionary<string, string>
            {
                ["routing"] = "string", ["disposition"] = "string", ["note"] = "string", ["reasoningSummary"] = "string",
            },
            Good = ["""{"routing":"disposition","disposition":"resolved","note":"x","reasoningSummary":"x"}"""],
            Refusals = json => EscalationNotRead<OrchestratorTurnOutcome.DispositionEscalation>(json, o => o.ReasoningSummary),
            Sources = [OrchestratorReader],
        });
        yield return new("escalation-handover", new()
        {
            Reader = "OrchestratorOutcomeParser.ParseEscalationOutcome", RefusesOtherFields = true,
            Fields = new Dictionary<string, string>
            {
                ["routing"] = "string", ["roleWire"] = "string", ["basis"] = "string", ["reasoningSummary"] = "string",
            },
            Good = ["""{"routing":"assign-to-role","roleWire":"admin","basis":"repo-access","reasoningSummary":"x"}"""],
            Refusals = json => EscalationNotRead<OrchestratorTurnOutcome.AssignToRole>(json, o => o.ReasoningSummary),
            Sources = [OrchestratorReader, "Tamma.Api/Authorization/TenantRoleHierarchy.cs"],
        });
    }

    /// <summary>A reply that is not complete goes to the admins with the server's own reason instead of the reply's.</summary>
    private static IReadOnlyCollection<string> EscalationNotRead<T>(string json, Func<T, string> reasoning) where T : OrchestratorTurnOutcome
        => Refused(OrchestratorOutcomeParser.ParseEscalationOutcome(json) is not T read || reasoning(read) != JsonNode.Parse(json)!["reasoningSummary"]?.ToString());

    /// <summary>A reply that is not complete becomes an escalation with the server's own reason instead of the reply's.</summary>
    private static IReadOnlyCollection<string> NotRead<T>(string json, Func<T, string> reasoning) where T : OrchestratorTurnOutcome
        => Refused(OrchestratorOutcomeParser.ParseAcceptanceOutcome(json) is not T read || reasoning(read) != JsonNode.Parse(json)!["reasoningSummary"]?.ToString());

    /// <summary>The replies the server reads itself: no workflow asks for them.</summary>
    private static readonly Dictionary<string, (string[] Shapes, string[] AskFor)> ReadByTheServer = new()
    {
        ["orchestrator/decide-acceptance"] = (["acceptance-handover", "acceptance-self"],
            ["routing", "decision", "kind", "notes", "reason", "detail", "roleWire", "basis", "reasoningSummary"]),
        ["orchestrator/decide-escalation"] = (["escalation-disposition", "escalation-handover"],
            ["routing", "disposition", "note", "roleWire", "basis", "reasoningSummary"]),
    };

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

    private static readonly string[] ReviewShapes = ["review", "review-summary", "review-verdict", "review-verdict-text"];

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
        foreach (var (cell, (shapes, askFor)) in ReadByTheServer)
        {
            cells[cell] = new JsonObject
            {
                ["shapes"] = new JsonArray(shapes.Select(s => (JsonNode)s).ToArray()),
                ["text"] = false,
                ["askFor"] = new JsonArray(askFor.Select(f => (JsonNode)f).ToArray()),
            };
        }
        var file = new JsonObject
        {
            ["schema"] = "tamma.reply-fields.v1",
            ["extraFields"] = "ignored",
            ["cells"] = new JsonObject(cells.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => KeyValuePair.Create(c.Key, c.Value?.DeepClone()))),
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

    [Test]
    public void Every_reader_ignores_fields_it_does_not_know_unless_its_shape_says_it_refuses_them()
        => Shapes.SelectMany(s => s.Value.Good
                .Where(g => (s.Value.Refusals(ReplyShape.WithExtraFields(g)).Count > 0) != s.Value.RefusesOtherFields).Select(_ => s.Key))
            .Should().BeEmpty();

    /// <summary>These readers have no record to take the names from, so the names come from their code.</summary>
    [TestCase("Tamma.ElsaServer/Workflows/DeploymentPipelineWorkflow.cs", "ParseStageStatus(IDictionary", "stage-status")]
    [TestCase("Tamma.ElsaServer/Workflows/AssessmentWorkflow.cs", "ParseAnalysis(string", "assessment-analysis")]
    [TestCase("Tamma.Core/Acceptance/FinalAcceptance.cs", "ParseDecision(JsonElement", "acceptance-decision")]
    [TestCase("Tamma.ElsaServer/Workflows/ContextGatheringWorkflow.cs", "Id = \"ExtractPO\"", "stakeholder-summary")]
    [TestCase("Tamma.Activities/ADL/ReviewFeedbackPlan.cs", "ReadModelDecisions(string?", "review-threads")]
    [TestCase("Tamma.Core/Release/ReleasePlan.cs", "ParsePlan(string?", "release-plan")]
    [TestCase("Tamma.Activities/Blocker/ClassifyBlockerActivity.cs", "ParseAIDiagnosis(\n        string", "blocker")]
    [TestCase("Tamma.Core/CiHealth/CiHealthPlan.cs", "ParseDiagnosis(string?", "ci-diagnosis")]
    public void A_reader_without_a_record_reads_exactly_the_listed_names(string source, string method, string shape)
        => NamesReadBy(source, method).Distinct().Should().BeEquivalentTo(Names(Shapes[shape]));

    [Test]
    public void The_reviewer_reader_reads_exactly_the_listed_names()
    {
        const string helper = "Tamma.ElsaServer/Workflows/Helpers/ReviewProducerHelper.cs";
        NamesReadBy("Tamma.Core/Documents/Types/Review.cs", "FromLegacyVerdictJson(string")
            .Concat(NamesReadBy(helper, "Review MapLegacyCellShape(")).Concat(NamesReadBy(helper, "Review? ReadSummary(")).Distinct()
            .Should().BeEquivalentTo(ReviewShapes.Skip(1).SelectMany(s => Names(Shapes[s])).Distinct());
    }

    [Test]
    public void The_acceptance_reader_reads_exactly_the_listed_names()
    {
        var read = NamesReadBy(OrchestratorReader, "OrchestratorTurnOutcome ParseAcceptanceOutcome(string?")
            .Concat(NamesReadBy(OrchestratorReader, "AcceptanceDecision? ReadDecision(JsonElement")).Distinct().ToList();
        read.Should().BeEquivalentTo(Names(Shapes["acceptance-self"]).Union(Names(Shapes["acceptance-handover"])));
        read.Should().Contain(ReadByTheServer["orchestrator/decide-acceptance"].AskFor);
    }

    [Test]
    public void The_escalation_reader_reads_exactly_the_listed_names()
        => NamesReadBy(OrchestratorReader, "OrchestratorTurnOutcome ParseEscalationOutcome(string?").Distinct()
            .Should().BeEquivalentTo(Names(Shapes["escalation-disposition"]).Union(Names(Shapes["escalation-handover"])));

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
