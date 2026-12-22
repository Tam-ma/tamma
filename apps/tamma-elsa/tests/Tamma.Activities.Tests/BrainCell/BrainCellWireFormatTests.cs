using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Wave 15A — byte-for-byte wire compatibility with tamma-brain.
///
/// <para><c>Fixtures/rust/*.json</c> are the exact <c>serde_json::to_string</c> output of the
/// <c>tamma-brain-protocol</c> types (generator: <c>Fixtures/rust/GENERATOR.rs.txt</c>);
/// <c>Fixtures/schemas/*.json</c> are the gateway's published JSON Schemas
/// (<c>schemas/v1/internal_cell_*.json</c>). Every fixture must deserialize into the C# DTOs and
/// re-serialize to the IDENTICAL bytes, and every request/response must validate against its
/// schema.</para>
/// </summary>
[TestFixture]
public class BrainCellWireFormatTests
{
    private static readonly string FixtureDir = Path.Combine(
        TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures");

    private static string Rust(string name) => File.ReadAllText(Path.Combine(FixtureDir, "rust", name + ".json"));

    private static JsonElement Schema(string name)
        => JsonDocument.Parse(File.ReadAllText(Path.Combine(FixtureDir, "schemas", name + ".json"))).RootElement;

    private static void RoundTrips<T>(string fixture)
    {
        var json = Rust(fixture);
        var dto = BrainCellWire.Deserialize<T>(json);
        BrainCellWire.Serialize(dto).Should().Be(json, $"'{fixture}' must re-serialize to the exact Rust bytes");
    }

    [TestCase("start_request")]
    [TestCase("start_request_minimal_issue")]
    public void StartRequest_RoundTripsByteForByte(string f) => RoundTrips<InternalCellStartRequest>(f);

    [TestCase("next_step_request")]
    [TestCase("next_step_request_fan_in")]
    public void NextStepRequest_RoundTripsByteForByte(string f) => RoundTrips<InternalCellNextStepRequest>(f);

    [Test]
    public void EvaluateRequest_RoundTripsByteForByte() => RoundTrips<InternalCellEvaluateRequest>("evaluate_request");

    [Test]
    public void OrcRequest_RoundTripsByteForByte() => RoundTrips<InternalCellOrcRequest>("orc_request");

    [TestCase("directive_execute")]
    [TestCase("directive_execute_no_max_turns")]
    [TestCase("directive_complete")]
    [TestCase("directive_escalate")]
    [TestCase("directive_halt")]
    [TestCase("directive_spawn")]
    public void DirectiveResponse_RoundTripsByteForByte(string f) => RoundTrips<InternalCellDirectiveResponse>(f);

    [TestCase("evaluate_response")]
    public void EvaluateResponse_RoundTripsByteForByte(string f) => RoundTrips<EvaluateResponse>(f);

    [TestCase("orc_response")]
    [TestCase("orc_response_none")]
    public void OrcResponse_RoundTripsByteForByte(string f) => RoundTrips<OrcDecideResponse>(f);

    // ── schema conformance ──────────────────────────────────────────────

    [TestCase("start_request", "internal_cell_start_request")]
    [TestCase("start_request_minimal_issue", "internal_cell_start_request")]
    [TestCase("next_step_request", "internal_cell_next_step_request")]
    [TestCase("next_step_request_fan_in", "internal_cell_next_step_request")]
    [TestCase("evaluate_request", "internal_cell_evaluate_request")]
    [TestCase("orc_request", "internal_cell_orc_request")]
    [TestCase("directive_execute", "internal_cell_directive_response")]
    [TestCase("directive_execute_no_max_turns", "internal_cell_directive_response")]
    [TestCase("directive_complete", "internal_cell_directive_response")]
    [TestCase("directive_escalate", "internal_cell_directive_response")]
    [TestCase("directive_halt", "internal_cell_directive_response")]
    [TestCase("directive_spawn", "internal_cell_directive_response")]
    public void Fixtures_ValidateAgainstTheGatewaySchemas(string fixture, string schema)
        => MiniJsonSchema.Errors(Schema(schema), JsonDocument.Parse(Rust(fixture)).RootElement)
            .Should().BeEmpty();

    [Test]
    public void EveryDecisionTheCellCanEmit_ValidatesAgainstTheSchema()
    {
        var schema = Schema("internal_cell_directive_response");
        foreach (var decision in SampleDecisions())
        {
            var json = BrainCellWire.Serialize(Envelope(decision));
            MiniJsonSchema.Errors(schema, JsonDocument.Parse(json).RootElement)
                .Should().BeEmpty($"the '{decision.Kind}' decision must match the gateway schema: {json}");
        }
    }

    [Test]
    public void TheValidator_RejectsWhatTheGatewayWouldReject()
    {
        var schema = Schema("internal_cell_directive_response");
        Invalid(schema, "{\"elsa_instance_id\":\"i\",\"bookmark_token\":\"b\",\"workflow_version\":\"w\",\"pack_version\":\"p\",\"decision\":{\"kind\":\"execute\"}}")
            .Should().NotBeEmpty("execute needs a body");
        Invalid(schema, "{\"bookmark_token\":\"b\",\"workflow_version\":\"w\",\"pack_version\":\"p\",\"decision\":{\"kind\":\"complete\"}}")
            .Should().NotBeEmpty("elsa_instance_id is required");
        Invalid(schema, "{\"elsa_instance_id\":\"i\",\"bookmark_token\":\"b\",\"workflow_version\":\"w\",\"pack_version\":\"p\",\"decision\":{\"kind\":\"Execute\",\"body\":{}}}")
            .Should().NotBeEmpty("kind is snake_case");
    }

    // ── snapshot: the exact shapes ──────────────────────────────────────

    [Test]
    public void Decisions_UseTheAdjacentKindBodyTagging()
    {
        BrainCellWire.Serialize<InternalCellDecision>(new InternalCellDecision.Complete())
            .Should().Be("{\"kind\":\"complete\"}");

        BrainCellWire.Serialize<InternalCellDecision>(new InternalCellDecision.Execute(new InternalStep
        {
            StageId = "plan", Role = BrainRole.Planner, RecommendedTier = ModelTier.Frontier, Brief = "b",
        })).Should().Be(
            "{\"kind\":\"execute\",\"body\":{\"stage_id\":\"plan\",\"role\":\"planner\",\"recommended_tier\":\"frontier\"," +
            "\"brief\":\"b\",\"acceptance_checks\":[],\"exact_calls\":[],\"max_retries\":0}}");

        BrainCellWire.Serialize<InternalCellDecision>(new InternalCellDecision.SpawnSubWorkflows(new SpawnSubWorkflowsBody
        {
            StageId = "implement", AwaitAll = true, Children = new(),
        })).Should().Be("{\"kind\":\"spawn_sub_workflows\",\"body\":{\"stage_id\":\"implement\",\"await_all\":true,\"children\":[]}}");

        BrainCellWire.Serialize(new ChildStateDto { ChildRunId = "c1", State = ChildRunState.WaitingForPerson })
            .Should().Be("{\"child_run_id\":\"c1\",\"state\":\"waiting_for_person\"}");
        BrainCellWire.Serialize(new ChildRunSummary { ChildRunId = "c1", Outcome = ChildOutcome.Completed, CompletionProof = "p", SummaryId = "s1" })
            .Should().Be("{\"child_run_id\":\"c1\",\"outcome\":\"completed\",\"completion_proof\":\"p\",\"summary_id\":\"s1\"}");
        BrainCellWire.Serialize(new CatalogForEach { FromStage = "list" })
            .Should().Be("{\"from_stage\":\"list\",\"max\":32,\"mode\":\"sequential\",\"on_error\":\"stop\"}");
        BrainCellWire.Serialize(new StepReceiptItem { Id = "target-0", Status = "unknown", ReasonCode = "interrupted" })
            .Should().Be("{\"id\":\"target-0\",\"status\":\"unknown\",\"reason_code\":\"interrupted\"}");
        BrainCellWire.Serialize(new StepReceiptItem { Id = "target-1", Status = "succeeded" })
            .Should().Be("{\"id\":\"target-1\",\"status\":\"succeeded\"}");
        BrainCellWire.Serialize(new InternalStepHash { Match = "plan", Sha256 = "s" }).Should().Be("{\"match\":\"plan\",\"sha256\":\"s\"}");
        BrainCellWire.Serialize(new InternalStepHash { Lock = "plan" }).Should().Be("{\"lock\":\"plan\"}");
        BrainCellWire.Serialize(new HashBinding { Name = "plan", Sha256 = "s" }).Should().Be("{\"name\":\"plan\",\"sha256\":\"s\"}");
        BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, Hashes = new() { ["plan"] = "s" },
            Report = new() { ["met"] = System.Text.Json.JsonSerializer.SerializeToElement(2) },
        }).Should().Be("{\"status\":\"succeeded\",\"documents\":[],\"report\":{\"met\":2},\"hashes\":{\"plan\":\"s\"}}");
        BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded }).Should().Be("{\"status\":\"succeeded\",\"documents\":[]}");

        BrainCellWire.Serialize<InternalCellDecision>(new InternalCellDecision.Halt(new HaltReason
        {
            Code = HaltCode.StepBudgetExhausted, Message = "m",
        })).Should().Be("{\"kind\":\"halt\",\"body\":{\"code\":\"step_budget_exhausted\",\"message\":\"m\"}}");

        BrainCellWire.Serialize<InternalCellDecision>(new InternalCellDecision.NotDelivered())
            .Should().Be("{\"kind\":\"not_delivered\"}");

        BrainCellWire.Serialize<InternalCellDecision>(new InternalCellDecision.Halt(new HaltReason
        {
            Code = HaltCode.WaitExpired, Message = "m",
        })).Should().Be("{\"kind\":\"halt\",\"body\":{\"code\":\"wait_expired\",\"message\":\"m\"}}");

        BrainCellWire.Serialize<InternalCellDecision>(new InternalCellDecision.AwaitHuman(new InternalAwaitHuman
        {
            WaitId = "w1", StageId = "merge", Kind = HumanWaitKind.ActionApproval,
            ReasonCode = "action_approval_required",
            Question = "Approve?",
            Options = new()
            {
                new WaitOption { Id = "approve", Label = "Approve" },
                new WaitOption { Id = "deny", Label = "Deny" },
            },
            ActionKey = "merge", ExpiresAtMs = 999,
        })).Should().Be("{\"kind\":\"await_human\",\"body\":{\"wait_id\":\"w1\",\"stage_id\":\"merge\",\"kind\":\"action_approval\",\"reason_code\":\"action_approval_required\",\"question\":\"Approve?\",\"options\":[{\"id\":\"approve\",\"label\":\"Approve\"},{\"id\":\"deny\",\"label\":\"Deny\"}],\"action_key\":\"merge\",\"expires_at_ms\":999}}");
    }

    [Test]
    public void RespondAndEventsRequests_ValidateAgainstGatewaySchemas()
    {
        var respondJson = BrainCellWire.Serialize(new InternalCellRespondRequest
        {
            RunId = "run-1",
            Caller = new InternalCaller { TenantId = "t1", SeatId = "s1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop },
            ElsaInstanceId = "inst-1",
            BookmarkToken = "bm-1",
            WaitId = "wait-merge-1",
            Choice = "approve",
            Answer = "looks good",
            AnsweredBy = AnsweredBy.Auto,
        });
        MiniJsonSchema.Errors(Schema("internal_cell_respond_request"), JsonDocument.Parse(respondJson).RootElement)
            .Should().BeEmpty();

        var resumeJson = BrainCellWire.Serialize(new InternalCellRespondRequest
        {
            RunId = "run-1",
            Caller = new InternalCaller { TenantId = "t1", SeatId = "s1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop },
            ElsaInstanceId = "inst-1",
            BookmarkToken = "bm-1",
            ResumeState = ResumeState.Suspended,
        });
        MiniJsonSchema.Errors(Schema("internal_cell_respond_request"), JsonDocument.Parse(resumeJson).RootElement)
            .Should().BeEmpty();

        var eventsJson = BrainCellWire.Serialize(new InternalCellEventsRequest
        {
            RunId = "run-1",
            Caller = new InternalCaller { TenantId = "t1", SeatId = "s1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop },
            ElsaInstanceId = "inst-1",
            AfterSeq = 2,
        });
        MiniJsonSchema.Errors(Schema("internal_cell_events_request"), JsonDocument.Parse(eventsJson).RootElement)
            .Should().BeEmpty();
    }

    [Test]
    public void ExactCalls_AreInternallyTaggedByType_AndRejectUnknownFields()
    {
        BrainCellWire.Serialize<ExactCall>(new ExactCall.GitAction("commit"))
            .Should().Be("{\"type\":\"git_action\",\"action_key\":\"commit\"}");

        var act = () => BrainCellWire.Deserialize<ExactCall>("{\"type\":\"git_action\",\"action_key\":\"c\",\"extra\":1}");
        act.Should().Throw<JsonException>("tamma-brain declares deny_unknown_fields on ExactCall");
    }

    [Test]
    public void ProviderTurn_MaxTurnsIsOptionalOnWire_AndDefaultPoliciesOmitIt()
    {
        // Omitted max_turns serializes without the field and deserializes as null.
        var noLimit = new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, new[] { "read", "grep", "glob" });
        var jsonNoLimit = BrainCellWire.Serialize<ExactCall>(noLimit);
        jsonNoLimit.Should().NotContain("max_turns");
        var backNoLimit = BrainCellWire.Deserialize<ExactCall>(jsonNoLimit).Should().BeOfType<ExactCall.ProviderTurn>().Subject;
        backNoLimit.MaxTurns.Should().BeNull();
        ExactCall.SameAs(noLimit, backNoLimit).Should().BeTrue();

        // Explicit max_turns still round-trips for future history-/setting-based caps.
        var withLimit = new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, new[] { "read" }, 12);
        var jsonWithLimit = BrainCellWire.Serialize<ExactCall>(withLimit);
        jsonWithLimit.Should().Contain("\"max_turns\":12");
        var backWithLimit = BrainCellWire.Deserialize<ExactCall>(jsonWithLimit).Should().BeOfType<ExactCall.ProviderTurn>().Subject;
        backWithLimit.MaxTurns.Should().Be(12);
        ExactCall.SameAs(withLimit, backWithLimit).Should().BeTrue();

        // Coding and Cycle policies do not attach fixed default max_turns.
        var codingState = DesktopCodingPolicy.Initial("{\"title\":\"Fix bug\"}", isChild: false);
        foreach (var stage in new[] { DesktopCodingPolicy.Design, DesktopCodingPolicy.Red, DesktopCodingPolicy.Green, DesktopCodingPolicy.Refactor, DesktopCodingPolicy.Verify, DesktopCodingPolicy.SelfReview })
        {
            var step = DesktopCodingPolicy.StepFor(codingState with { Stage = stage });
            foreach (var pt in step.ExactCalls.OfType<ExactCall.ProviderTurn>())
                pt.MaxTurns.Should().BeNull($"coding stage {stage} should not set a fixed turn limit");
        }
        var cycleState = DesktopCyclePolicy.Initial("{\"title\":\"Fix bug\"}", isChild: false);
        foreach (var stage in new[] { DesktopCyclePolicy.Plan, DesktopCyclePolicy.Implement, DesktopCyclePolicy.Repair, DesktopCyclePolicy.Sync, DesktopCyclePolicy.Review, DesktopCyclePolicy.Accept })
        {
            var step = DesktopCyclePolicy.StepFor(cycleState with { Stage = stage });
            foreach (var pt in step.ExactCalls.OfType<ExactCall.ProviderTurn>())
                pt.MaxTurns.Should().BeNull($"cycle stage {stage} should not set a fixed turn limit");
        }

        // Debug, Triage, Requirements and the review-settle steps do not either.
        var debugState = DesktopDebugPolicy.Initial();
        foreach (var stage in new[] { DesktopDebugPolicy.Intake, DesktopDebugPolicy.Gather, DesktopDebugPolicy.Instrument, DesktopDebugPolicy.Reproduce, DesktopDebugPolicy.Hypothesize, DesktopDebugPolicy.Experiment, DesktopDebugPolicy.RootCauseStage, DesktopDebugPolicy.RootCauseReview, DesktopDebugPolicy.Fix, DesktopDebugPolicy.Verify, DesktopDebugPolicy.Review })
            NoProviderTurnSetsMaxTurns(DesktopDebugPolicy.StepFor(debugState with { Stage = stage }), $"debug stage {stage}");

        var triageState = DesktopTriagePolicy.Initial("{\"title\":\"Fix bug\"}");
        foreach (var stage in new[] { DesktopTriagePolicy.Mark, DesktopTriagePolicy.Context, DesktopTriagePolicy.Score, DesktopTriagePolicy.Ask, DesktopTriagePolicy.Fold, DesktopTriagePolicy.Criteria, DesktopTriagePolicy.Draft, "decision.review.developer", DesktopTriagePolicy.Decompose, DesktopTriagePolicy.CreateChildren, DesktopTriagePolicy.WriteLabels, DesktopTriagePolicy.Unmark })
            NoProviderTurnSetsMaxTurns(DesktopTriagePolicy.StepFor(triageState with { Stage = stage }), $"triage stage {stage}");

        var requirementsState = DesktopRequirementsPolicy.Initial();
        foreach (var stage in new[] { DesktopRequirementsPolicy.Assess, DesktopRequirementsPolicy.Ask, DesktopRequirementsPolicy.Incorporate, DesktopRequirementsPolicy.Write })
            NoProviderTurnSetsMaxTurns(DesktopRequirementsPolicy.StepFor(requirementsState with { Stage = stage }), $"requirements stage {stage}");

        var issues = new[] { new SettleIssue("i1", "major", "correctness") };
        var team = DesktopReviewSettle.Begin(1, "review", DesktopReviewSettle.Team, issues, reviewers: 2, extraRoundsUsed: 0, documentSha256: null);
        NoProviderTurnSetsMaxTurns(DesktopReviewSettle.StepFor("Coding", DesktopReviewSettle.TeamStage, team, "code review", 2), "settle team step");
        var orchestrator = DesktopReviewSettle.Begin(1, "review", DesktopReviewSettle.Orchestrator, issues, reviewers: 2, extraRoundsUsed: 0, documentSha256: null);
        NoProviderTurnSetsMaxTurns(DesktopReviewSettle.StepFor("Coding", DesktopReviewSettle.OrchestratorStage, orchestrator, "code review", 2), "settle orchestrator step");
    }

    private static void NoProviderTurnSetsMaxTurns(InternalStep step, string what)
    {
        var turns = step.ExactCalls.OfType<ExactCall.ProviderTurn>().ToList();
        foreach (var pt in turns)
            pt.MaxTurns.Should().BeNull($"{what} should not set a fixed turn limit");
        BrainCellWire.Serialize(step).Should().NotContain("max_turns", $"{what} must omit max_turns on the wire");
    }

    [Test]
    public void Requests_MissingARequiredField_DoNotDeserialize()
    {
        var act = () => BrainCellWire.Deserialize<InternalCellStartRequest>(
            "{\"run_id\":\"r\",\"workflow_id\":\"w\",\"issue\":{\"title\":\"t\"}}");
        act.Should().Throw<JsonException>("caller is required");
    }

    [Test]
    public void Requests_IgnoreUnknownFields_LikeSerde()
        => BrainCellWire.Deserialize<InternalChildResult>("{\"elsa_instance_id\":\"c\",\"outcome\":\"halted\",\"future\":true}")
            .Outcome.Should().Be(ChildOutcome.Halted);

    [Test]
    public void ProviderOffer_HealthyDefaultsToTrue()
        => BrainCellWire.Deserialize<ProviderOffer>("{\"provider\":\"p\",\"models\":[]}").Healthy.Should().BeTrue();

    // ── helpers ─────────────────────────────────────────────────────────

    private static List<string> Invalid(JsonElement schema, string json)
        => MiniJsonSchema.Errors(schema, JsonDocument.Parse(json).RootElement);

    private static InternalCellDirectiveResponse Envelope(InternalCellDecision d) => new()
    {
        ElsaInstanceId = "inst", BookmarkToken = "bm", WorkflowVersion = "desktop-issue-cycle@3", PackVersion = "tamma-elsa@1.0.0",
        Decision = d,
    };

    private static IEnumerable<InternalCellDecision> SampleDecisions()
    {
        var state = DesktopCyclePolicy.Initial("{\"title\":\"Add a widget\",\"labels\":[\"fanout\"]}", isChild: false);
        foreach (var stage in new[] { DesktopCyclePolicy.Plan, DesktopCyclePolicy.Verify, DesktopCyclePolicy.Repair, DesktopCyclePolicy.Sync, DesktopCyclePolicy.Review, DesktopCyclePolicy.Push, DesktopCyclePolicy.OpenPr, DesktopCyclePolicy.Merge })
            yield return new InternalCellDecision.Execute(DesktopCyclePolicy.StepFor(state with { Stage = stage }));
        yield return new InternalCellDecision.Execute(DesktopCyclePolicy.StepFor(state with { Stage = DesktopCyclePolicy.Implement, FannedOut = true }));
        yield return new InternalCellDecision.AwaitHuman(new InternalAwaitHuman
        {
            WaitId = "wait-merge-1", StageId = "merge", Kind = HumanWaitKind.ActionApproval,
            ReasonCode = "action_approval_required",
            Question = "Approve merge?",
            Options = new()
            {
                new WaitOption { Id = "approve", Label = "Approve merge" },
                new WaitOption { Id = "deny", Label = "Deny merge" },
            },
            ActionKey = "merge", ExpiresAtMs = 1_700_000_000_000,
        });
        yield return new InternalCellDecision.Complete();
        yield return new InternalCellDecision.NotDelivered();
        yield return new InternalCellDecision.Escalate(new EscalationDirective { StageId = "review", ReasonCode = "retries_exhausted", Message = "m" });
        yield return new InternalCellDecision.Halt(new HaltReason { Code = HaltCode.RunExpired, Message = "m" });
        yield return new InternalCellDecision.Halt(new HaltReason { Code = HaltCode.WaitExpired, Message = "m" });
        yield return new InternalCellDecision.SpawnSubWorkflows(new SpawnSubWorkflowsBody
        {
            StageId = "implement",
            AwaitAll = true,
            Children = new()
            {
                new InternalChildSpawn
                {
                    ElsaInstanceId = "c1", BookmarkToken = "cb1", WorkflowId = "desktop-subtask", Role = BrainRole.Implementer,
                    Step = DesktopCyclePolicy.StepFor(DesktopCyclePolicy.Initial("{\"title\":\"part\"}", isChild: true)),
                },
            },
        });
    }
}

