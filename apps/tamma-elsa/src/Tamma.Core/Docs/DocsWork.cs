using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Api.Services.Agents;

namespace Tamma.Core.Docs;

/// <summary>
/// The pure rules of the <c>docs-task</c> workflow: which tech_writer action writes a docs
/// task, what happens after each review, which event a review records, and the issue that
/// is filed when docs are left undone. No I/O.
///
/// <para>Docs never block a merge. A docs task that does not end approved files an issue
/// and the cycle carries on.</para>
/// </summary>
public static class DocsWork
{
    /// <summary>Write the docs a planned <c>docs</c> task asks for, then review them.</summary>
    public const string ModeTask = "task";

    /// <summary>Check whether a code change needs docs; write them only when it does.</summary>
    public const string ModeImpact = "impact";

    /// <summary>One write, plus one revision after a review that asks for changes.</summary>
    public const int MaxWrites = 2;

    /// <summary>The issue label of a filed docs issue.</summary>
    public const string IssueLabel = "documentation";

    /// <summary>The tech_writer action for a task's <c>docType</c>:
    /// api → write-api-docs, runbook → write-runbook, anything else → write-user-docs.</summary>
    public static string WriteActionFor(string? docType)
        => (docType?.Trim().ToLowerInvariant()) switch
        {
            "api" => AgentAction.WriteApiDocs.ToWire(),
            "runbook" => AgentAction.WriteRunbook.ToWire(),
            _ => AgentAction.WriteUserDocs.ToWire(),
        };

