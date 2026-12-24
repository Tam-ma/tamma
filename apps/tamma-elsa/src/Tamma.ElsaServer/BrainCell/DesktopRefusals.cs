using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The closed codes of a disputed refusal, the shape of what the client sends about one, and where the flow sends each
/// outcome (<c>refusalRoutes</c>). Which outcomes the measurements allow is code; the route is the flow's.
/// </summary>
public static partial class DesktopRefusals
{
    public const string RedTestsEdited = DesktopCodingPolicy.RedTestsEdited;
    public const string RedHashMissing = "red_hash_missing";
    public const string EvidenceMissing = "evidence_missing";
    public const string TestsNotRun = "tests_not_run";
    public const string TestsAlreadyPass = "tests_already_pass";
    public const string WrongFailReason = "wrong_fail_reason";
    public const string NoRunEvidence = "no_run_evidence";

    /// <summary>What must be measured before a refusal counts as wrong.</summary>
    public enum LiftedBy { Never, UnchangedFiles, FailingTests, PassingTests, AnyTestRun }

    private static readonly IReadOnlyDictionary<string, LiftedBy> s_codes = new Dictionary<string, LiftedBy>(StringComparer.Ordinal)
    {
        [RedTestsEdited] = LiftedBy.UnchangedFiles,
        [RedHashMissing] = LiftedBy.UnchangedFiles,
        ["existing_tests_edited"] = LiftedBy.UnchangedFiles,
        ["tracked_test_weakened"] = LiftedBy.UnchangedFiles,
        ["guarded_diff_too_large"] = LiftedBy.UnchangedFiles,
        [TestsAlreadyPass] = LiftedBy.FailingTests,
        ["new_tests_pass_on_base"] = LiftedBy.FailingTests,
        ["no_new_tests"] = LiftedBy.FailingTests,
        ["no_tests_to_keep"] = LiftedBy.FailingTests,
        ["old_test_broke"] = LiftedBy.PassingTests,
        ["old_test_missing"] = LiftedBy.PassingTests,
        ["tests_not_passing"] = LiftedBy.PassingTests,
        [TestsNotRun] = LiftedBy.AnyTestRun,
        [NoRunEvidence] = LiftedBy.AnyTestRun,
        ["no_evidence"] = LiftedBy.AnyTestRun,
        ["unnamed"] = LiftedBy.AnyTestRun,
        // That the tests fail does not say why.
        [WrongFailReason] = LiftedBy.Never,
        ["test_error"] = LiftedBy.Never,
        // Nothing to measure: the agent sends the evidence.
        [EvidenceMissing] = LiftedBy.Never,
    };

    private static readonly IReadOnlySet<string> s_notDisputable = new HashSet<string>(StringComparer.Ordinal)
    {
        "red_change_rejected", "cannot_run_commands", "turn_stopped", "receipt_unreadable",
    };

    public static readonly IReadOnlySet<string> ClientCodes = s_codes.Keys.Concat(s_notDisputable).ToHashSet(StringComparer.Ordinal);

    public static bool IsDisputable(string code) => s_codes.ContainsKey(code);

    public static LiftedBy LiftRule(string code) => s_codes.TryGetValue(code, out var rule) ? rule : LiftedBy.Never;

