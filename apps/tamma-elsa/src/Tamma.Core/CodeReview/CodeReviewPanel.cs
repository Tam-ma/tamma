using System.Globalization;
using System.Text;
using System.Text.Json;
using Tamma.Core.Text;

namespace Tamma.Core.CodeReview;

/// <summary>One panel member's result: a read-only review run of the PR diff.</summary>
/// <param name="Role">Agent role wire (<c>security</c>).</param>
/// <param name="Action">Agent action wire (<c>code-review-security</c>).</param>
/// <param name="Decision"><c>approve</c>, <c>request_changes</c>, or null when the run gave no verdict.</param>
/// <param name="Summary">The reviewer's summary.</param>
/// <param name="CommentsJson">JSON array of <c>{file,line,comment,severity}</c>.</param>
/// <param name="Error">Why there is no usable verdict (null when there is one).</param>
/// <param name="CommitSha">The commit the run reviewed (null when it gave no verdict).</param>
public sealed record PanelMemberResult(
    string Role, string Action, string? Decision, string? Summary, string? CommentsJson, string? Error,
    string? CommitSha = null);

/// <summary>One finding, with the reviewer that raised it.</summary>
public sealed record PanelFinding(string Role, string File, int? Line, string Comment, string Severity);

/// <summary>A finding that can be anchored to a line of the diff.</summary>
public sealed record PanelInlineComment(string Path, int Line, string Body);

/// <summary>The panel's result.</summary>
public sealed record PanelVerdict(string Decision, string Detail);

/// <summary>
/// The code review panel's rules. Pure: no Elsa, no I/O.
///
/// <para>Aggregation: any <c>request_changes</c> is <c>request_changes</c>. Otherwise a
/// member that is missing, failed, or gave anything but an exact <c>approve</c> makes the
/// panel <c>unreadable</c> (fail closed). Only a full roster of approvals is
/// <c>approve</c>.</para>
/// </summary>
public static class CodeReviewPanel
{
    public const string Approve = "approve";
    public const string RequestChanges = "request_changes";

    /// <summary>The panel has no usable result. Never treated as an approval.</summary>
    public const string Unreadable = "unreadable";

    /// <summary>The platform cannot run a read-only review; the panel did not run.</summary>
    public const string Skipped = "skipped";

    /// <summary>
    /// The base branch's Tamma runner is too old to review. Not an error and not a verdict:
    /// a person upgrades the runner. See <see cref="RunnerOutdatedCode"/>.
    /// </summary>
    public const string RunnerOutdated = "runner_outdated";

    /// <summary>The dispatch failure code the API answers for a runner that is too old.</summary>
    public const string RunnerOutdatedCode = "RUNNER_OUTDATED";

    /// <summary>What a person is told when the runner is too old for the two gates.</summary>
    public const string RunnerUpgradeNote =
        "Upgrade the Tamma runner to 1.28.0 to enable code review and security scan. " +
        "Upgrade it with `POST /api/v1/repos/{owner}/{repo}/runner/install` (body `{\"upgrade\": true}`), " +
        "or run `install-runner.sh --upgrade` from a Tamma checkout, then merge the pull request it opens into the base branch. " +
        "Tamma cannot do the next step for you: a person merges the default branch into each work branch that is still open, so it gets the new workflow file.";

    /// <summary>The one commit the members with a verdict reviewed: null, a sha, or <see cref="JudgedHead.Mixed"/>.</summary>
    public static string? JudgedCommit(IReadOnlyList<PanelMemberResult> members)
        => JudgedHead.CommonCommit(members.Where(m => string.IsNullOrWhiteSpace(m.Error) && m.Decision is not null).Select(m => m.CommitSha));

    /// <summary>Line-anchored comments posted per panel run. The summary lists every finding.</summary>
    public const int MaxInlineComments = 30;

    /// <summary>Findings listed in the summary comment before it is cut.</summary>
    public const int MaxSummaryFindings = 100;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    /// <summary>Agent session id of one member's review run. Not a task session id.</summary>
    public static string SessionId(int issueNumber, string role, int round = 0)
        => string.Create(CultureInfo.InvariantCulture, $"adl-{issueNumber}-review-{role}-{round}");

    public static PanelVerdict Aggregate(IReadOnlyList<string> roster, IReadOnlyList<PanelMemberResult> members)
    {
        if (roster.Count == 0)
            return new PanelVerdict(Unreadable, "the panel has no reviewers");

        var requested = members.Where(m => m.Decision == RequestChanges && string.IsNullOrWhiteSpace(m.Error))
            .Select(m => m.Role).Distinct(StringComparer.Ordinal).ToList();
        if (requested.Count > 0)
            return new PanelVerdict(RequestChanges, $"changes requested by {string.Join(", ", requested)}");

        var problems = new List<string>();
        foreach (var role in roster)
        {
            var member = members.LastOrDefault(m => string.Equals(m.Role, role, StringComparison.Ordinal));
            if (member is null)
                problems.Add($"{role}: no review ran");
            else if (!string.IsNullOrWhiteSpace(member.Error))
                problems.Add($"{role}: {member.Error}");
            else if (member.Decision != Approve)
                problems.Add($"{role}: no verdict");
        }
        return problems.Count > 0
            ? new PanelVerdict(Unreadable, string.Join("; ", problems))
            : new PanelVerdict(Approve, $"approved by {string.Join(", ", roster)}");
    }

    public static string SerializeMembers(IReadOnlyList<PanelMemberResult> members)
        => JsonSerializer.Serialize(members, s_json);

