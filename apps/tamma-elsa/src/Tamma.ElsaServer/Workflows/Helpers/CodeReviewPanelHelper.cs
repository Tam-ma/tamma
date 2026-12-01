using System.Text.Json;
using Tamma.Api.Services.Agents;
using Tamma.Core;
using Tamma.Core.Documents.Policy;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// The code review panel's roster. Pure (no Elsa runtime dependency).
///
/// <para>The roster comes from acceptance rules, as it does for document panels: a panel
/// selection's <c>panelRoles</c>, or a single-reviewer selection's one role. Each role's
/// review action comes from the diff-review map in <see cref="ReviewerSelectionHelper"/>,
/// so a step names roles, never providers. A role with no diff-review seat is a loud
/// error, not a silent drop.</para>
/// </summary>
public static class CodeReviewPanelHelper
{
    /// <summary>The default panel: tech lead, security, test coverage and architecture.</summary>
    public static readonly IReadOnlyList<AgentRole> DefaultRoster =
    [
        AgentRole.SeniorDeveloper,
        AgentRole.Security,
        AgentRole.Tester,
        AgentRole.Architect,
    ];

    /// <summary>One seat: the reviewer role and the action its review runs.</summary>
    public sealed record Seat(string Role, string Action);

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    /// <summary>The default panel rules. Every member must approve.</summary>
    public static string DefaultRulesJson()
    {
        var rules = (AcceptanceDefaults.Rules with
        {
            ReviewerSelection = new ReviewerSelection(
                Mode: ReviewerMode.Panel,
                ReviewerRole: null,
                PanelRoles: DefaultRoster.Select(r => r.ToWire()).ToArray(),
                Quorum: null,
                DecisionRule: ReviewDecisionRule.Unanimous),
        }).Validate();
        return AcceptanceRulesJson.Serialize(rules);
    }

    /// <summary>
    /// The seats for a panel run: the roster of <paramref name="rulesJson"/> (the default
    /// rules when empty), each role once, each with its diff-review action.
    /// </summary>
    /// <exception cref="TammaError">A roster role is unknown, has no diff-review seat, or the roster is empty.</exception>
    public static IReadOnlyList<Seat> ResolveSeats(string? rulesJson)
    {
        var roster = ReviewerSelectionHelper.ResolvePanelRoster(
            string.IsNullOrWhiteSpace(rulesJson) ? DefaultRulesJson() : rulesJson);

        var seats = new List<Seat>();
        foreach (var role in roster.Where(r => !string.IsNullOrWhiteSpace(r)))
        {
            var spec = ReviewerSelectionHelper.Resolve(role, null, ReviewerSelectionHelper.DiffSubjectKind, null);
            if (seats.All(s => s.Role != spec.Role.ToWire()))
                seats.Add(new Seat(spec.Role.ToWire(), spec.Action.ToWire()));
        }
        if (seats.Count == 0)
            throw new TammaError(
                ReviewerSelectionHelper.InvalidReviewerCode,
                "The code review panel rules name no reviewers.",
                new Dictionary<string, object?>(),
                retryable: false,
                severity: TammaErrorSeverity.High);
        return seats;
    }

    public static string SerializeSeats(IReadOnlyList<Seat> seats) => JsonSerializer.Serialize(seats, s_json);

    public static IReadOnlyList<Seat> ParseSeats(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<Seat>();
        try
        {
            return JsonSerializer.Deserialize<List<Seat>>(json, s_json) ?? new List<Seat>();
        }
        catch (JsonException)
        {
            return Array.Empty<Seat>();
        }
    }

    /// <summary>The seat at <paramref name="index"/>, or null past the end.</summary>
    public static Seat? SeatAt(string? seatsJson, int index)
    {
        var seats = ParseSeats(seatsJson);
        return index >= 0 && index < seats.Count ? seats[index] : null;
    }
}
