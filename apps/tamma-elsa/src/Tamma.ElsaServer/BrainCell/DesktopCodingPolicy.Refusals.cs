using System.Globalization;
using System.Text.Json;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>A refusal that stands, with what is needed to judge it again. Codes, hashes and counts; no text of the agent.</summary>
public sealed record CodingRefusal
{
    public required string Id { get; init; }
    public required string Code { get; init; }

    /// <summary>The stage whose result was refused, and the one the work went back to.</summary>
    public required string Stage { get; init; }
    public required string BackTo { get; init; }
    public required int Step { get; init; }
    public required string Subject { get; init; }
    public uint? MeasuredSeq { get; init; }
    public required bool DisputeAllowed { get; init; }

    /// <summary>The refused result, without its notes and evidence texts.</summary>
    public required string ReceiptJson { get; init; }
    public RefusalDispute? Dispute { get; init; }

    /// <summary>The hash of the whole change when the refusal was disputed.</summary>
    public string? ChangeSha256 { get; init; }

    /// <summary>What the last check itself measured about the whole suite; null when it did not, or not on this code.</summary>
    public bool? CheckPassed { get; init; }

    /// <summary>What the last check allows, when the run asks.</summary>
    public IReadOnlyList<string>? Allowed { get; init; }

    /// <summary>Why the tool counts as missing: a code of the last check.</summary>
    public string? MissingCode { get; init; }

    /// <summary>The hash of the missing tool, when the last check named exactly one.</summary>
    public string? ToolSha256 { get; init; }

    /// <summary>The flow the refusal started, and the outcome it was started for.</summary>
    public string? Flow { get; init; }
    public string? Outcome { get; init; }

    /// <summary>The flow could not settle it, so only the person answers.</summary>
    public bool PersonOnly { get; init; }
}

/// <summary>One thing that was refused and disputed.</summary>
/// <param name="Key">Stage, code and subject.</param>
/// <param name="MeasuredSeq">The last measurement a dispute of it was judged on.</param>
/// <param name="Closed">The person was asked about it, so it cannot be disputed again.</param>
/// <param name="Refunded">Its attempt was given back.</param>
/// <param name="Flows">The flows it started: each at most once.</param>
public sealed record DisputedSubject(
    string Key, IReadOnlyList<string> Evidence, uint MeasuredSeq = 0, bool Closed = false, bool Refunded = false, IReadOnlyList<string>? Flows = null);

/// <summary>A tool that was said to be usable, by the hash of its name, and the child run that said so.</summary>
public sealed record VouchedTool(string ToolSha256, string ChildInstanceId);

/// <summary>A test run of the client after the red tests.</summary>
public sealed record CodingMeasurement(
    uint Seq, string Stage, int TestsTotal, int TestsFailed, IReadOnlyList<string> FailedChecks, string? RedTestsSha256, string? ChangeSha256)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool Failed => TestsFailed > 0 || FailedChecks.Count > 0;
}

/// <summary>Something that happened to a refusal: ids, closed codes, counts and hashes only.</summary>
public sealed record RefusalEvent(string Kind, string Stage, string? Outcome, string? Reason, IReadOnlyDictionary<string, object?> Data)
{
    public const string Disputed = "disputed";
    public const string DisputeRefused = "dispute_refused";
    public const string Verified = "verified";
    public const string Fault = "fault";
    public const string Settled = "settled";
    public const string Routed = "routed";
    public const string FlowSkipped = "flow_skipped";
    /// <summary>A warning: the client sent a <c>tool_sha256</c> that does not count. Never with the value.</summary>
    public const string ToolHashInvalid = "tool_sha256_invalid";
}

/// <summary>Disputed refusals of <c>desktop-coding</c> (#875). See the class summary of the policy for the order of things.</summary>
public static partial class DesktopCodingPolicy
{
    public const string VerifyRefusal = "verify_refusal";

    /// <summary>The run waits for the flow a disputed refusal started.</summary>
    public const string RefusalFlow = "refusal_flow";

    /// <summary>The reason code of the question about a disputed refusal.</summary>
    public const string RefusalDisputed = "refusal_disputed";

    /// <summary>What the bridge answers that question with when the client can no longer do so. Never offered.</summary>
    public const string ChoiceUnsupported = "unsupported";

    private const string DisputedChangeReason = "The refusal of this change is disputed. The stated reason is on the computer.";
    /// <summary>In place of an evidence text that is not kept. As long as the shortest one that counts.</summary>
    private const string EvidenceRecorded = "recorded";
    private const string NotComplete = "the refused result was not complete otherwise. Report it again in full.";

