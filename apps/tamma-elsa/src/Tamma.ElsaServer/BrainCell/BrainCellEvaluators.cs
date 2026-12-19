namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Deterministic <c>workflows/evaluate</c> scoring. No model calls: the same input always
/// gives the same verdict, so a run is reproducible and auditable from its receipts.
/// </summary>
public static class BrainCellEvaluator
{
    public const float PassThreshold = 0.7f;
    public const float ReviseThreshold = 0.4f;

    private static readonly string[] AcceptanceCues =
        { "acceptance", "should", "must", "expected", "- [ ]", "given ", "when ", "then " };

    private static readonly string[] VagueWords =
        { "something", "somehow", "etc", "tbd", "asap", "fix it", "stuff", "whatever" };

    /// <summary>Evaluates one request. <paramref name="boundIssue"/> is the issue the run started with.</summary>
    public static EvaluateResponse Evaluate(
        EvaluateKind kind, AutonomyLevel autonomy, IssueContext? requestIssue, StepReceipt? receipt,
        IssueContext boundIssue)
    {
        var findings = new List<Finding>();
        var (score, verdict) = kind switch
        {
            EvaluateKind.Ambiguity => Ambiguity(requestIssue ?? boundIssue, findings),
            EvaluateKind.PlanCritique => PlanCritique(receipt!, findings),
            _ => Gate(receipt!, findings),
        };

        score = MathF.Round(Math.Clamp(score, 0f, 1f), 2);
        return new EvaluateResponse
        {
            Kind = kind,
            Verdict = verdict,
            Score = score,
            ProceedAutonomously = ProceedAutonomously(verdict, score, autonomy),
            Findings = findings,
        };
    }

    /// <summary>Supervised never proceeds alone; guided needs a strong pass; autonomous any pass.</summary>
    public static bool ProceedAutonomously(GateVerdict verdict, float score, AutonomyLevel autonomy)
        => verdict == GateVerdict.Pass && autonomy switch
        {
            AutonomyLevel.Autonomous => score >= PassThreshold,
            AutonomyLevel.Guided => score >= 0.85f,
            _ => false,
        };

    private static (float, GateVerdict) Ambiguity(IssueContext issue, List<Finding> findings)
    {
        var score = 1f;
        var title = issue.Title.Trim();
        var summary = issue.Summary.Trim();
        var text = (title + "\n" + summary).ToLowerInvariant();

        if (title.Length < 12)
        {
            score -= 0.25f;
            findings.Add(new Finding { Code = "title_too_short", Message = "The title does not say what should change." });
        }
        if (summary.Length == 0)
        {
            score -= 0.35f;
            findings.Add(new Finding { Code = "missing_summary", Message = "The issue has no description." });
        }
        else if (summary.Length < 80)
        {
            score -= 0.15f;
            findings.Add(new Finding { Code = "summary_too_short", Message = "The description is too short to act on." });
        }
        if (!AcceptanceCues.Any(text.Contains))
        {
            score -= 0.15f;
            findings.Add(new Finding { Code = "no_acceptance_criteria", Message = "The issue does not say how to tell it is done." });
        }
        if (VagueWords.Any(w => ContainsWord(text, w)))
        {
            score -= 0.1f;
            findings.Add(new Finding { Code = "vague_language", Message = "The issue uses vague wording." });
        }
        return (score, VerdictFor(score));
    }

    private static (float, GateVerdict) PlanCritique(StepReceipt receipt, List<Finding> findings)
    {
        var plan = receipt.Documents.FirstOrDefault(d => d.Kind == DocumentKind.Plan);
        if (plan is null || plan.ByteLen == 0)
        {
            findings.Add(new Finding { Code = "missing_plan", Message = "The receipt carries no plan document." });
            return (0f, GateVerdict.Escalate);
        }

        var score = 0.6f;
        if (!string.IsNullOrWhiteSpace(plan.Summary)) score += 0.2f;
        else findings.Add(new Finding { Code = "plan_without_summary", Message = "The plan document has no summary." });

        var (statusScore, statusVerdict) = StatusEffect(receipt.Status, findings);
        score += statusScore;
        return (score, statusVerdict ?? VerdictFor(score));
    }

    private static (float, GateVerdict) Gate(StepReceipt receipt, List<Finding> findings)
    {
        var score = 1f;
        var flagFailed = false;
        void Flag(bool? value, string code, string message)
        {
            if (value != false) return;
            score -= 0.34f;
            flagFailed = true;
            findings.Add(new Finding { Code = code, Message = message });
        }
        Flag(receipt.TestsPassed, "tests_failed", "Tests failed.");
        Flag(receipt.LintPassed, "lint_failed", "Lint failed.");
        Flag(receipt.ReviewApproved, "review_rejected", "The review did not approve the change.");
        if (receipt.Documents.Count == 0)
        {
            score -= 0.1f;
            findings.Add(new Finding { Code = "no_documents", Message = "The receipt carries no document digests." });
        }

        var (statusScore, statusVerdict) = StatusEffect(receipt.Status, findings);
        score += statusScore - 0.2f; // succeeded adds back the 0.2
        if (statusVerdict is { } v) return (score, v);
        if (flagFailed) return (score, GateVerdict.Revise);
        return (score, VerdictFor(score));
    }