    /// <summary>The <c>docType</c> of a serialized task slice, or null.</summary>
    public static string? ReadDocType(string? taskJson)
    {
        if (string.IsNullOrWhiteSpace(taskJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(taskJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("docType", out var v)
                   && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The task id of a serialized task slice, or null.</summary>
    public static string? ReadTaskId(string? taskJson)
    {
        if (string.IsNullOrWhiteSpace(taskJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(taskJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("id", out var v)
                   && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The plan slice the writer runs on: the task (or, for an impact check, a generated
    /// docs task), plus the reviewer's notes when this is a revision. The writer puts docs
    /// where the project already keeps them.
    /// </summary>
    public static string WritePlanJson(string? mode, string? taskJson, string? reviewNotes)
    {
        JsonObject task;
        try
        {
            task = JsonNode.Parse(string.IsNullOrWhiteSpace(taskJson) ? "{}" : taskJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            task = new JsonObject();
        }

        task["kind"] = "docs";
        if (task["id"] is null) task["id"] = mode == ModeImpact ? "docs-impact" : "docs";
        if (task["description"] is null)
            task["description"] = "Update the project's documentation for the changes on this branch.";
        task["where"] = "Put the docs where this project already keeps them. Do not change code.";
        if (!string.IsNullOrWhiteSpace(reviewNotes))
            task["reviewNotes"] = reviewNotes.Trim();
        return task.ToJsonString();
    }

    /// <summary>The reviewer's verdict: approve, changes, or none (no usable verdict).</summary>
    public static string ReadVerdict(bool runSucceeded, string? decision)
    {
        if (!runSucceeded) return Verdict.None;
        return decision?.Trim().ToLowerInvariant() switch
        {
            "approve" => Verdict.Approve,
            "request_changes" => Verdict.Changes,
            _ => Verdict.None,
        };
    }

    /// <summary>
    /// What happens after a review. <paramref name="writes"/> is the number of writes done
    /// so far.
    /// <list type="bullet">
    ///   <item>approve → approved, or not-needed when nothing was written (impact check).</item>
    ///   <item>changes → write again while under <see cref="MaxWrites"/>, then needs-human.</item>
    ///   <item>no verdict → failed.</item>
    /// </list>
    /// </summary>
    public static string Next(int writes, string verdict) => verdict switch
    {
        Verdict.Approve => writes == 0 ? Step.NotNeeded : Step.Approved,
        Verdict.Changes => writes < MaxWrites ? Step.Write : Step.NeedsHuman,
        _ => Step.Failed,
    };

    /// <summary>The first step: an impact check reviews first; a docs task writes first.</summary>
    public static string FirstStep(string? mode) => mode == ModeImpact ? Step.Review : Step.Write;

    /// <summary>The event a review records. The first review of an impact check is the
    /// impact check itself.</summary>
    public static string ReviewEventType(string? mode, int writes, string verdict)
    {
        if (mode == ModeImpact && writes == 0)
            return verdict == Verdict.None ? DocsEvents.ImpactUnknown : DocsEvents.ImpactChecked;
        return verdict switch
        {
            Verdict.Approve => DocsEvents.ReviewApproved,
            Verdict.Changes => DocsEvents.ReviewChangesRequested,
            _ => DocsEvents.ReviewFailed,
        };
    }

    /// <summary>The reviewer's notes handed to the next write: the summary and each finding.</summary>
    public static string ReviewNotes(string? summary, string? commentsJson)
    {
        var notes = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(summary)) notes.AppendLine(summary.Trim());
        if (!string.IsNullOrWhiteSpace(commentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(commentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in doc.RootElement.EnumerateArray())
                    {
                        var file = Str(c, "path") ?? Str(c, "file");
                        var body = Str(c, "comment") ?? Str(c, "body") ?? Str(c, "issue");
                        if (string.IsNullOrWhiteSpace(body)) continue;
                        notes.AppendLine(string.IsNullOrWhiteSpace(file) ? $"- {body}" : $"- {file}: {body}");
                    }
                }
            }
            catch (JsonException)
            {
                // Unreadable findings: the summary is enough.
            }
        }
        const int max = 8_000;
        var text = notes.ToString().Trim();
        return text.Length <= max ? text : text[..max] + "\n[notes truncated]";
    }

    /// <summary>The title of the issue filed when docs are left undone. One per work item.</summary>
    public static string IssueTitle(int issueNumber)
        => $"Docs update needed for #{issueNumber}";

    /// <summary>The issue drafted when docs are left undone (create-issues input).</summary>
    public static string IssueDraftJson(int issueNumber, int prNumber, string? prUrl, string? status, string? detail, string? reviewNotes)
    {
        var body = new StringBuilder();
        body.AppendLine($"Tamma did not finish the docs for #{issueNumber}.");
        if (prNumber > 0)
            body.AppendLine($"\nPull request: #{prNumber}{(string.IsNullOrWhiteSpace(prUrl) ? "" : $" ({prUrl})")}");
        body.AppendLine($"\n**Result:** {status}");
        if (!string.IsNullOrWhiteSpace(detail)) body.AppendLine($"\n{detail.Trim()}");
        if (!string.IsNullOrWhiteSpace(reviewNotes)) body.AppendLine($"\n**Reviewer notes:**\n{reviewNotes.Trim()}");
        body.AppendLine("\nThe pull request was not held back for docs. Update them here.");
        return JsonSerializer.Serialize(new[]
        {
            new { title = IssueTitle(issueNumber), body = body.ToString(), labels = new[] { IssueLabel } },
        });
    }

    /// <summary>True for a status that leaves docs undone, so an issue is filed.</summary>
    public static bool NeedsIssue(string? status) => status is Status.NeedsHuman or Status.Failed;

    /// <summary>A string property, matched without regard to case (the run's review comments
    /// arrive as <c>File</c> / <c>Comment</c>).</summary>
    private static string? Str(JsonElement e, string key)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        return null;
    }

    /// <summary>The pull request comment posted whenever docs are left undone.</summary>
    public static string UndoneComment(string? status, string? detail, int docsIssue)
    {
        var text = new StringBuilder();
        text.AppendLine($"📝 Tamma did not finish the docs for this change ({status}).");
        if (!string.IsNullOrWhiteSpace(detail)) text.AppendLine($"\n{detail.Trim()}");
        text.AppendLine(docsIssue > 0
            ? $"\nThe docs are tracked in #{docsIssue}. This does not block the merge."
            : "\nTamma could not file a docs issue. A person needs to update the docs. This does not block the merge.");
        return text.ToString();
    }

    /// <summary>Reviewer verdicts.</summary>
    public static class Verdict
    {
        public const string Approve = "approve";
        public const string Changes = "changes";
        public const string None = "none";
    }

    /// <summary>The step after a review.</summary>
    public static class Step
    {
        public const string Write = "Write";
        public const string Review = "Review";
        public const string Approved = "Approved";
        public const string NotNeeded = "NotNeeded";
        public const string NeedsHuman = "NeedsHuman";
        public const string Failed = "Failed";
    }

    /// <summary>The <c>status</c> output of docs-task.</summary>
    public static class Status
    {
        public const string Approved = "approved";
        public const string NotNeeded = "not-needed";
        public const string NeedsHuman = "needs-human";
        public const string Failed = "failed";
    }
}

/// <summary>The <c>DOCS.*</c> DCB events of the docs-task workflow.</summary>
public static class DocsEvents
{
    public const string TaskStarted = "DOCS.TASK.STARTED";
    public const string WrittenSuccess = "DOCS.WRITTEN.SUCCESS";
    public const string WrittenFailed = "DOCS.WRITTEN.FAILED";
    public const string ReviewApproved = "DOCS.REVIEW.APPROVED";
    public const string ReviewChangesRequested = "DOCS.REVIEW.CHANGES_REQUESTED";
    public const string ReviewFailed = "DOCS.REVIEW.FAILED";
    public const string ImpactChecked = "DOCS.IMPACT.CHECKED";
    public const string ImpactUnknown = "DOCS.IMPACT.UNKNOWN";
    public const string IssueFiled = "DOCS.ISSUE.FILED";
    public const string IssueFailed = "DOCS.ISSUE.FAILED";
    public const string TaskCompleted = "DOCS.TASK.COMPLETED";

    /// <summary>True for an event that records a failure.</summary>
    public static bool IsFailure(string? type)
        => type is WrittenFailed or ReviewFailed or ImpactUnknown or IssueFailed;
}