    private static DesktopCodingState AdvanceWithDisputes(DesktopCodingState s, string outcome, string? receiptJson, string? childResultsJson)
    {
        s = s with { RefusalEvents = Array.Empty<RefusalEvent>() };
        if (s.IsTerminal) return s;
        var receipt = Read(receiptJson);
        if (s.Stage == VerifyRefusal) return AfterRecheck(s, outcome, receipt);
        if (s.Stage == RefusalFlow) return AfterRefusalFlow(s, outcome, receipt, childResultsJson);
        if (!s.DisputesOn)
        {
            if (s.IsAtLeastV2 && receipt?.Dispute is { } dropped)
                s = Say(s, RefusalEvent.DisputeRefused, s.Stage, null, "unsupported", ("refusalId", dropped.RefusalId));
            return AdvanceResult(s with { Refusal = null }, outcome, receiptJson, childResultsJson);
        }

        var newest = s.NewestSeq;
        s = Measure(s, receipt);
        s = s with { NewestSeq = Math.Max(newest, Math.Max(receipt?.Coding?.MeasuredSeq ?? 0, receipt?.Refusal?.MeasuredSeq ?? 0)) };
        var isAnswer = outcome is not (WaitForDesktopStepActivity.OutcomeExpired or WaitForDesktopStepActivity.OutcomeNeedsApproval or WaitForDesktopStepActivity.OutcomeDenied);
        if (isAnswer && receipt?.Dispute is { } dispute)
        {
            if (WhyNotDisputable(s, dispute, receipt.Verification) is not { } reason)
            {
                // A complete good result counts as it is; there is nothing left to dispute.
                if (outcome == WaitForDesktopStepActivity.OutcomeSucceeded && AdvanceResult(s, outcome, receiptJson, childResultsJson) is var good && Counted(s, good))
                {
                    s = Say(s, RefusalEvent.DisputeRefused, s.Stage, null, "not_needed", ("refusalId", dispute.RefusalId), ("disputeId", dispute.DisputeId));
                    return good with { Refusal = null, RefusalEvents = s.RefusalEvents };
                }
                // The check may be the run the receipt reports, but not an older one.
                var check = receipt.Verification is { } v && v.MeasuredSeq > newest && v.MeasuredSeq >= s.NewestSeq ? receipt.Verification : null;
                return Judge(Take(s, dispute, receipt.Coding?.ChangeSha256), check, mayAskAgain: true);
            }
            // It is then a reply like any other, so it costs what that reply costs.
            s = Say(s, RefusalEvent.DisputeRefused, s.Stage, null, reason, ("refusalId", dispute.RefusalId), ("disputeId", dispute.DisputeId));
        }
        return WithRefusal(s, AdvanceResult(s, outcome, receiptJson, childResultsJson), receipt);
    }

    // ── the refusal ─────────────────────────────────────────────────────

    /// <summary>The step's refusal: the one it goes back for, and at <c>red_review</c> the one whose dispute led there.</summary>
    private static StepRefusal? RefusalOnStep(DesktopCodingState s)
        => !s.DisputesOn || s.Refusal is not { } r ? null : new StepRefusal
        {
            RefusalId = r.Id, Code = r.Code, Stage = r.Stage, StepSeq = (uint)r.Step, SubjectSha256 = r.Subject, MeasuredSeq = r.MeasuredSeq,
            DisputeAllowed = r.DisputeAllowed && r.Dispute is null,
            DisputeId = s.Stage == RedReview ? r.Dispute?.DisputeId : null,
        };

    /// <summary>Puts the refusal on <paramref name="next"/> when the result was refused and the work goes on; takes it off when it does not.</summary>
    private static DesktopCodingState WithRefusal(DesktopCodingState s, DesktopCodingState next, StepReceipt? receipt)
    {
        static int Count(DesktopCodingState x, string key) => x.Attempts.TryGetValue(key, out var n) ? n : 0;
        var key = BudgetKey(s.Stage);
        var refused = !next.IsTerminal && next.PendingWait is null && Count(next, key) == Count(s, key) + 1 && Count(next, GreenFailures) == Count(s, GreenFailures);
        if (!refused || s.Stage is not (Red or Green or Refactor or Verify)) return next with { Refusal = null };
        // A reply without a code of its own leaves the refusal before it standing.
        if (CodeOf(s, receipt) is not var (code, subject)) return next with { Refusal = s.Refusal is { } old && old.BackTo == next.Stage ? old : null };
        var seq = receipt!.Refusal?.MeasuredSeq ?? receipt.Coding?.MeasuredSeq;
        var known = Find(s, KeyOf(s.Stage, code, subject));
        return next with
        {
            Refusal = new CodingRefusal
            {
                Id = "rf-" + DesktopRefusals.HashOf(s.InstanceKey ?? string.Empty, s.Stage, next.Steps.ToString(CultureInfo.InvariantCulture), code)[..16],
                Code = code, Stage = s.Stage, BackTo = next.Stage, Step = next.Steps, Subject = subject, MeasuredSeq = seq,
                DisputeAllowed = DesktopRefusals.IsDisputable(code) && (known is null || (!known.Closed && seq > known.MeasuredSeq)),
                ReceiptJson = BrainCellWire.Serialize(Reduced(receipt)),
            },
        };
    }

    /// <summary>
    /// Why a result was refused, and what it is about; null when it only says itself that it is not done. The client's own code
    /// goes first, except for a change to the red tests, which the cell sees itself.
    /// </summary>
    private static (string Code, string Subject)? CodeOf(DesktopCodingState s, StepReceipt? receipt)
    {
        if (receipt is null) return null;
        if (UnexplainedRedChange(s, receipt) is { } edited) return (DesktopRefusals.RedTestsEdited, edited);
        if (receipt.Refusal is { } own) return (own.Code, own.SubjectSha256.ToLowerInvariant());
        if (receipt.Status != ReceiptStatus.Succeeded) return null;
        var c = receipt.Coding;
        var gaps = EvidenceGaps(s.Stage, c);
        if (gaps.Count > 0) return (DesktopRefusals.EvidenceMissing, DesktopRefusals.HashOf(gaps.ToArray()));
        var code = s.Stage switch
        {
            Red => JudgeRed(receipt) switch
            {
                RedVerdict.AlreadyPassing => DesktopRefusals.TestsAlreadyPass,
                RedVerdict.WrongReason => DesktopRefusals.WrongFailReason,
                RedVerdict.NoRunEvidence => DesktopRefusals.NoRunEvidence,
                _ => null,
            },
            _ when receipt.TestsPassed is null => DesktopRefusals.TestsNotRun,
            Green or Refactor when s.RedTestsSha256 is not null && c?.RedTestsSha256 is null => DesktopRefusals.RedHashMissing,
            Refactor when c?.RedTestsSha256 is { } sha && sha != s.RedTestsSha256 => DesktopRefusals.RedTestsEdited,
            _ => null,
        };
        return code switch
        {
            null => null,
            DesktopRefusals.RedTestsEdited => (code, c!.RedTestsSha256!),
            _ => (code, DesktopRefusals.HashOf(s.Stage, code, c?.RedTestsSha256 ?? s.RedTestsSha256 ?? string.Empty)),
        };
    }