/// <summary>
/// A small draft-07 validator covering exactly the keywords schemars emits for the tamma-brain
/// schemas: <c>$ref</c> (to <c>#/definitions</c>), <c>oneOf</c>, <c>anyOf</c>, <c>allOf</c>,
/// <c>type</c> (single or list), <c>enum</c>, <c>required</c>, <c>properties</c>,
/// <c>additionalProperties: false</c>, <c>items</c>, <c>minimum</c>. Kept here so the check needs
/// no new package.
/// </summary>
internal static class MiniJsonSchema
{
    public static List<string> Errors(JsonElement root, JsonElement instance)
    {
        var errors = new List<string>();
        Validate(root, root, instance, "$", errors);
        return errors;
    }

    private static void Validate(JsonElement root, JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        if (schema.ValueKind == JsonValueKind.True) return;

        if (schema.TryGetProperty("$ref", out var r))
        {
            Validate(root, Resolve(root, r.GetString()!), value, path, errors);
            return;
        }

        if (schema.TryGetProperty("allOf", out var allOf))
            foreach (var s in allOf.EnumerateArray()) Validate(root, s, value, path, errors);

        if (schema.TryGetProperty("anyOf", out var anyOf)
            && !anyOf.EnumerateArray().Any(s => Passes(root, s, value, path)))
            errors.Add($"{path}: matches no anyOf branch");

        if (schema.TryGetProperty("oneOf", out var oneOf))
        {
            var matches = oneOf.EnumerateArray().Count(s => Passes(root, s, value, path));
            if (matches != 1) errors.Add($"{path}: matches {matches} oneOf branches (want exactly 1)");
        }

        if (schema.TryGetProperty("type", out var type) && !TypeMatches(type, value))
        {
            errors.Add($"{path}: expected type {type.GetRawText()}, got {value.ValueKind}");
            return;
        }

        if (schema.TryGetProperty("enum", out var en)
            && !en.EnumerateArray().Any(e => e.GetRawText() == value.GetRawText()))
            errors.Add($"{path}: {value.GetRawText()} not in enum");

        if (schema.TryGetProperty("minimum", out var min) && value.ValueKind == JsonValueKind.Number
            && value.GetDouble() < min.GetDouble())
            errors.Add($"{path}: below minimum");

        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var req))
                foreach (var name in req.EnumerateArray().Select(n => n.GetString()!))
                    if (!value.TryGetProperty(name, out _)) errors.Add($"{path}: missing required '{name}'");

            var hasProps = schema.TryGetProperty("properties", out var props);
            var closed = schema.TryGetProperty("additionalProperties", out var ap) && ap.ValueKind == JsonValueKind.False;
            foreach (var p in value.EnumerateObject())
            {
                if (hasProps && props.TryGetProperty(p.Name, out var ps))
                    Validate(root, ps, p.Value, $"{path}.{p.Name}", errors);
                else if (closed)
                    errors.Add($"{path}: unexpected property '{p.Name}'");
            }
        }

        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            var i = 0;
            foreach (var item in value.EnumerateArray()) Validate(root, items, item, $"{path}[{i++}]", errors);
        }
    }

    private static bool Passes(JsonElement root, JsonElement schema, JsonElement value, string path)
    {
        var e = new List<string>();
        Validate(root, schema, value, path, e);
        return e.Count == 0;
    }

    private static JsonElement Resolve(JsonElement root, string reference)
    {
        const string prefix = "#/definitions/";
        if (!reference.StartsWith(prefix, StringComparison.Ordinal))
            throw new NotSupportedException(reference);
        return root.GetProperty("definitions").GetProperty(reference[prefix.Length..]);
    }

    private static bool TypeMatches(JsonElement type, JsonElement value)
        => type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Any(t => One(t.GetString()!, value))
            : One(type.GetString()!, value);

    private static bool One(string type, JsonElement v) => type switch
    {
        "object" => v.ValueKind == JsonValueKind.Object,
        "array" => v.ValueKind == JsonValueKind.Array,
        "string" => v.ValueKind == JsonValueKind.String,
        "boolean" => v.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => v.ValueKind == JsonValueKind.Null,
        "number" => v.ValueKind == JsonValueKind.Number,
        "integer" => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _),
        _ => false,
    };
}
