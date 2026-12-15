using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamma.Core.Documents.Types;

/// <summary>
/// One ranked risk area in a <see cref="TestPlan"/> (Story 41-1b). Risk-area
/// names are free non-empty strings (Design Decision D6 — the vocabulary is
/// deliberately NOT closed); <see cref="Rank"/> is 1-based and unique across the
/// plan.
/// </summary>
public sealed record TestPlanRiskArea
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("rank")] public int? Rank { get; init; }
    [JsonPropertyName("rationale")] public string Rationale { get; init; } = "";
}

/// <summary>
/// One strategy line in a <see cref="TestPlan"/> (Story 41-1b): what will be
/// tested and how, mapped to a declared risk area (<see cref="RiskAreaRef"/> by
/// name) with an explicit <see cref="CoverageTarget"/>.
/// </summary>
public sealed record TestPlanStrategyLine
{
    [JsonPropertyName("description")] public string Description { get; init; } = "";
    [JsonPropertyName("coverageTarget")] public string CoverageTarget { get; init; } = "";
    [JsonPropertyName("riskAreaRef")] public string RiskAreaRef { get; init; } = "";

    /// <summary>
    /// Story 41-13 (AC2) — the ids of the acceptance criteria this line tests. Optional: a
    /// line can cover a risk that no criterion names. Checked only by
    /// <see cref="TestPlanDocumentType.ValidateWithContext"/>, against the accepted
    /// <c>acceptance-criteria</c> document the binding consumed.
    /// </summary>
    [JsonPropertyName("acceptanceCriteriaRefs")] public IReadOnlyList<string> AcceptanceCriteriaRefs { get; init; } = [];
}

/// <summary>
/// A test plan / strategy (Story 41-1b; epic README's new-types table): a
/// <c>TestSpec</c> is executable cases bound to task IDs — this is the STRATEGY
/// above them (scope, risk-based coverage, environments, entry/exit criteria).
/// </summary>
public sealed record TestPlan
{
    [JsonPropertyName("scope")] public string Scope { get; init; } = "";
    [JsonPropertyName("riskAreas")] public IReadOnlyList<TestPlanRiskArea> RiskAreas { get; init; } = [];
    [JsonPropertyName("strategyLines")] public IReadOnlyList<TestPlanStrategyLine> StrategyLines { get; init; } = [];

    /// <summary>Environments the strategy runs against — carry-through, not validated (no rule names them).</summary>
    [JsonPropertyName("environments")] public IReadOnlyList<string> Environments { get; init; } = [];

    [JsonPropertyName("entryCriteria")] public IReadOnlyList<string> EntryCriteria { get; init; } = [];
    [JsonPropertyName("exitCriteria")] public IReadOnlyList<string> ExitCriteria { get; init; } = [];
}

/// <summary>
/// <see cref="IDocumentType"/> for the <c>test-plan</c> document (Story 41-1b
/// AC2): risk areas ranked in a total order, every strategy line mapped to a
/// declared risk area with a coverage target, and entry/exit criteria stated.
/// </summary>
public sealed class TestPlanDocumentType : IDocumentType
{
    /// <summary>Payload could not be deserialized into the typed shape.</summary>
    public const string MalformedPayload = "MALFORMED_PAYLOAD";

    /// <summary>The plan states no scope — a strategy must say what it covers.</summary>
    public const string ScopeMissing = "SCOPE_MISSING";

    /// <summary>No risk areas — a risk-based strategy needs ranked risks.</summary>
    public const string NoRiskAreas = "NO_RISK_AREAS";

    /// <summary>A risk area has no name — strategy lines map by name.</summary>
    public const string RiskAreaNameMissing = "RISK_AREA_NAME_MISSING";

    /// <summary>
    /// Two risk areas share a name — strategy lines map by name, so a duplicate
    /// makes every <c>riskAreaRef</c> to it ambiguous (adversarial review
    /// 2026-07-29; the <c>CRITERION_ID_DUPLICATED</c> naming pattern).
    /// </summary>
    public const string RiskAreaNameDuplicated = "RISK_AREA_NAME_DUPLICATED";

    /// <summary>The risk-area ranks are not a unique, gap-free 1-based total order.</summary>
    public const string RiskRankNotTotalOrder = "RISK_RANK_NOT_TOTAL_ORDER";

    /// <summary>No strategy lines — ranked risks with no strategy cover nothing.</summary>
    public const string NoStrategyLines = "NO_STRATEGY_LINES";