    public static IReadOnlyList<PanelMemberResult> ParseMembers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<PanelMemberResult>();
        try
        {
            return JsonSerializer.Deserialize<List<PanelMemberResult>>(json, s_json) ?? new List<PanelMemberResult>();
        }
        catch (JsonException)
        {
            return Array.Empty<PanelMemberResult>();
        }
    }

    public static string AppendMember(string? membersJson, PanelMemberResult member)
        => SerializeMembers(ParseMembers(membersJson).Append(member).ToList());

    /// <summary>Every finding of every member. Unreadable comment JSON yields none for that member.</summary>
    public static IReadOnlyList<PanelFinding> Findings(IReadOnlyList<PanelMemberResult> members)
    {
        var findings = new List<PanelFinding>();
        foreach (var member in members)
        {
            if (string.IsNullOrWhiteSpace(member.CommentsJson)) continue;
            try
            {
                using var doc = JsonDocument.Parse(member.CommentsJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var c in doc.RootElement.EnumerateArray())
                {
                    if (c.ValueKind != JsonValueKind.Object) continue;
                    var comment = Text(c, "comment");
                    if (string.IsNullOrWhiteSpace(comment)) continue;
                    findings.Add(new PanelFinding(
                        member.Role, Text(c, "file") ?? "", Number(c, "line"), comment,
                        (Text(c, "severity") ?? "minor").ToLowerInvariant()));
                }
            }
            catch (JsonException)
            {
                // No findings from this member; its verdict still counts.
            }
        }
        return findings;
    }

    public static IReadOnlyList<PanelInlineComment> InlineComments(IReadOnlyList<PanelMemberResult> members)
        => Findings(members)
            .Where(f => !string.IsNullOrWhiteSpace(f.File) && f.Line is > 0)
            .Take(MaxInlineComments)
            .Select(f => new PanelInlineComment(f.File, f.Line!.Value,
                $"**{PostedText.Escape(f.Role)}** ({PostedText.Escape(f.Severity)}): {PostedText.Escape(f.Comment)}"))
            .ToList();

    public static string SerializeInlineComments(IReadOnlyList<PanelInlineComment> comments)
        => JsonSerializer.Serialize(comments, s_json);

    public static IReadOnlyList<PanelInlineComment> ParseInlineComments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<PanelInlineComment>();
        try
        {
            return JsonSerializer.Deserialize<List<PanelInlineComment>>(json, s_json) ?? new List<PanelInlineComment>();
        }
        catch (JsonException)
        {
            return Array.Empty<PanelInlineComment>();
        }
    }

    /// <summary>The PR comment that carries the whole panel result: one row per member, then every finding.</summary>
    public static string BuildSummaryComment(PanelVerdict verdict, IReadOnlyList<PanelMemberResult> members)
    {
        var heading = verdict.Decision switch
        {
            Approve => "approved",
            RequestChanges => "changes requested",
            _ => "no usable result",
        };
        var sb = new StringBuilder();
        sb.Append("## Tamma code review panel: ").AppendLine(heading).AppendLine();
        sb.AppendLine("| Reviewer | Lens | Verdict |").AppendLine("|---|---|---|");
        foreach (var m in members)
        {
            var result = !string.IsNullOrWhiteSpace(m.Error) ? $"no verdict ({OneLine(m.Error)})"
                : m.Decision == Approve ? "approve"
                : m.Decision == RequestChanges ? "request changes"
                : "no verdict";
            sb.Append("| ").Append(OneLine(m.Role)).Append(" | ").Append(OneLine(m.Action)).Append(" | ").Append(result).AppendLine(" |");
        }

        foreach (var m in members.Where(m => !string.IsNullOrWhiteSpace(m.Summary) && string.IsNullOrWhiteSpace(m.Error)))
            sb.AppendLine().Append("**").Append(OneLine(m.Role)).Append(":** ").AppendLine(OneLine(m.Summary));

        var findings = Findings(members);
        if (findings.Count > 0)
        {
            sb.AppendLine().AppendLine("### Findings").AppendLine();
            foreach (var f in findings.Take(MaxSummaryFindings))
            {
                var where = string.IsNullOrWhiteSpace(f.File) ? "general"
                    : f.Line is > 0 ? $"`{Code(f.File)}:{f.Line}`" : $"`{Code(f.File)}`";
                sb.Append("- **").Append(OneLine(f.Severity)).Append("** (").Append(OneLine(f.Role)).Append(") ").Append(where)
                    .Append(": ").AppendLine(OneLine(f.Comment));
            }
            if (findings.Count > MaxSummaryFindings)
                sb.AppendLine().Append(findings.Count - MaxSummaryFindings).AppendLine(" more findings are not listed.");
        }

        if (verdict.Decision == Unreadable)
            sb.AppendLine().Append("The panel did not finish: ").Append(OneLine(verdict.Detail))
                .AppendLine(". This is not an approval.");
        return sb.ToString();
    }

    /// <summary>Reviewer text is untrusted: no mentions, no HTML, one line.</summary>
    private static string OneLine(string? text) => PostedText.OneLine(text);

    /// <summary>A path inside a code span: a backtick would end the span.</summary>
    private static string Code(string? text)
        => (text ?? "").Replace("`", "'", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static JsonElement? Property(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    private static string? Text(JsonElement obj, string name)
        => Property(obj, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static int? Number(JsonElement obj, string name)
        => Property(obj, name) switch
        {
            { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out var n) => n,
            { ValueKind: JsonValueKind.String } v when int.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };
}
