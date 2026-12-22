using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>How the seats of a panel voted. Counts only: who voted what stays on the client's computer.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StepVotes
{
    [JsonPropertyName("approved")] public required int Approved { get; init; }
    [JsonPropertyName("rejected")] public required int Rejected { get; init; }

    /// <summary>Seats that ran and gave no clear vote. A seat that never answered may also be left out of every count.</summary>
    [JsonPropertyName("undecided")] public required int Undecided { get; init; }

    public bool Fits(int seats)
        => Approved >= 0 && Rejected >= 0 && Undecided >= 0 && (long)Approved + Rejected + Undecided <= seats;
}

/// <summary>What a stage reported as counts, for the event at the end of the run.</summary>
public sealed record CatalogStageCounts(
    [property: JsonPropertyName("stageId")] string StageId,
    [property: JsonPropertyName("counts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, int>? Counts,
    [property: JsonPropertyName("votes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StepVotes? Votes);

/// <summary>A review by several roles in one step (<c>seats</c> and <c>pass</c>, engine 10). The client runs the panel, the cell counts.</summary>
public static partial class CatalogFlowPolicy
{
    public const int MaxSeats = 6;
    public const string PassMajority = "majority";
    public const string PassAll = "all";
    public const string VoteApproved = "approved";
    public const string VoteRejected = "rejected";

    /// <summary>The votes are missing, or the receipt claims something else than they add up to.</summary>
    public const string ReasonVotesInvalid = "votes_invalid";

    /// <summary>True for a version whose client must know <c>seats</c>.</summary>
    public static bool NeedsSeats(CatalogFlowSpec spec) => spec.Stages.Any(s => s.Seats is not null);

    /// <summary>Every seat counts, also one that is missing or undecided: only an approval helps to pass.</summary>
    private static bool Passes(CatalogStageSpec stage, StepVotes votes)
        => stage.Pass == PassAll ? votes.Approved == stage.Seats!.Count : votes.Approved * 2 > stage.Seats!.Count;

    private static (ProofOutcome Outcome, string? Reason) JudgeVotes(CatalogStageSpec stage, StepReceipt receipt)
    {
        if (receipt.Votes is not { } votes || !votes.Fits(stage.Seats!.Count)) return (ProofOutcome.Failed, ReasonVotesInvalid);
        var passes = Passes(stage, votes);
        if (receipt.Result != (passes ? VoteApproved : VoteRejected) || (receipt.ReviewApproved ?? passes) != passes)
            return (ProofOutcome.Failed, ReasonVotesInvalid);
        return (passes ? ProofOutcome.Passed : ProofOutcome.NeedsRevision, null);
    }

    /// <summary>The counts a receipt reported, of the ones its stage declares; null without any.</summary>
    private static CatalogStageCounts? CountsOf(CatalogStageSpec stage, StepReceipt receipt)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, field) in stage.Output?.Report ?? new())
            if (field.Count && receipt.Report?.TryGetValue(name, out var value) == true && CatalogReport.CountOf(value) is { } count) counts[name] = count;
        var votes = stage.Seats is null ? null : receipt.Votes;
        return counts.Count == 0 && votes is null ? null : new CatalogStageCounts(stage.StageId, counts.Count > 0 ? counts : null, votes);
    }

    private static void ValidateSeats(List<CatalogStageSpec> stages, List<string> errors)
    {
        var roles = BrainRoles.Canonical.Select(r => r.ToWire()).ToHashSet(StringComparer.Ordinal);
        foreach (var stage in stages)
        {
            if (stage.Seats is null && stage.Pass is null) continue;
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (stage.Seats is null || stage.Pass is null) Error("seats and pass are used together");
            if (stage.Kind != CatalogStageKinds.ReviewVote) Error("seats is only allowed on a review_vote stage");
            if (stage.Seats is { } seats && (seats.Count is 0 or > MaxSeats || seats.Any(s => s is null || !roles.Contains(s))
                                             || seats.Distinct(StringComparer.Ordinal).Count() != seats.Count))
                Error($"seats lists 1 to {MaxSeats} different canonical roles");
            if (stage.Pass is not (null or PassMajority or PassAll)) Error($"pass is {PassMajority} or {PassAll}");
            if (stage.Result is not null) Error("result cannot be used with seats: the votes are the result");
            if (stage.ProofKind == CatalogProofKinds.ReviewApproved) Error("proof_kind cannot be used with seats to ask for the approval again");
            if (stage.ForEach is not null) Error("for_each cannot be used with seats");
        }
    }

    private static IEnumerable<StageOutput> PassingVotes(CatalogStageSpec stage)
    {
        yield return StageOutputs.Of("result", VoteApproved);
        yield return StageOutputs.Of("votes", new JsonObject { ["approved"] = stage.Seats!.Count, ["rejected"] = 0, ["undecided"] = 0 });
    }
}