    /// <summary>A strategy line references no declared risk area.</summary>
    public const string StrategyLineUnmappedRiskArea = "STRATEGY_LINE_UNMAPPED_RISK_AREA";

    /// <summary>A strategy line names no coverage target.</summary>
    public const string StrategyLineMissingCoverageTarget = "STRATEGY_LINE_MISSING_COVERAGE_TARGET";

    /// <summary>Entry criteria missing — the plan must state when testing may start.</summary>
    public const string EntryCriteriaMissing = "ENTRY_CRITERIA_MISSING";

    /// <summary>Exit criteria missing — the plan must state when testing is done.</summary>
    public const string ExitCriteriaMissing = "EXIT_CRITERIA_MISSING";

    /// <summary>
    /// Story 41-13 (AC2, context rule) — a strategy line cites an acceptance-criterion id that the
    /// consumed <c>acceptance-criteria</c> document does not have.
    /// </summary>
    public const string StrategyLineUnknownCriterion = "STRATEGY_LINE_UNKNOWN_CRITERION";

    /// <summary>
    /// Story 41-13 (AC2, context rule) — a criterion of the consumed <c>acceptance-criteria</c>
    /// document is cited by no strategy line, so the plan does not say how it will be tested.
    /// </summary>
    public const string AcceptanceCriterionNotCovered = "ACCEPTANCE_CRITERION_NOT_COVERED";

    public string Key => DocumentTypeKey.TestPlan.ToWire();
    public int SchemaVersion => 1;
    public Type PayloadClrType => typeof(TestPlan);

    public DocumentValidationResult Validate(JsonElement payload) =>
        DocumentPayloadGuard.Run(payload, ValidateCore);

    private DocumentValidationResult ValidateCore(JsonElement payload)
    {
        TestPlan? doc;
        try
        {
            doc = payload.Deserialize<TestPlan>(DocumentJson.Options);
        }
        catch (JsonException)
        {
            return DocumentValidationResult.Invalid(new DocumentViolation(
                MalformedPayload, "The payload could not be parsed as a test-plan document."));
        }

        if (doc is null)
            return DocumentValidationResult.Invalid(new DocumentViolation(
                MalformedPayload, "The payload deserialized to null."));

        var violations = new List<DocumentViolation>();

        if (string.IsNullOrWhiteSpace(doc.Scope))
            violations.Add(new DocumentViolation(
                ScopeMissing, "The plan states no scope — a strategy must say what it covers (and what it does not)."));

        var riskAreas = doc.RiskAreas ?? [];
        if (riskAreas.Count == 0)
            violations.Add(new DocumentViolation(
                NoRiskAreas, "The plan declares no risk areas — a risk-based strategy needs ranked risks."));

        var declaredNames = new HashSet<string>(StringComparer.Ordinal);
        var reportedDupeNames = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var area in riskAreas)
        {
            index++;
            var name = area.Name?.Trim() ?? "";
            if (name.Length == 0)
                violations.Add(new DocumentViolation(
                    RiskAreaNameMissing, $"Risk area #{index} has no name — strategy lines map to risk areas by name."));
            else if (!declaredNames.Add(name) && reportedDupeNames.Add(name))
                violations.Add(new DocumentViolation(
                    RiskAreaNameDuplicated,
                    $"Risk area name '{name}' is declared more than once — strategy lines map by name, so a " +
                    "duplicate makes every riskAreaRef to it ambiguous."));
        }

        AddRankViolations(riskAreas, violations);

        var lines = doc.StrategyLines ?? [];
        if (lines.Count == 0)
            violations.Add(new DocumentViolation(
                NoStrategyLines, "The plan has no strategy lines — ranked risks with no strategy cover nothing."));

        index = 0;
        foreach (var line in lines)
        {
            index++;
            var label = string.IsNullOrWhiteSpace(line.Description) ? $"#{index}" : $"'{line.Description}'";

            var riskRef = line.RiskAreaRef?.Trim() ?? "";
            if (riskRef.Length == 0 || !declaredNames.Contains(riskRef))
                violations.Add(new DocumentViolation(
                    StrategyLineUnmappedRiskArea,
                    $"Strategy line {label} references risk area '{riskRef}', which is not declared in riskAreas — " +
                    "every line must map to a declared risk."));

            if (string.IsNullOrWhiteSpace(line.CoverageTarget))
                violations.Add(new DocumentViolation(
                    StrategyLineMissingCoverageTarget,
                    $"Strategy line {label} names no coverage target — every line must state the coverage it achieves."));
        }