    private static StepReceipt Reduced(StepReceipt r) => new()
    {
        Status = r.Status, TestsPassed = r.TestsPassed, LintPassed = r.LintPassed, Documents = r.Documents, Refusal = r.Refusal,
        Coding = r.Coding is not { } c ? null : new CodingReceipt
        {
            // Only that there was evidence: it was checked as it came, and its text is not kept.
            Checks = c.Checks?.Select(x => new CodingCheck { Id = x.Id, Status = x.Status, Evidence = (x.Evidence ?? string.Empty).Trim().Length < MinEvidenceChars ? string.Empty : EvidenceRecorded }).ToList(),
            TestsWritten = c.TestsWritten, TestsFailed = c.TestsFailed, FailReason = c.FailReason, RedTestsSha256 = c.RedTestsSha256,
            TestsTotal = c.TestsTotal, ChangeSha256 = c.ChangeSha256, MeasuredSeq = c.MeasuredSeq,
        },
    };

    // ── the dispute ─────────────────────────────────────────────────────

    private static string KeyOf(string stage, string code, string subject) => $"{stage}|{code}|{subject}";
    private static string KeyOf(CodingRefusal r) => KeyOf(r.Stage, r.Code, r.Subject);
    private static DisputedSubject? Find(DesktopCodingState s, string key) => s.Disputed.FirstOrDefault(d => d.Key == key);

    private static DesktopCodingState Put(DesktopCodingState s, DisputedSubject d)
        => s with { Disputed = s.Disputed.Where(x => x.Key != d.Key).Append(d).ToList() };

    /// <summary>The person is asked about the change in <see cref="DesktopCodingState.ProposedRedTestsSha256"/>: that is theirs from here on.</summary>
    private static DesktopCodingState ClosedToDisputes(DesktopCodingState s)
    {
        if (!s.DisputesOn || s.ProposedRedTestsSha256 is not { } sha) return s;
        foreach (var stage in new[] { Green, Refactor })
        {
            var key = KeyOf(stage, DesktopRefusals.RedTestsEdited, sha);
            s = Put(s, (Find(s, key) ?? new DisputedSubject(key, Array.Empty<string>())) with { Closed = true });
        }
        return s;
    }

    /// <summary>
    /// One dispute per refusal, and per thing it is about. The same thing again needs evidence not seen before and a newer
    /// measurement. A run has no step limit, so with the attempt each refusal costs this is what ends it.
    /// </summary>
    private static string? WhyNotDisputable(DesktopCodingState s, RefusalDispute d, RefusalVerification? v)
    {
        if (s.Refusal is not { } r || r.Id != d.RefusalId) return "unknown_refusal";
        if (r.Dispute is not null) return "already_disputed";
        if (!DesktopRefusals.IsDisputable(r.Code)) return "not_disputable";
        if (Find(s, KeyOf(r)) is not { } known) return null;
        if (known.Closed) return "not_disputable";
        var newest = Math.Max(r.MeasuredSeq ?? 0, v?.MeasuredSeq ?? 0);
        return newest <= known.MeasuredSeq || known.Evidence.Contains(d.EvidenceSha256, StringComparer.OrdinalIgnoreCase) ? "no_new_evidence" : null;
    }

    private static DesktopCodingState Take(DesktopCodingState s, RefusalDispute d, string? changeSha256)
    {
        var r = s.Refusal!;
        var known = Find(s, KeyOf(r)) ?? new DisputedSubject(KeyOf(r), Array.Empty<string>());
        s = Put(s, known with { Evidence = known.Evidence.Append(d.EvidenceSha256).ToList() }) with
        {
            Steps = s.Steps + 1,
            Refusal = r with { Dispute = d, ChangeSha256 = changeSha256 },
        };
        return Say(s, RefusalEvent.Disputed, r.Stage, d.ClaimCode, r.Code,
            ("claimCode", d.ClaimCode), ("evidenceCount", d.EvidenceCount), ("evidenceSha256", d.EvidenceSha256));
    }

    private static InternalStep VerifyRefusalStep(DesktopCodingState s)
    {
        var (r, d) = (s.Refusal!, s.Refusal!.Dispute!);
        return new InternalStep
        {
            StageId = VerifyRefusal,
            Role = BrainRole.Orchestrator,
            RecommendedTier = ModelTier.Fast,
            Brief = "# Check a disputed refusal\n\nMeasure again what the disputed refusal is about, with no model, and report verification. Change no files.",
            AcceptanceChecks = new List<string> { "verification reported" },
            ExactCalls = new List<ExactCall> { new ExactCall.VerifyRefusal(r.Id, d.DisputeId, d.EvidenceSha256) },
            MaxRetries = 1,
        };
    }

    private static DesktopCodingState AfterRecheck(DesktopCodingState s, string outcome, StepReceipt? receipt)
    {
        s = s with { Steps = s.Steps + 1 };
        return outcome == WaitForDesktopStepActivity.OutcomeExpired ? Terminal(s, Halt, "wait_expired", "The step was not finished in time.")
            : s.Refusal?.Dispute is null ? Terminal(s, Escalate, "unknown_stage", "No refusal is disputed.")
            : Judge(s, s.DisputesOn && receipt is { Status: ReceiptStatus.Succeeded, Verification: { } v } && v.MeasuredSeq > s.NewestSeq ? v : null, mayAskAgain: false);
    }

