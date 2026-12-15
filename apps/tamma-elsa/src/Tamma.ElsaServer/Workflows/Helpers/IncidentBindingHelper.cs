using System.Text;
using Tamma.Core.Documents.Types;
using Tamma.Core.Incidents;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// Story 41-22 — pure helpers shared by the three incident stage bindings and the
/// <c>incident-response</c> run.
///
/// <para><b>Producer-scoped ids (the 41-9 D3 rule).</b> The latest-accepted read is keyed by
/// <c>(issueId, documentType)</c> with no producer filter. The incident's plan and postmortem share
/// their types (<c>plan</c>, <c>prose</c>) with other producers on the same issue, so each stage
/// keys its lifecycle on <c>{incidentId}#{scope}</c>.</para>
/// </summary>
public static class IncidentBindingHelper
{
    public const string DiagnosisScope = "incident-diagnosis";
    public const string PlanScope = "incident-response";
    public const string PostmortemScope = "postmortem";

    /// <summary>Story 41-22 (review M6) — how long each incident document waits for a decision
    /// before it escalates as <c>decision-expired</c> (24 hours). An incident never parks forever.</summary>
    public const int DefaultDecisionExpiryMinutes = 24 * 60;

    /// <summary>The caller's <c>decisionExpiryMinutes</c> if it is a positive whole number of
    /// minutes, else <see cref="DefaultDecisionExpiryMinutes"/>. Never "no limit".</summary>
    public static int ResolveDecisionExpiryMinutes(object? raw)
    {
        var text = raw?.ToString()?.Trim();
        return int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var m) && m > 0
            ? m : DefaultDecisionExpiryMinutes;
    }

    public static readonly string PostmortemKind = ProseKind.Postmortem.ToWire();
    public static readonly string PostmortemAudience = ProseAudience.Engineering.ToWire();

    /// <summary>
    /// The incident's base id. An explicit <c>incidentId</c> is kept as given: that is how a run
    /// resumes an incident (the run outputs its id). Otherwise every run is a new incident, keyed
    /// by <paramref name="runKey"/> (the run's instance id) under its anchor:
    /// <c>{anchor}#incident-{runKey}</c>, where the anchor is the <c>issueId</c>,
    /// <c>{repository}#{issueNumber}</c>, or <c>incident#{alertId}</c>; with no anchor,
    /// <c>incident#{runKey}</c>. So a second incident on the same repository, issue or alert never
    /// reuses the first one's accepted documents or rollback (review H2).
    /// </summary>
    public static string ResolveIncidentId(
        string? incidentId, string? issueId, string? repository, int issueNumber, string? alertId, string? runKey)
    {
        if (!string.IsNullOrWhiteSpace(incidentId)) return incidentId.Trim();
        var run = string.IsNullOrWhiteSpace(runKey) ? Guid.NewGuid().ToString("N") : runKey.Trim();
        string? anchor =
            !string.IsNullOrWhiteSpace(issueId) ? issueId.Trim()
            : issueNumber > 0 ? CreationBindingHelper.DeriveIssueId(repository, issueNumber)
            : !string.IsNullOrWhiteSpace(alertId) ? $"incident#{alertId.Trim()}"
            : null;
        return anchor is null ? $"incident#{run}" : $"{anchor}#incident-{run}";
    }

    /// <summary>The scoped lifecycle id of one stage.</summary>
    public static string StageIssueId(string incidentId, string scope) => CreationBindingHelper.ScopeIssueId(incidentId, scope);

    /// <summary>The response plan's context: the accepted diagnosis plus any extra findings.</summary>
    public static string BuildPlanContext(string? diagnosisJson, string? extraFindings)
        => Sections(("Accepted Diagnosis", diagnosisJson), ("Other Findings", extraFindings));

    /// <summary>The postmortem's findings: the accepted diagnosis, the accepted response plan, and
    /// what happened to the rollback.</summary>
    public static string BuildPostmortemFindings(string? diagnosisJson, string? planJson, string? rollbackSummary)
        => Sections(("Accepted Diagnosis", diagnosisJson), ("Accepted Response Plan", planJson), ("Rollback", rollbackSummary));

    /// <summary>One line for the postmortem about the rollback, from the run's disposition.</summary>
    public static string DescribeRollback(string? disposition, string? step) => disposition switch
    {
        null or "" or IncidentResponse.Disposition.None => "The response plan asked for no rollback.",
        IncidentResponse.Disposition.AlreadyRolledBack => "Production was already rolled back for this incident earlier.",
        "rolled_back" => $"Production was rolled back (plan step {step}).",
        _ => $"The rollback the plan asked for (step {step}) did not happen: {disposition}.",
    };

    public static string BuildFailureDetail(string stage, LifecycleBindingHelper.LifecycleExit exit)
        => string.IsNullOrWhiteSpace(exit.Outcome)
            ? $"Incident {stage} lifecycle exited '{exit.Status}' without acceptance."
            : $"Incident {stage} lifecycle exited '{exit.Status}' with outcome '{exit.Outcome}'.";

    private static string Sections(params (string Heading, string? Body)[] parts)
    {
        var sb = new StringBuilder();
        foreach (var (heading, body) in parts)
        {
            var text = Normalize(body);
            if (text.Length == 0) continue;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append("## ").Append(heading).Append('\n').Append(text);
        }
        return sb.ToString();
    }

    // The 39-14 read seam reports "not found" as the empty carrier "{}".
    private static string Normalize(string? json)
    {
        var trimmed = json?.Trim() ?? "";
        return trimmed is "" or "{}" or "[]" or "null" ? "" : trimmed;
    }
}
