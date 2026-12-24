using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>A refusal the client made itself, on the receipt of the refused result. Codes, hashes and counts only.</summary>
public sealed record RefusalReport
{
    /// <summary>One of <see cref="DesktopRefusals.ClientCodes"/>.</summary>
    [JsonPropertyName("code")] public required string Code { get; init; }

    /// <summary>What the refusal is about: the same thing refused again has the same hash.</summary>
    [JsonPropertyName("subject_sha256")] public required string SubjectSha256 { get; init; }

    /// <summary>The client's own measurement it rests on.</summary>
    [JsonPropertyName("measured_seq")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? MeasuredSeq { get; init; }
}

/// <summary>The refusal a <c>desktop-coding</c> step answers. Only for a run with refusal disputes (<see cref="BrainCellCapabilities.RefusalDispute"/>).</summary>
public sealed record StepRefusal
{
    /// <summary>Made by the cell. Opaque.</summary>
    [JsonPropertyName("refusal_id")] public required string RefusalId { get; init; }
    [JsonPropertyName("code")] public required string Code { get; init; }
    [JsonPropertyName("stage")] public required string Stage { get; init; }

    /// <summary>The cell's own count of the receipts so far.</summary>
    [JsonPropertyName("step_seq")] public required uint StepSeq { get; init; }
    [JsonPropertyName("subject_sha256")] public required string SubjectSha256 { get; init; }

    [JsonPropertyName("measured_seq")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? MeasuredSeq { get; init; }

    [JsonPropertyName("dispute_allowed")] public required bool DisputeAllowed { get; init; }

    /// <summary>On the <c>red_review</c> step a dispute led to: the client shows the reason stated in that dispute, from its own store.</summary>
    [JsonPropertyName("dispute_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisputeId { get; init; }
}

/// <summary>The agent disputes the refusal its step answers. The claim, the reason and the references stay on the computer.</summary>
public sealed record RefusalDispute
{
    [JsonPropertyName("refusal_id")] public required string RefusalId { get; init; }

    /// <summary>Made by the client.</summary>
    [JsonPropertyName("dispute_id")] public required string DisputeId { get; init; }

    /// <summary>One of <see cref="DesktopRefusals.ClaimCodes"/>.</summary>
    [JsonPropertyName("claim_code")] public required string ClaimCode { get; init; }
    [JsonPropertyName("evidence_sha256")] public required string EvidenceSha256 { get; init; }
    [JsonPropertyName("evidence_count")] public required int EvidenceCount { get; init; }

    /// <summary>The hash of the stated reason for a change to the tests.</summary>
    [JsonPropertyName("reason_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonSha256 { get; init; }
}

/// <summary>What the client itself measured about a disputed refusal.</summary>
public sealed record RefusalVerification
{
    [JsonPropertyName("refusal_id")] public required string RefusalId { get; init; }
    [JsonPropertyName("dispute_id")] public required string DisputeId { get; init; }

    /// <summary><c>lifted</c> | <c>upheld</c> | <c>inconclusive</c>.</summary>
    [JsonPropertyName("verdict")] public required string Verdict { get; init; }
    [JsonPropertyName("facts")] public required List<RefusalFact> Facts { get; init; }
    [JsonPropertyName("measured_seq")] public required uint MeasuredSeq { get; init; }
    [JsonPropertyName("evidence_sha256")] public required string EvidenceSha256 { get; init; }

    /// <summary>What the client works out. The cell uses only outcomes that are also in its own list.</summary>
    [JsonPropertyName("allowed_outcomes")] public required List<string> AllowedOutcomes { get; init; }

    /// <summary>The check's own test run, when it ran tests.</summary>
    [JsonPropertyName("measured")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RefusalMeasurement? Measured { get; init; }
}

public sealed record RefusalFact
{
    /// <summary>One of <see cref="DesktopRefusals.FactCodes"/>.</summary>
    [JsonPropertyName("code")] public required string Code { get; init; }

    /// <summary>Of a document fact: <c>requirement</c> | <c>design</c>.</summary>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }

    /// <summary>Of a command: <c>absent</c> | <c>denied</c> | <c>failing</c>. Only an absent one is a missing tool.</summary>
    [JsonPropertyName("tool_state")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolState { get; init; }

    /// <summary>Of a missing tool (engine 23): the hash of its bare program name, trimmed and in lower case. Made by the client; the name is not sent.</summary>
    [JsonPropertyName("tool_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolSha256 { get; init; }

    [JsonPropertyName("expected_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedSha256 { get; init; }

    [JsonPropertyName("observed_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ObservedSha256 { get; init; }

    [JsonPropertyName("count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Count { get; init; }
}

public sealed record RefusalMeasurement
{
    [JsonPropertyName("tests_total")] public required int TestsTotal { get; init; }
    [JsonPropertyName("tests_failed")] public required int TestsFailed { get; init; }

    /// <summary>Failed checklist items of <c>verify</c>, without lint.</summary>
    [JsonPropertyName("failed_checks")] public required List<string> FailedChecks { get; init; }

    [JsonPropertyName("red_tests_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RedTestsSha256 { get; init; }

    [JsonPropertyName("change_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeSha256 { get; init; }
}

/// <summary>
/// The measured failure behind a <c>needs_debug</c> question, and what a start of <c>desktop-debug</c> may carry.
/// Never made from a refusal.
/// </summary>
public sealed record MeasuredFailure
{
    [JsonPropertyName("measured_seq")] public required uint MeasuredSeq { get; init; }
    [JsonPropertyName("stage")] public required string Stage { get; init; }

    /// <summary>As the client reported it.</summary>
    [JsonPropertyName("tests_total")] public required int TestsTotal { get; init; }
    [JsonPropertyName("tests_failed")] public required int TestsFailed { get; init; }
    [JsonPropertyName("failed_checks")] public required List<string> FailedChecks { get; init; }
    [JsonPropertyName("red_tests_sha256")] public required string RedTestsSha256 { get; init; }

    [JsonPropertyName("change_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeSha256 { get; init; }
}