    /// <summary>Decides on what was measured. Without a check that is newer than every run before it the client is asked once; then the refusal stands.</summary>
    private static DesktopCodingState Judge(DesktopCodingState s, RefusalVerification? v, bool mayAskAgain)
    {
        var (r, d) = (s.Refusal!, s.Refusal!.Dispute!);
        if (v is null || v.RefusalId != r.Id || v.DisputeId != d.DisputeId || v.MeasuredSeq <= (r.MeasuredSeq ?? 0)
            || !string.Equals(v.EvidenceSha256, d.EvidenceSha256, StringComparison.OrdinalIgnoreCase))
            return mayAskAgain ? s with { Stage = VerifyRefusal, IsRevision = false } : Stands(s);

        s = Put(s, Find(s, KeyOf(r))! with { MeasuredSeq = v.MeasuredSeq }) with { NewestSeq = v.MeasuredSeq };
        if (v.Measured is { } m && r.Stage != Red)
            s = s with { LastMeasured = new CodingMeasurement(v.MeasuredSeq, r.Stage, m.TestsTotal, m.TestsFailed, m.FailedChecks, m.RedTestsSha256?.ToLowerInvariant(), m.ChangeSha256?.ToLowerInvariant()) };
        var own = AllowedBy(s, r, v);
        var allowed = own.Where(v.AllowedOutcomes.Contains).Append(DesktopRefusals.Unsettled).Distinct().ToList();
        s = Say(s with { Refusal = r with { Allowed = allowed, CheckPassed = PassedIn(v, s, r), MissingCode = MissingCodeOf(v), ToolSha256 = s.MissingToolRulesSupported ? MissingToolOf(v) : null } }, RefusalEvent.Verified, r.Stage, v.Verdict, r.Code,
            ("verdict", v.Verdict), ("factCodes", v.Facts.Select(f => f.Code).Distinct().ToArray()), ("measuredSeq", v.MeasuredSeq), ("allowedOutcomes", allowed.ToArray()),
            ("onlyCell", own.Except(v.AllowedOutcomes).ToArray()), ("onlyClient", v.AllowedOutcomes.Except(own).Distinct().ToArray()));
        if (s.MissingToolRulesSupported)
            foreach (var code in v.Facts.Where(f => f.ToolSha256 is not null && DesktopRefusals.ToolHashOf(f) is null).Select(f => f.Code).Distinct())
                s = Say(s, RefusalEvent.ToolHashInvalid, r.Stage, null, code, ("factCode", code));
        if (allowed.Contains(DesktopRefusals.RefusalWrong))
        {
            s = Say(s, RefusalEvent.Fault, r.Stage, null, r.Code, ("code", r.Code), ("factCodes", v.Facts.Select(f => f.Code).Distinct().ToArray()));
            if (TargetOf(s, DesktopRefusals.RefusalWrong) == DesktopRefusals.Continue)
                return Follow(s, DesktopRefusals.RefusalWrong, DesktopRefusals.Continue, "tamma", null);
        }
        // The word of an agent did not hold, so the same flow is not asked again.
        if (allowed.Contains(DesktopRefusals.ToolMissing) && VouchFor(s) is { } vouched)
            return RefusalWait(Say(s with { Refusal = s.Refusal! with { PersonOnly = true } }, RefusalEvent.FlowSkipped, r.Stage, DesktopRefusals.ToolMissing, "tool_vouched_for",
                ("flow", DesktopRefusals.ToolAvailability), ("toolSha256", vouched.ToolSha256), ("earlierInstanceId", vouched.ChildInstanceId)));
        // Nothing was found out, so there is nothing to decide.
        return v.Verdict == DesktopRefusals.Inconclusive && allowed.All(o => o is DesktopRefusals.RefusalAgreed or DesktopRefusals.Unsettled) ? Stands(s) : RefusalWait(s);
    }

    /// <summary>Whether the check's own run passed, on the refused code and with the accepted red tests.</summary>
    private static bool? PassedIn(RefusalVerification v, DesktopCodingState s, CodingRefusal r)
        => v.Facts.Any(f => f.Code == DesktopRefusals.TestFailed) ? false
            : v.Measured is not { TestsTotal: > 0 } m || Differs(m.RedTestsSha256, s.RedTestsSha256) || Differs(m.ChangeSha256, Read(r.ReceiptJson)?.Coding?.ChangeSha256) ? null
            : m.TestsFailed == 0 && m.FailedChecks.Count == 0;

    private static bool Differs(string? reported, string? known) => reported is not null && !string.Equals(reported, known, StringComparison.OrdinalIgnoreCase);

    /// <summary>The outcomes the facts allow, in the order they are offered. The refused result is only ever accepted by the first.</summary>
    private static List<string> AllowedBy(DesktopCodingState s, CodingRefusal r, RefusalVerification v)
    {
        bool Has(params string[] codes) => v.Facts.Any(f => codes.Contains(f.Code));
        bool Document(string kind, string? expected) => v.Facts.Any(f => f.Code == DesktopRefusals.DocMatch && f.Kind == kind
            && f.ExpectedSha256 is { } sha && string.Equals(sha, f.ObservedSha256, StringComparison.OrdinalIgnoreCase)
            && (expected is null || string.Equals(sha, expected, StringComparison.OrdinalIgnoreCase)));
        var failing = MeasuredBug(s) is not null;
        var requirement = Document(DesktopRefusals.KindRequirement, null);
        return DesktopRefusals.Outcomes.Select(o => o.Outcome).Where(o => o switch
        {
            DesktopRefusals.RefusalWrong => DesktopRefusals.IsLifted(r.Code, v, s.RedTestsSha256, Read(r.ReceiptJson)?.Coding?.TestsWritten),
            DesktopRefusals.RealBug => failing,
            DesktopRefusals.TestsChange => r.Code == DesktopRefusals.RedTestsEdited
                ? Has(DesktopRefusals.BlobDiffers) && r.Dispute!.ReasonSha256 is not null
                : requirement,
            DesktopRefusals.DesignChange => Document(DesktopRefusals.KindDesign, s.Documents.FirstOrDefault(d => d.Kind == "plan")?.Sha256)
                && (failing || Has(DesktopRefusals.TestFailed, DesktopRefusals.CheckFailed, DesktopRefusals.CheckUnavailable)),
            DesktopRefusals.RequirementUnclear => requirement && Has(DesktopRefusals.TestFailed, DesktopRefusals.TestPassed),
            DesktopRefusals.ToolMissing => Has(DesktopRefusals.CommandNotFound, DesktopRefusals.CheckUnavailable),
            _ => true,
        }).ToList();
    }