    /// <summary>Score delta and forced verdict of a receipt status.</summary>
    private static (float, GateVerdict?) StatusEffect(ReceiptStatus status, List<Finding> findings)
    {
        switch (status)
        {
            case ReceiptStatus.Succeeded:
                return (0.2f, null);
            case ReceiptStatus.NeedsRevision:
                findings.Add(new Finding { Code = "needs_revision", Message = "The step reported it needs revision." });
                return (-0.2f, GateVerdict.Revise);
            case ReceiptStatus.Failed:
                findings.Add(new Finding { Code = "step_failed", Message = "The step reported failure." });
                return (-0.4f, GateVerdict.Revise);
            default:
                findings.Add(new Finding { Code = "blocked", Message = "The step reported it is blocked." });
                return (-0.6f, GateVerdict.Escalate);
        }
    }

    private static GateVerdict VerdictFor(float score)
        => score >= PassThreshold ? GateVerdict.Pass : score >= ReviseThreshold ? GateVerdict.Revise : GateVerdict.Escalate;

    private static bool ContainsWord(string text, string word)
    {
        var i = text.IndexOf(word, StringComparison.Ordinal);
        while (i >= 0)
        {
            var before = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
            var end = i + word.Length;
            var after = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (before && after) return true;
            i = text.IndexOf(word, i + 1, StringComparison.Ordinal);
        }
        return false;
    }
}

/// <summary>
/// Deterministic <c>orc/decide</c>: the role and tier come from the step the instance is
/// waiting on; the budget hint moves the tier one notch; healthy providers offering that tier
/// are ranked by cost. A review step never goes back to the provider that produced the work
/// when any other healthy provider can take it (cross-provider review).
/// </summary>
public static class BrainCellOrc
{
    public const int MaxFallbacks = 4;

    public static OrcDecideResponse Decide(
        string stageId, BrainRole role, ModelTier stepTier, IReadOnlyList<ProviderOffer> providers,
        BudgetHint? budget, string? previousProvider, bool reviewVote = false)
    {
        var tier = AdjustTier(stepTier, budget);
        var healthy = providers.Where(p => p.Healthy && p.Models.Count > 0).ToList();

        var rationale = "tier_match";
        // A review is the reviewer role or any specialist seat casting a review vote (D15-2).
        if ((role == BrainRole.Reviewer || reviewVote) && !string.IsNullOrWhiteSpace(previousProvider))
        {
            var others = healthy
                .Where(p => !string.Equals(p.Provider, previousProvider, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (others.Count > 0)
            {
                healthy = others;
                rationale = "cross_provider_review";
            }
            else
            {
                rationale = "cross_provider_unavailable";
            }
        }

        var candidates = Rank(healthy, tier);
        if (candidates.Count == 0)
        {
            // Nearest tier: economy looks down first, everything else looks up first.
            foreach (var t in NearestTiers(tier, budget))
            {
                candidates = Rank(healthy, t);
                if (candidates.Count == 0) continue;
                if (rationale == "tier_match") rationale = "tier_fallback";
                break;
            }
        }

        if (candidates.Count == 0)
        {
            return new OrcDecideResponse
            {
                StageId = stageId, Role = role, Tier = tier, Selection = null,
                Fallbacks = new(), RationaleCode = "no_eligible_provider",
            };
        }

        return new OrcDecideResponse
        {
            StageId = stageId,
            Role = role,
            Tier = tier,
            Selection = candidates[0],
            Fallbacks = candidates.Skip(1).Take(MaxFallbacks).ToList(),
            RationaleCode = rationale,
        };
    }

    public static ModelTier AdjustTier(ModelTier tier, BudgetHint? budget) => budget switch
    {
        BudgetHint.Economy => tier == ModelTier.Frontier ? ModelTier.Balanced : ModelTier.Fast,
        BudgetHint.Premium => tier == ModelTier.Fast ? ModelTier.Balanced : ModelTier.Frontier,
        _ => tier,
    };

    private static IEnumerable<ModelTier> NearestTiers(ModelTier tier, BudgetHint? budget)
    {
        var all = new[] { ModelTier.Fast, ModelTier.Balanced, ModelTier.Frontier };
        var i = (int)tier;
        var down = budget == BudgetHint.Economy;
        return all.Where(t => t != tier)
            .OrderBy(t => Math.Abs((int)t - i))
            .ThenBy(t => down ? (int)t : -(int)t);
    }

    private static List<ProviderSelection> Rank(IEnumerable<ProviderOffer> providers, ModelTier tier)
        => providers
            .SelectMany(p => p.Models.Where(m => m.Tier == tier).Select(m => (p.Provider, Model: m)))
            .OrderBy(x => x.Model.CostWeight ?? 1f)
            .ThenBy(x => x.Provider, StringComparer.Ordinal)
            .ThenBy(x => x.Model.ModelId, StringComparer.Ordinal)
            .Select(x => new ProviderSelection { Provider = x.Provider, ModelId = x.Model.ModelId, Tier = tier })
            .ToList();
}