    public static readonly IReadOnlySet<string> ClaimCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "not_edited", "tests_fail", "tests_pass", "tests_wrong", "requirement_conflict", "design_infeasible", "tool_missing",
    };

    public const string Lifted = "lifted";
    public const string Upheld = "upheld";
    public const string Inconclusive = "inconclusive";

    public const string BlobEqual = "blob_equal";
    public const string BlobDiffers = "blob_differs";
    public const string TestFailed = "test_failed";
    public const string TestPassed = "test_passed";
    public const string TestAbsent = "test_absent";
    public const string DocMatch = "doc_hash_match";
    public const string DocMismatch = "doc_hash_mismatch";
    public const string CommandNotFound = "command_not_found";
    public const string CheckUnavailable = "check_unavailable";
    public const string CheckDenied = "check_denied";
    public const string CheckFailed = "check_failed";
    public const string RefUnresolved = "ref_unresolved";

    public static readonly IReadOnlySet<string> FactCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        BlobEqual, BlobDiffers, TestFailed, TestPassed, TestAbsent, DocMatch, DocMismatch, CommandNotFound, CheckUnavailable, CheckDenied, CheckFailed, RefUnresolved,
    };

    public const string StateAbsent = "absent";
    public const string StateDenied = "denied";
    public const string StateFailing = "failing";

    private static string? ToolStateOf(string fact) => fact switch
    {
        CommandNotFound or CheckUnavailable => StateAbsent,
        CheckDenied => StateDenied,
        CheckFailed => StateFailing,
        _ => null,
    };

    public const string KindRequirement = "requirement";
    public const string KindDesign = "design";

    public const string RefusalWrong = "refusal_wrong";
    public const string RefusalAgreed = "refusal_agreed";
    public const string RealBug = "real_bug";
    public const string TestsChange = "tests_change";
    public const string RequirementUnclear = "requirement_unclear";
    public const string DesignChange = "design_change";
    public const string ToolMissing = "tool_missing";
    public const string Unsettled = "unsettled";

    public const string Person = "person";
    public const string Continue = "continue";
    public const string SameStage = "same_stage";
    public const string ToDebug = "flow:" + DesktopCodingPolicy.DebugWorkflowId;
    public const string RequirementQuestion = "requirement-question";
    public const string ToolAvailability = "tool-availability";
    public const string ToRequirementQuestion = "flow:" + RequirementQuestion;
    public const string ToToolAvailability = "flow:" + ToolAvailability;
    public const string ToRedReview = "stage:" + DesktopCodingPolicy.RedReview;
    public const string ToDesign = "stage:" + DesktopCodingPolicy.Design;

    /// <summary>Each outcome, in the order it is offered, with the one target besides <see cref="Person"/> it can have; null when it has none.</summary>
    public static readonly IReadOnlyList<(string Outcome, string? Target)> Outcomes = new (string, string?)[]
    {
        (RefusalWrong, Continue),
        (RefusalAgreed, SameStage),
        (RealBug, ToDebug),
        (TestsChange, ToRedReview),
        (DesignChange, ToDesign),
        (RequirementUnclear, ToRequirementQuestion),
        (ToolMissing, ToToolAvailability),
        (Unsettled, null),
    };

    /// <summary>The flow a target starts below the run; null for any other target. Debugging is the parent's or the client's to start.</summary>
    public static string? FlowOf(string target) => target is ToRequirementQuestion or ToToolAvailability ? target["flow:".Length..] : null;

    /// <summary>The flows the routes can start.</summary>
    public static IEnumerable<string> FlowsIn(string? routesJson)
        => ReadRoutes(routesJson)?.Values.Select(FlowOf).OfType<string>().Distinct() ?? Enumerable.Empty<string>();

    // How a flow ended, as its declared outcome. Any other code is no answer.
    public const string Answered = "answered";
    public const string Available = "available";
    public const string Alternative = "alternative";
    public const string ProceedWithout = "proceed_without";
    public const string NotAvailable = "not_available";
    public const string StoppedByPerson = "stopped_by_person";
    /// <summary>The person chose to install the tool. The agent of the stage does it, under the run's action levels; the cell installs nothing.</summary>
    public const string InstallRequested = "install_requested";

    /// <summary>Why a tool counts as missing, from the measured facts.</summary>
    public const string MissingExit127 = "exit_127";
    public const string MissingCheck = "unavailable_check";

    private static bool IsOutcome(string? outcome) => Outcomes.Any(o => o.Outcome == outcome);

    /// <summary>What is wrong with a flow's <c>refusalRoutes</c>; empty when nothing is.</summary>
    public static IReadOnlyList<string> RouteProblems(string? json)
    {
        JsonObject? routes;
        try { routes = JsonNode.Parse(json ?? string.Empty) as JsonObject; }
        catch (JsonException) { routes = null; }
        if (routes is null) return new[] { "refusalRoutes is a text with one JSON object, outcome to target" };
        try { _ = routes.Count; }
        catch (ArgumentException) { return new[] { "refusalRoutes names an outcome twice" }; }
        if (routes.Count == 0) return new[] { "refusalRoutes is empty; leave it out to switch disputes off" };
        var problems = new List<string>();
        foreach (var (outcome, value) in routes)
        {
            var target = value is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
            if (!IsOutcome(outcome)) problems.Add($"refusalRoutes: '{outcome}' is not an outcome");
            else if (target is null || (target != Person && target != Outcomes.Single(o => o.Outcome == outcome).Target))
                problems.Add($"refusalRoutes.{outcome}: '{target}' is not a target it can have");
        }
        return problems;
    }

    /// <summary>The routes of a checked flow; null without any, which switches disputes off.</summary>
    public static IReadOnlyDictionary<string, string>? ReadRoutes(string? json)
        => string.IsNullOrWhiteSpace(json) || RouteProblems(json).Count > 0 ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(json);

    [GeneratedRegex("^rf-[0-9a-f]{16}$")] private static partial Regex RefusalIdPattern();
    [GeneratedRegex("^dp-[0-9a-f]{16}$")] private static partial Regex DisputeIdPattern();
    [GeneratedRegex("^[a-z][a-z_]{0,31}$")] private static partial Regex NamePattern();

    private static bool IsSha256(string? s) => s is { Length: 64 } && s.All(Uri.IsHexDigit);
    private static bool IsShaOrNone(string? s) => s is null || IsSha256(s);
    /// <summary>
    /// The hash of the missing tool a fact names: in one spelling, so that the same tool compares equal. The field is optional, so a
    /// malformed one, or one on another fact, counts as absent and does not refuse the receipt.
    /// </summary>
    public static string? ToolHashOf(RefusalFact f)
        => ToolStateOf(f.Code) == StateAbsent && f.ToolSha256 is { Length: 64 } s && s.All(char.IsAsciiHexDigitLower) ? s : null;
    private static bool IsCount(int n) => n is >= 0 and <= DesktopCodingPolicy.MaxCount;

    /// <summary>False when a receipt says something about a refusal in a shape or a code that is not agreed.</summary>
    public static bool IsValidWire(StepReceipt receipt)
    {
        if (receipt.Refusal is { } r && !(ClientCodes.Contains(r.Code ?? string.Empty) && IsSha256(r.SubjectSha256))) return false;
        if (receipt.Dispute is { } d
            && !(RefusalIdPattern().IsMatch(d.RefusalId ?? string.Empty) && DisputeIdPattern().IsMatch(d.DisputeId ?? string.Empty)
                 && ClaimCodes.Contains(d.ClaimCode ?? string.Empty) && IsSha256(d.EvidenceSha256) && d.EvidenceCount is >= 1 and <= 16 && IsShaOrNone(d.ReasonSha256)))
            return false;
        if (receipt.Verification is not { } v) return true;
        return RefusalIdPattern().IsMatch(v.RefusalId ?? string.Empty) && DisputeIdPattern().IsMatch(v.DisputeId ?? string.Empty)
               && v.Verdict is Lifted or Upheld or Inconclusive && IsSha256(v.EvidenceSha256)
               && v.Facts is { Count: <= 16 } && v.Facts.All(f => f is not null && FactCodes.Contains(f.Code ?? string.Empty)
                   && (f.Code is DocMatch or DocMismatch ? f.Kind is KindRequirement or KindDesign : f.Kind is null)
                   && (f.ToolState is null || f.ToolState == ToolStateOf(f.Code))
                   && IsShaOrNone(f.ExpectedSha256) && IsShaOrNone(f.ObservedSha256) && IsCount(f.Count ?? 0))
               && v.AllowedOutcomes is { Count: <= 8 } && v.AllowedOutcomes.All(IsOutcome)
               && (v.Measured is not { } m || (IsCount(m.TestsTotal) && IsCount(m.TestsFailed) && AreChecks(m.FailedChecks)
                   && IsShaOrNone(m.RedTestsSha256) && IsShaOrNone(m.ChangeSha256)));
    }

    private static bool AreChecks(List<string>? ids)
        => ids is { Count: <= DesktopCodingPolicy.MaxChecks } && ids.All(c => NamePattern().IsMatch(c ?? string.Empty) && c != "lint");

    /// <summary>True for a failure a debug run can start from: well formed, with something that failed.</summary>
    public static bool IsMeasuredFailure(MeasuredFailure? f)
        => f is not null && NamePattern().IsMatch(f.Stage ?? string.Empty) && IsCount(f.TestsTotal) && IsCount(f.TestsFailed) && AreChecks(f.FailedChecks)
           && IsSha256(f.RedTestsSha256) && IsShaOrNone(f.ChangeSha256) && (f.TestsFailed > 0 || f.FailedChecks.Count > 0);

    public static string HashOf(params string[] parts)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts)))).ToLowerInvariant();

    /// <summary>The refusal is contradicted by what was measured. The client's verdict alone is not enough.</summary>
    /// <param name="testsWritten">The new tests of the refused result, which must all fail for <see cref="TestsAlreadyPass"/>.</param>
    public static bool IsLifted(string code, RefusalVerification v, string? redTestsSha256, int? testsWritten)
    {
        if (v.Verdict != Lifted) return false;
        bool Has(string fact) => v.Facts.Any(f => f.Code == fact);
        return LiftRule(code) switch
        {
            LiftedBy.UnchangedFiles => Has(BlobEqual) && !Has(BlobDiffers)
                && v.Facts.Where(f => f.Code == BlobEqual).All(f => f.ExpectedSha256 is not null && string.Equals(f.ExpectedSha256, f.ObservedSha256, StringComparison.OrdinalIgnoreCase))
                && (v.Measured?.RedTestsSha256 is not { } red || string.Equals(red, redTestsSha256, StringComparison.OrdinalIgnoreCase)),
            LiftedBy.FailingTests => Has(TestFailed) && !Has(TestPassed) && !Has(TestAbsent)
                && (code != TestsAlreadyPass || (testsWritten is { } written && v.Facts.Where(f => f.Code == TestFailed).Sum(f => f.Count ?? 0) == written)),
            LiftedBy.PassingTests => Has(TestPassed) && !Has(TestFailed) && !Has(TestAbsent),
            LiftedBy.AnyTestRun => Has(TestPassed) || Has(TestFailed),
            _ => false,
        };
    }
}