    private static string? MissingCodeOf(RefusalVerification v)
        => v.Facts.Any(f => f.Code == DesktopRefusals.CommandNotFound) ? DesktopRefusals.MissingExit127
            : v.Facts.Any(f => f.Code == DesktopRefusals.CheckUnavailable) ? DesktopRefusals.MissingCheck : null;

    /// <summary>Null when the check named no tool, or more than one: then it is not known which one a flow was about.</summary>
    private static string? MissingToolOf(RefusalVerification v)
        => v.Facts.Select(DesktopRefusals.ToolHashOf).OfType<string>().Distinct().ToList() is [var tool] ? tool : null;

    /// <summary>The earlier word for the tool that is missing now; null when there is none, or the run would not start the flow anyway.</summary>
    private static VouchedTool? VouchFor(DesktopCodingState s)
        => s.RefusalFlowsSupported && s.Refusal?.ToolSha256 is { } tool
           && s.RefusalRoutes?.GetValueOrDefault(DesktopRefusals.ToolMissing) == DesktopRefusals.ToToolAvailability
            ? s.VouchedTools.FirstOrDefault(t => t.ToolSha256 == tool) : null;

    /// <summary>
    /// The route of an outcome. A flow this run cannot start, already started for the same thing, or that an earlier one gave a wrong
    /// answer to, leaves it to the person.
    /// </summary>
    private static string TargetOf(DesktopCodingState s, string outcome)
        => s.RefusalRoutes?.TryGetValue(outcome, out var target) != true ? DesktopRefusals.Person
            : DesktopRefusals.FlowOf(target!) is { } flow
              && (!s.RefusalFlowsSupported || (s.Refusal is { } r && Find(s, KeyOf(r))?.Flows?.Contains(flow) == true)
                  || (flow == DesktopRefusals.ToolAvailability && VouchFor(s) is not null)) ? DesktopRefusals.Person
            : target!;

    // ── the decision ────────────────────────────────────────────────────

    private static string OutcomeLabel(string outcome) => outcome switch
    {
        DesktopRefusals.RefusalWrong => "The refusal was wrong: accept the result",
        DesktopRefusals.RefusalAgreed => "The refusal is right: fix it",
        DesktopRefusals.RealBug => "It is a bug: find the cause and repair it",
        DesktopRefusals.TestsChange => "The tests have to change",
        DesktopRefusals.DesignChange => "The design has to change",
        DesktopRefusals.RequirementUnclear => "The requirement is not clear",
        DesktopRefusals.ToolMissing => "A tool or access is missing",
        _ => "None of these: go on with my answer",
    };

    private static bool OrchestratorMayPick(DesktopCodingState s, string outcome)
        => !s.Refusal!.PersonOnly && outcome != DesktopRefusals.RefusalWrong && TargetOf(s, outcome) != DesktopRefusals.Person;