        if ((doc.EntryCriteria ?? []).All(string.IsNullOrWhiteSpace))
            violations.Add(new DocumentViolation(
                EntryCriteriaMissing, "The plan states no entry criteria — it must say when testing may start."));

        if ((doc.ExitCriteria ?? []).All(string.IsNullOrWhiteSpace))
            violations.Add(new DocumentViolation(
                ExitCriteriaMissing, "The plan states no exit criteria — it must say when testing is done."));

        return violations.Count == 0
            ? DocumentValidationResult.Valid()
            : DocumentValidationResult.Invalid(violations.ToArray());
    }

    /// <summary>
    /// The risk ranking must be a unique, gap-free, 1-based total order. All rank
    /// defects (missing, tied, gapped) report the single
    /// <see cref="RiskRankNotTotalOrder"/> code — one rule, one code (D7).
    /// </summary>
    private static void AddRankViolations(IReadOnlyList<TestPlanRiskArea> riskAreas, List<DocumentViolation> violations)
    {
        if (riskAreas.Count == 0)
            return;

        var ranks = new List<int>();
        var broken = false;
        var index = 0;
        foreach (var area in riskAreas)
        {
            index++;
            var label = string.IsNullOrWhiteSpace(area.Name) ? $"#{index}" : $"'{area.Name}'";
            if (area.Rank is not { } rank)
            {
                broken = true;
                violations.Add(new DocumentViolation(
                    RiskRankNotTotalOrder, $"Risk area {label} has no rank — every risk area must be ranked."));
            }
            else
            {
                ranks.Add(rank);
            }
        }

        if (broken)
            return;

        var distinct = ranks.ToHashSet();
        var expected = Enumerable.Range(1, riskAreas.Count).ToHashSet();
        if (distinct.Count != ranks.Count || !expected.SetEquals(distinct))
            violations.Add(new DocumentViolation(
                RiskRankNotTotalOrder,
                $"The risk ranks [{string.Join(", ", ranks.OrderBy(r => r))}] are not the unique, gap-free " +
                $"1..{riskAreas.Count} sequence — risks must be ranked in a total order."));
    }

    /// <summary>
    /// Story 41-13 (AC2) — run the payload-only <see cref="Validate"/> and, when the accepted
    /// <c>acceptance-criteria</c> body is supplied as context (<c>{ "criteria": [ { "id" } ] }</c>),
    /// check the trace both ways: no line cites an unknown criterion
    /// (<see cref="StrategyLineUnknownCriterion"/>) and every criterion is cited by a line
    /// (<see cref="AcceptanceCriterionNotCovered"/>). An empty or unreadable context, or one with no
    /// criteria, means payload-only validation — never a throw (the UxSpec precedent).
    /// Implemented as a plain public method: it is a default interface member, not an override.
    /// </summary>
    public DocumentValidationResult ValidateWithContext(JsonElement payload, string validationContextJson) =>
        DocumentPayloadGuard.Run(payload, p => ValidateWithContextCore(p, validationContextJson));

    private DocumentValidationResult ValidateWithContextCore(JsonElement payload, string validationContextJson)
    {
        var baseResult = Validate(payload);

        if (string.IsNullOrWhiteSpace(validationContextJson))
            return baseResult;

        var criterionIds = ReadAcceptanceCriterionIds(validationContextJson);
        if (criterionIds is null || criterionIds.Count == 0)
            return baseResult;

        TestPlan? doc;
        try
        {
            doc = payload.Deserialize<TestPlan>(DocumentJson.Options);
        }
        catch (JsonException)
        {
            return baseResult; // malformed payload already reported by the base validate.
        }

        var extra = new List<DocumentViolation>();
        // Criterion ids match regardless of case: "ac-1" and "AC-1" name one criterion (review F4).
        var cited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var line in doc?.StrategyLines ?? [])
        {
            index++;
            var label = string.IsNullOrWhiteSpace(line.Description) ? $"#{index}" : $"'{line.Description}'";
            foreach (var raw in line.AcceptanceCriteriaRefs ?? [])
            {
                var id = raw?.Trim() ?? "";
                if (id.Length == 0)
                    continue;
                if (criterionIds.Contains(id))
                    cited.Add(id);
                else
                    extra.Add(new DocumentViolation(
                        StrategyLineUnknownCriterion,
                        $"Strategy line {label} cites acceptance criterion '{id}', which the accepted " +
                        "acceptance-criteria document does not have — cite only criteria that exist."));
            }
        }

        foreach (var id in criterionIds.Where(id => !cited.Contains(id)).OrderBy(id => id, StringComparer.Ordinal))
            extra.Add(new DocumentViolation(
                AcceptanceCriterionNotCovered,
                $"Acceptance criterion '{id}' is cited by no strategy line — add it to the " +
                "acceptanceCriteriaRefs of the line that tests it."));

        if (extra.Count == 0)
            return baseResult;

        var merged = new List<DocumentViolation>(baseResult.Violations);
        merged.AddRange(extra);
        return DocumentValidationResult.Invalid(merged.ToArray());
    }

    /// <summary>The criterion ids of a consumed <c>acceptance-criteria</c> body; <c>null</c> when it
    /// cannot be read, so the caller falls back to payload-only validation.</summary>
    private static HashSet<string>? ReadAcceptanceCriterionIds(string acceptanceCriteriaJson)
    {
        AcceptanceCriteria? criteria;
        try
        {
            criteria = JsonSerializer.Deserialize<AcceptanceCriteria>(acceptanceCriteriaJson, DocumentJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }

        return (criteria?.Criteria ?? [])
            .Where(c => c is not null)
            .Select(c => c.Id?.Trim() ?? "")
            .Where(id => id.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public string RenderContract() => Contract;

    public IReadOnlyList<DocumentExample> Examples => s_examples;

    // ── Contract + examples ──────────────────────────────────────────────────
    // Producing cell (41-1b D4): (tester, plan-test-strategy), bound by Story 41-13's
    // test-plan-authoring workflow. ContractBindingTests pins the cell's template to
    // these tokens, and plan-test-strategy.md (v3) carries this shape.
    private const string Contract =
        """
        Return ONLY a JSON object of this shape:
        {
          "scope": "what this strategy covers and what it excludes",
          "riskAreas": [
            { "name": "concurrency", "rank": 1, "rationale": "why this risk ranks here" }
          ],
          "strategyLines": [
            {
              "description": "what will be tested and how",
              "coverageTarget": "the coverage this line achieves",
              "riskAreaRef": "concurrency",
              "acceptanceCriteriaRefs": ["AC-1"]
            }
          ],
          "environments": ["local", "ci"],
          "entryCriteria": ["what must hold before testing starts"],
          "exitCriteria": ["what must hold for testing to be done"]
        }
        Rules: state the "scope"; rank every risk area in a unique, gap-free 1..N order;
        every strategy line must reference a declared risk area by name and state a
        "coverageTarget"; state at least one entry criterion and one exit criterion.
        When acceptance criteria are given, every criterion id must appear in the
        "acceptanceCriteriaRefs" of at least one line, and lines cite only ids that exist.
        """;

    private static readonly IReadOnlyList<DocumentExample> s_examples = new[]
    {
        new DocumentExample(
            "valid-two-risk-strategy",
            true,
            """
            {
              "scope": "The tenant rate-limiter: middleware, counters, headers. UI is out of scope.",
              "riskAreas": [
                { "name": "concurrency", "rank": 1, "rationale": "Counters are shared across requests." },
                { "name": "config", "rank": 2, "rationale": "Per-tenant limits are operator-supplied." }
              ],
              "strategyLines": [
                { "description": "Parallel-request integration tests over one tenant", "coverageTarget": "all limiter branches", "riskAreaRef": "concurrency", "acceptanceCriteriaRefs": ["AC-1"] },
                { "description": "Property tests over limit configs", "coverageTarget": "config parse + clamp paths", "riskAreaRef": "config" }
              ],
              "environments": ["ci"],
              "entryCriteria": ["limiter merged behind a flag"],
              "exitCriteria": ["all lines green two consecutive CI runs"]
            }
            """),
        new DocumentExample(
            "invalid-unmapped-line-and-no-exit",
            false,
            """
            {
              "scope": "The tenant rate-limiter.",
              "riskAreas": [
                { "name": "concurrency", "rank": 1, "rationale": "Shared counters." }
              ],
              "strategyLines": [
                { "description": "Test the settings screen", "coverageTarget": "smoke", "riskAreaRef": "ui" }
              ],
              "environments": [],
              "entryCriteria": ["limiter merged"],
              "exitCriteria": []
            }
            """,
            new[] { StrategyLineUnmappedRiskArea, ExitCriteriaMissing }),
    };
}
