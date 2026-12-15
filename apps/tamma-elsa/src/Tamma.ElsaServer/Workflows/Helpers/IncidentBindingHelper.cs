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

    public static readonly string PostmortemKind = ProseKind.Postmortem.ToWire();
    public static readonly string PostmortemAudience = ProseAudience.Engineering.ToWire();

    /// <summary>
    /// The incident's base id: an explicit <c>incidentId</c>, else an explicit <c>issueId</c>, else
    /// <c>{repository}#{issueNumber}</c> for an issue-anchored incident, else
    /// <c>incident#{alertId}</c> for one raised from an alert.
    /// </summary>
    public static string ResolveIncidentId(string? incidentId, string? issueId, string? repository, int issueNumber, string? alertId)
    {
        if (!string.IsNullOrWhiteSpace(incidentId)) return incidentId.Trim();
        if (!string.IsNullOrWhiteSpace(issueId)) return issueId.Trim();
        if (issueNumber > 0 || string.IsNullOrWhiteSpace(alertId))
            return CreationBindingHelper.DeriveIssueId(repository, issueNumber);
        return $"incident#{alertId.Trim()}";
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