    /// <summary>Asks, also in a child run. The Orchestrator may pick what the flow sends somewhere; the rest is the person's.</summary>
    private static DesktopCodingState RefusalWait(DesktopCodingState s)
    {
        var r = s.Refusal!;
        var seq = s.WaitSeq + 1;
        var options = r.Allowed!.OrderBy(o => o == DesktopRefusals.RefusalWrong)
            .Select(o => new DesktopWaitOption(o, OutcomeLabel(o), OrchestratorMayPick(s, o)))
            .Append(new DesktopWaitOption("abort", StopLabel(s, "Stop this work"))).ToList();
        return s with
        {
            Stage = r.BackTo,
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{r.BackTo}-{seq}",
                Kind = "escalation",
                Purpose = WaitPurposes.TechnicalStop,
                ReasonCode = RefusalDisputed,
                Question = $"The {r.Stage} result was refused ({r.Code}) and the refusal is disputed."
                    + (VouchFor(s) is not null ? " An earlier look said that the missing tool can be used or replaced." : r.PersonOnly ? " The tool it needs is not available." : string.Empty) + " How does the work go on?",
                Options = options,
                TimeoutSeconds = s.WaitTimeoutSeconds,
                OriginalReasonCode = RefusalDisputed,
            },
        };
    }

    private static DesktopCodingState AfterRefusalAnswer(DesktopCodingState s, string choice, string? answer, string by)
    {
        s = s with { RefusalEvents = Array.Empty<RefusalEvent>() };
        var asked = s.PendingWait!;
        var cleared = s with { PendingWait = null };
        if (s.Refusal?.Allowed is null || !s.DisputesOn) return Stands(cleared);
        var person = by == DesktopLoopSettle.ByPerson;
        var option = asked.Options.FirstOrDefault(o => o.Id == choice);
        // Only the person's own word starts debugging: a normal debug run, which asks for its commit like any other. From anybody else
        // it is the same question, for the person.
        if (option is not null && choice == DesktopRefusals.RealBug && !person)
            return s with
            {
                PendingWait = asked.ForThePerson() with
                {
                    HandedOver = true,
                    Options = asked.Options.Select(o => o with { ActionKey = null, Orchestrator = false }).ToList(),
                },
            };
        // A question from before the label said what the choice starts is asked once more with the present one.
        if (option is not null && choice == DesktopRefusals.RealBug && option.Label != OutcomeLabel(DesktopRefusals.RealBug))
        {
            var again = RefusalWait(cleared with { Said = DesktopAuthors.Add(s.Said, $"answer at {s.Stage}", by, answer) });
            return again with { PendingWait = again.PendingWait!.ForThePerson() };
        }
        if (option is null || !(person || (option.Orchestrator && OrchestratorMayPick(s, choice)))) return RefusalWait(cleared);
        if (choice == "abort") return Stopped(cleared, RefusalDisputed, by);
        var target = TargetOf(s, choice);
        if (choice == DesktopRefusals.RefusalWrong) target = DesktopRefusals.Continue;
        return Follow(cleared with { Said = DesktopAuthors.Add(s.Said, $"answer at {s.Stage}", by, answer) }, choice, target, by, answer);
    }

    /// <summary>
    /// The refusal stands: a normal retry of the stage, on the attempt the refusal already spent. A refusal only exists while
    /// attempts are left, so nobody is asked here; that comes when they run out.
    /// </summary>
    private static DesktopCodingState Stands(DesktopCodingState s)
    {
        if (s.Refusal is not { } r) return s with { Stage = Green, IsRevision = true };
        s = Say(s, RefusalEvent.Settled, r.Stage, DesktopRefusals.Unsettled, "tamma", ("outcome", DesktopRefusals.Unsettled), ("decidedBy", "tamma"));
        return s with { Stage = r.BackTo, IsRevision = true, Refusal = r with { DisputeAllowed = false } };
    }

    private static DesktopCodingState Follow(DesktopCodingState s, string outcome, string target, string by, string? answer)
    {
        var r = s.Refusal!;
        s = Say(s, RefusalEvent.Settled, r.Stage, outcome, by, ("outcome", outcome), ("decidedBy", by));
        s = Say(s, RefusalEvent.Routed, r.Stage, outcome, target, ("outcome", outcome), ("target", target));
        // Back at the stage it is no longer open to dispute, and costs nothing more than the attempt the refusal spent.
        var back = s with
        {
            Stage = r.BackTo,
            IsRevision = true,
            Refusal = r with { DisputeAllowed = false },
            LastNotes = string.IsNullOrWhiteSpace(answer) ? s.LastNotes : DesktopAuthors.Answer(answer, by),
            LastNotesBy = string.IsNullOrWhiteSpace(answer) ? s.LastNotesBy : by,
        };
        switch (target)
        {
            case DesktopRefusals.Continue:
                return Lifted(s, r);
            case DesktopRefusals.ToDebug when MeasuredBug(s) is { } bug:
                return DebugHandoff(s with
                {
                    Refusal = null,
                    DebugFact = bug.TestsFailed > 0
                        ? $"The last measured run has {bug.TestsFailed.ToString(CultureInfo.InvariantCulture)} failing tests."
                        : $"The last measured run failed these checks: {string.Join(", ", bug.FailedChecks)}.",
                });
            case var _ when DesktopRefusals.FlowOf(target) is { } flow:
                var known = Find(s, KeyOf(r))!;
                return Put(back, known with { Flows = (known.Flows ?? Array.Empty<string>()).Append(flow).ToList() }) with
                {
                    Stage = RefusalFlow,
                    IsRevision = false,
                    Refusal = back.Refusal! with { Flow = flow, Outcome = outcome },
                };
            case DesktopRefusals.ToDesign:
                return back with { Stage = Design, Refusal = null, ProposedRedTestsSha256 = null, ProposedRedChangeReason = null };
            // The person had these tests restored: another change to them is theirs to decide, also when it comes as a dispute.
            case DesktopRefusals.ToRedReview when r.Code == DesktopRefusals.RedTestsEdited && s.RedTestsKeptByPerson:
                return PersonDecidesRedChange(CanAsk(s) ? s with { Refusal = r with { DisputeAllowed = false } } : s, r.Subject!,
                    missing: Rejudged(s, r) is null ? NotComplete : null, DisputedChangeReason);
            case DesktopRefusals.ToRedReview when r.Code == DesktopRefusals.RedTestsEdited:
                return s with
                {
                    Stage = RedReview,
                    IsRevision = false,
                    Refusal = r with { DisputeAllowed = false },
                    ProposedRedTestsSha256 = r.Subject,
                    ProposedRedChangeReason = DisputedChangeReason,
                    RedEditMissing = Rejudged(s, r) is null ? NotComplete : null,
                };
            case DesktopRefusals.ToRedReview:
                return back with
                {
                    LastNotes = "The tests may change: make the change and say why in coding.red_change_reason; a reviewer decides."
                        + (string.IsNullOrWhiteSpace(answer) ? string.Empty : " " + DesktopAuthors.Answer(answer, by)),
                };
            default:
                return back;
        }
    }

    // ── a flow the refusal started ──────────────────────────────────────

    /// <summary>Starts the flow with closed codes only. The client adds the texts from its own store.</summary>
    private static string RefusalFlowJson(DesktopCodingState s)
    {
        var r = s.Refusal!;
        var inputs = r.Flow == DesktopRefusals.RequirementQuestion
            ? new Dictionary<string, string>
            {
                ["question_code"] = r.Dispute?.ClaimCode == "requirement_conflict" ? "requirement_conflict" : DesktopRefusals.RequirementUnclear,
            }
            : new Dictionary<string, string> { ["needed_for"] = r.Stage, ["missing_code"] = r.MissingCode! };
        if (s.RunId is { } run) inputs["from_run_id"] = run;
        return WaitForDesktopStepActivity.SubFlowJson(new DesktopChildRequest(r.Flow!, "orchestrator", CatalogFlowPolicy.SafeIssueJson(), inputs));
    }

    /// <summary>
    /// The flow ended. An answer sends the work back to the same stage; without one the refusal stands. Neither costs another attempt.
    /// What it brought is the cell's own record in <paramref name="childResultsJson"/>, weighed against <paramref name="receipt"/> by <see cref="ChildEnding"/>.
    /// </summary>
    private static DesktopCodingState AfterRefusalFlow(DesktopCodingState s, string outcome, StepReceipt? receipt, string? childResultsJson)
    {
        s = s with { Steps = s.Steps + 1 };
        if (outcome == WaitForDesktopStepActivity.OutcomeExpired) return Terminal(s, Halt, "wait_expired", "The step was not finished in time.");
        if (s.Refusal is not { Flow: { } flow, Outcome: { } settled } r) return Terminal(s, Escalate, "unknown_stage", "No refusal started a flow.");
        // Also when the client went on without the support and the flow was not cancelled: what it brings no longer counts.
        var supported = s.DisputesOn && s.RefusalFlowsSupported;
        var child = ChildOf(childResultsJson);
        var ended = child is null ? null : ChildEnding.Of(child, receipt?.Status == ReceiptStatus.Succeeded);
        var recorded = ended?.Result;
        // For the run's events only.
        var said = supported ? receipt?.Result : null;
        var good = (flow, recorded) switch
        {
            (DesktopRefusals.RequirementQuestion, DesktopRefusals.Answered) => "The question about the requirement was answered (answered). Go on with that answer.",
            (DesktopRefusals.ToolAvailability, DesktopRefusals.Available) => "The missing tool was looked into (available): it can be used. Go on with it.",
            (DesktopRefusals.ToolAvailability, DesktopRefusals.Alternative) => "The missing tool was looked into (alternative): use the other tool that was named.",
            (DesktopRefusals.ToolAvailability, DesktopRefusals.ProceedWithout) => "The missing tool was looked into (proceed_without): go on without the checks that need it.",
            // Only on the person's own choice: a step or the Orchestrator that says so changes nothing.
            (DesktopRefusals.ToolAvailability, DesktopRefusals.InstallRequested) when s.MissingToolRulesSupported && ended is { EndedByPerson: true }
                => "The person chose to install the missing tool (install_requested). Install it the way they chose, as a normal action under the run's action levels, then go on with it.",
            _ => null,
        };
        // The flow alone cannot say that a person stopped it: the cell has to have it on record that their choice ended it.
        if (flow == DesktopRefusals.ToolAvailability && recorded == DesktopRefusals.StoppedByPerson && ended is { EndedByPerson: true })
            return Stopped(Went(DesktopRefusals.Person, recorded), RefusalDisputed);
        if (flow == DesktopRefusals.ToolAvailability && supported && recorded == DesktopRefusals.NotAvailable)
            return RefusalWait(Went(DesktopRefusals.Person, recorded) with { Refusal = r with { PersonOnly = true } });
        var note = supported && ended is { Usable: true } ? good : null;
        // A person had a say in a result that cannot be used: they are asked, instead of going on as if they had said nothing.
        if (note is null && supported && good is not null && ended is { PersonAnswered: true })
        {
            var again = RefusalWait(Went(DesktopRefusals.Person, said) with { Refusal = r with { PersonOnly = true } });
            return again with
            {
                PendingWait = again.PendingWait! with
                {
                    Question = $"The {r.Stage} result was refused ({r.Code}) and the refusal is disputed. A person answered in the flow about it, but its result could not be used. How does the work go on?",
                },
            };
        }
        if (note is not null && flow == DesktopRefusals.ToolAvailability && recorded is DesktopRefusals.Available or DesktopRefusals.Alternative
            && r.ToolSha256 is { } tool && ended is { PersonAnswered: false } && s.VouchedTools.All(t => t.ToolSha256 != tool))
            s = s with { VouchedTools = s.VouchedTools.Append(new VouchedTool(tool, child!.InstanceId)).ToList() };
        s = Went(DesktopRefusals.SameStage, said) with { Stage = r.BackTo, IsRevision = true };
        return note is null ? s : s with { LastNotes = note, LastNotesBy = null };

        DesktopCodingState Went(string target, string? result)
            => Say(s, RefusalEvent.Routed, r.Stage, settled, target, ("outcome", settled), ("target", target), ("flow", flow), ("result", result ?? "none"));
    }

    private static DesktopChildResult? ChildOf(string? childResultsJson)
        => !string.IsNullOrWhiteSpace(childResultsJson)
           && JsonSerializer.Deserialize<List<DesktopChildResult>>(childResultsJson, DesktopStepMailbox.Json) is [var child] ? child : null;

    // ── a refusal that was wrong ────────────────────────────────────────

    /// <summary>
    /// The refusal's own attempt is given back, once per thing and at most as often as the stage has attempts, and the refused result is judged again with the one fact corrected.
    /// When it still does not count, or the code changed since, the stage runs again.
    /// </summary>
    private static DesktopCodingState Lifted(DesktopCodingState s, CodingRefusal r)
    {
        var known = Find(s, KeyOf(r))!;
        var key = BudgetKey(r.Stage);
        // The client names the thing, so a new one each time would otherwise go on for ever.
        var refunds = s.Disputed.Count(d => d.Refunded && BudgetKey(d.Key.Split('|')[0]) == key);
        if (!known.Refunded && refunds < MaxRetriesFor(s, r.Stage) && s.Attempts.TryGetValue(key, out var used) && used > 0)
            s = Put(s, known with { Refunded = true }) with
            {
                Attempts = new Dictionary<string, int>(s.Attempts) { [key] = used - 1 },
                RedRewrites = r.Code is DesktopRefusals.TestsAlreadyPass or DesktopRefusals.WrongFailReason ? Math.Max(0, s.RedRewrites - 1) : s.RedRewrites,
            };
        s = s with { LastNotes = null, LastNotesBy = null };
        var change = Read(r.ReceiptJson)?.Coding?.ChangeSha256;
        if (change is not null && string.Equals(change, r.ChangeSha256, StringComparison.OrdinalIgnoreCase) && Rejudged(s, r) is { } accepted)
            return accepted with { Refusal = null, RefusalEvents = s.RefusalEvents };
        return s with
        {
            Stage = r.BackTo, IsRevision = true, Refusal = null,
            LastNotes = $"The refusal ({r.Code}) was withdrawn. Report this step again in full, with all its evidence.",
        };
    }

    /// <summary>Where the refused result leads with the one fact the refusal was about corrected; null when it is still not accepted.</summary>
    private static DesktopCodingState? Rejudged(DesktopCodingState s, CodingRefusal r)
    {
        var kept = Read(r.ReceiptJson)!;
        var c = kept.Coding ?? new CodingReceipt();
        var rule = DesktopRefusals.LiftRule(r.Code);
        var passed = r.Stage != Red && r.Code is DesktopRefusals.TestsNotRun or "tests_not_passing" or "no_evidence" ? r.CheckPassed : kept.TestsPassed;
        var json = BrainCellWire.Serialize(new StepReceipt
        {
            // The client marks a result it refuses itself as not succeeded.
            Status = kept.Refusal is not null ? ReceiptStatus.Succeeded : kept.Status,
            TestsPassed = passed, LintPassed = kept.LintPassed, Documents = kept.Documents,
            Coding = new CodingReceipt
            {
                Checks = c.Checks, TestsWritten = c.TestsWritten,
                TestsFailed = r.Code == DesktopRefusals.TestsAlreadyPass ? c.TestsWritten : c.TestsFailed,
                // Tests that were said to pass had no reason to give.
                FailReason = c.FailReason ?? (r.Stage == Red && rule == DesktopRefusals.LiftedBy.FailingTests ? FailAssertion : null),
                // Only a refusal about the red tests says that these are unchanged; one about other tests does not.
                RedTestsSha256 = r.Stage != Red && r.Code is DesktopRefusals.RedTestsEdited or DesktopRefusals.RedHashMissing ? s.RedTestsSha256 : c.RedTestsSha256,
                TestsTotal = c.TestsTotal, ChangeSha256 = c.ChangeSha256, MeasuredSeq = c.MeasuredSeq,
            },
        });
        var at = s with { Stage = r.Stage, PendingWait = null, AnsweredResultCode = null };
        var outcome = WaitForDesktopStepActivity.OutcomeForReceipt(json, WaitForDesktopStepActivity.RequiredFlagsFor(StepJsonFor(at), WorkflowId));
        var next = AdvanceResult(at, outcome, json);
        return Counted(at, next) ? next : null;
    }

    private static bool Counted(DesktopCodingState before, DesktopCodingState after)
        // No count went up. A pass takes counts away. A run on a broken machine costs nothing, but it is no result either.
        => !after.IsTerminal && after.PendingWait is null && (!after.VerifyRerun || before.VerifyRerun)
           && after.Attempts.All(a => a.Key == DebugRoundsBefore || a.Value <= before.Attempts.GetValueOrDefault(a.Key));

    // ── what was measured ───────────────────────────────────────────────

    /// <summary>Keeps the latest test run after the red tests. One without a number says nothing that can be handed on, but it is newer.</summary>
    private static DesktopCodingState Measure(DesktopCodingState s, StepReceipt? receipt)
    {
        if (s.Stage is not (Green or Refactor or Verify or SelfReview) || receipt is null) return s;
        var c = receipt.Coding;
        var checks = s.Stage == Verify
            ? c?.Checks?.Where(x => x.Status == StatusFailed && x.Id != "lint").Select(x => x.Id).Distinct().ToList() ?? new() : new();
        if (receipt.TestsPassed is null && checks.Count == 0) return s;
        if (c?.MeasuredSeq < s.LastMeasured?.Seq) return s;
        return s with
        {
            LastMeasured = c?.MeasuredSeq is { } seq
                ? new CodingMeasurement(seq, s.Stage, c.TestsTotal ?? 0, c.TestsFailed ?? 0, checks, c.RedTestsSha256, c.ChangeSha256)
                : null,
        };
    }

    /// <summary>The latest measured run, when it failed with the red tests as they were accepted; null otherwise.</summary>
    private static CodingMeasurement? MeasuredBug(DesktopCodingState s)
        => s.LastMeasured is { Failed: true, RedTestsSha256: { } sha } m && string.Equals(sha, s.RedTestsSha256, StringComparison.Ordinal) ? m : null;

    /// <summary>What a <c>needs_debug</c> question hands to <c>desktop-debug</c>; null when disputes are off or nothing measured can be handed on.</summary>
    public static MeasuredFailure? MeasuredFailureOf(DesktopCodingState s)
        => s.DisputesOn && s.PendingWait?.ReasonCode == "needs_debug" && MeasuredBug(s) is { } m
            ? new MeasuredFailure
            {
                MeasuredSeq = m.Seq, Stage = m.Stage, TestsTotal = m.TestsTotal, TestsFailed = m.TestsFailed, FailedChecks = m.FailedChecks.ToList(),
                RedTestsSha256 = m.RedTestsSha256!, ChangeSha256 = m.ChangeSha256,
            }
            : null;

    private static DesktopCodingState Say(
        DesktopCodingState s, string kind, string stage, string? outcome, string? reason, params (string Name, object? Value)[] data)
    {
        var all = new Dictionary<string, object?> { ["workflowId"] = WorkflowId, ["stage"] = stage };
        if (s.Refusal is { } r) (all["refusalId"], all["code"], all["stepSeq"]) = (r.Id, r.Code, r.Step);
        if (s.Refusal?.Dispute is { } d) all["disputeId"] = d.DisputeId;
        foreach (var (name, value) in data) all[name] = value;
        return s with { RefusalEvents = s.RefusalEvents.Append(new RefusalEvent(kind, stage, outcome, reason, all)).ToList() };
    }
}
