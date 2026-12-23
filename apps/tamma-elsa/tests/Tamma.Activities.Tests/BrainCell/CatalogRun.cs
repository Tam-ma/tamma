using System.Text.Json;
using FluentAssertions;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Drives a made-up flow through the policy. Every state is saved and read back, as a restart would.</summary>
internal static class CatalogRun
{
    internal static readonly string HashA = new('a', 64);
    internal static readonly string HashB = new('b', 64);

    internal static IReadOnlyList<string> Problems(string top, params string[] stages) => CatalogFlowPolicy.ValidateSpec(Flow(top, stages));
    internal static void Accepted(string top, params string[] stages) => Problems(top, stages).Should().BeEmpty();
    internal static void Refused(string because, string top, params string[] stages) => Problems(top, stages).Should().Contain(e => e.Contains(because));

    internal static Dictionary<string, string> Map(params (string Key, string Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    internal static CatalogFlowState Begin(IReadOnlyDictionary<string, string>? inputs, string top, params string[] stages)
        => Stored(CatalogFlowPolicy.Initial("sample", Flow(top, stages), inputs: inputs));

    internal static CatalogFlowState Stored(CatalogFlowState s)
    {
        var json = CatalogFlowPolicy.Serialize(s);
        var read = CatalogFlowPolicy.Deserialize(json);
        CatalogFlowPolicy.Serialize(read).Should().Be(json);
        return read with { JustSkipped = s.JustSkipped };
    }

    /// <summary>Sends a receipt; <paramref name="report"/> is the JSON of its report.</summary>
    internal static CatalogFlowState Send(
        CatalogFlowState s, ReceiptStatus status = ReceiptStatus.Succeeded, string? result = null, string? report = null,
        Dictionary<string, string>? hashes = null, ActionOutcome? action = null, BrainRole? role = BrainRole.Developer)
    {
        var receipt = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt
        {
            Status = status, ExecutedRole = role, Result = result, Hashes = hashes, ActionOutcome = action,
            Report = report is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(report),
        });
        return Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForReceipt(receipt), receipt));
    }

    internal static CatalogFlowState Fail(CatalogFlowState s) => Send(s, ReceiptStatus.Failed);
    internal static CatalogFlowState Answer(CatalogFlowState s, string choice) => Stored(CatalogFlowPolicy.ApplyHumanResponse(s, false, choice, DesktopLoopSettle.ByPerson));

    internal static void Ended(CatalogFlowState s, string kind, string? reason)
    {
        s.IsTerminal.Should().BeTrue($"the run is at '{s.CurrentStageId}'");
        (s.TerminalKind, s.ReasonCode).Should().Be((kind, reason));
    }
}
