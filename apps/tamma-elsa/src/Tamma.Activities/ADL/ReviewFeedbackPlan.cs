using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.ADL;

/// <summary>
/// The pure parts of <c>pr-review-feedback</c>: read senior_developer/triage-pr's per-thread
/// decisions, build the fix list for the coding agent, and write the reply for each thread.
/// No I/O, so every rule is unit-tested directly.
/// </summary>
public static class ReviewFeedbackPlan
{
    public const string Fix = "fix";
    public const string Answer = "answer";
    public const string Decline = "decline";
    public const string NeedsHuman = "needs-human";

    /// <summary>How the fix run went for this round.</summary>
    public static class FixOutcomes
    {
        /// <summary>No thread needed a fix.</summary>
        public const string None = "none";
        /// <summary>Fixes were pushed and CI and the review gates passed.</summary>
        public const string Fixed = "fixed";
        /// <summary>The agent run failed, timed out or changed nothing.</summary>
        public const string Failed = "failed";
        /// <summary>Fixes were pushed but CI or a review gate did not pass.</summary>
        public const string GateFailed = "gate_failed";
    }

    public sealed record ThreadDecision(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("decision")] string Decision,
        [property: JsonPropertyName("reply")] string Reply);

    public sealed record ThreadReply(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("body")] string Body,
        [property: JsonPropertyName("resolve")] bool Resolve);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static IReadOnlyList<ReviewThreadDto> ReadThreads(string? threadsJson)
    {
        if (string.IsNullOrWhiteSpace(threadsJson)) return Array.Empty<ReviewThreadDto>();
        try { return JsonSerializer.Deserialize<List<ReviewThreadDto>>(threadsJson, Json) ?? new(); }
        catch (JsonException) { return Array.Empty<ReviewThreadDto>(); }
    }

    public static IReadOnlyList<ThreadDecision> ReadDecisions(string? decisionsJson)
    {
        if (string.IsNullOrWhiteSpace(decisionsJson)) return Array.Empty<ThreadDecision>();
        try { return JsonSerializer.Deserialize<List<ThreadDecision>>(decisionsJson, Json) ?? new(); }
        catch (JsonException) { return Array.Empty<ThreadDecision>(); }
    }

    /// <summary>The threads as the triage prompt sees them: id, file, line, who wrote what.</summary>
    public static string ForPrompt(string? threadsJson)
        => JsonSerializer.Serialize(ReadThreads(threadsJson).Select(t => new
        {
            threadId = t.Id,
            path = t.Path,
            line = t.Line,
            fromBot = t.IsBot,
            comments = t.Comments.Select(c => new { author = c.Author, body = c.Body }),
        }));

    /// <summary>
    /// One decision per thread, in thread order. A thread the model skipped, an unknown
    /// decision, or an unreadable response becomes <see cref="NeedsHuman"/> (fail closed).
    /// </summary>
    public static IReadOnlyList<ThreadDecision> ParseTriage(string? llmResponse, string? threadsJson)
    {
        var parsed = new Dictionary<string, ThreadDecision>(StringComparer.Ordinal);
        foreach (var d in ReadModelDecisions(llmResponse))
            if (!string.IsNullOrWhiteSpace(d.ThreadId) && !parsed.ContainsKey(d.ThreadId))
                parsed[d.ThreadId] = d;

        return ReadThreads(threadsJson).Select(t =>
        {
            if (parsed.TryGetValue(t.Id, out var d)
                && d.Decision is Fix or Answer or Decline or NeedsHuman
                && (d.Decision == Fix || !string.IsNullOrWhiteSpace(d.Reply)))
                return d with { Reply = d.Reply?.Trim() ?? "" };
            return new ThreadDecision(t.Id, NeedsHuman, "Tamma could not decide how to handle this comment.");
        }).ToList();
    }

    private static IEnumerable<ThreadDecision> ReadModelDecisions(string? response)
    {
        var json = ExtractJsonObject(response);
        if (json is null) yield break;
        JsonElement threads;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("threads", out var t) || t.ValueKind != JsonValueKind.Array) yield break;
            threads = t.Clone();
        }
        catch (JsonException) { yield break; }

        foreach (var el in threads.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            yield return new ThreadDecision(
                Str(el, "threadId") ?? "",
                (Str(el, "decision") ?? "").Trim().ToLowerInvariant(),
                Str(el, "reply") ?? "");
        }
    }

    /// <summary>The fix list for the coding agent, grouped by file.</summary>
    public static string BuildFixPlanJson(string? threadsJson, string? decisionsJson, int prNumber)
    {
        var fixes = ReadDecisions(decisionsJson).Where(d => d.Decision == Fix).ToDictionary(d => d.ThreadId, StringComparer.Ordinal);
        var files = ReadThreads(threadsJson)
            .Where(t => fixes.ContainsKey(t.Id))
            .GroupBy(t => t.Path ?? "")
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new
            {
                path = g.Key,
                threads = g.Select(t => new
                {
                    threadId = t.Id,
                    line = t.Line,
                    comments = t.Comments.Select(c => new { author = c.Author, body = c.Body }),
                    note = fixes[t.Id].Reply,
                }),
            });
        return JsonSerializer.Serialize(new
        {
            task = "review-fix",
            prNumber,
            instructions = "Address every review thread below. Change only what the comments ask for. Run the tests.",
            files,
        });
    }

    public static bool HasFixes(string? decisionsJson) => ReadDecisions(decisionsJson).Any(d => d.Decision == Fix);

    /// <summary>
    /// True when a person must look: a thread was marked needs-human, or fixes were needed
    /// and did not land cleanly.
    /// </summary>
    public static bool NeedsPerson(string? decisionsJson, string fixOutcome)
    {
        var decisions = ReadDecisions(decisionsJson);
        return decisions.Any(d => d.Decision == NeedsHuman)
            || (decisions.Any(d => d.Decision == Fix) && fixOutcome is FixOutcomes.Failed or FixOutcomes.GateFailed);
    }

    /// <summary>
    /// The reply for each thread. Only bot threads that were fixed are resolved; people
    /// resolve their own threads.
    /// </summary>
    public static IReadOnlyList<ThreadReply> BuildReplies(
        string? threadsJson, string? decisionsJson, string fixOutcome, string? commitSha, string? fixError)
    {
        var threads = ReadThreads(threadsJson).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var sha = string.IsNullOrWhiteSpace(commitSha) ? "the latest commit" : commitSha.Length > 7 ? commitSha[..7] : commitSha;
        var replies = new List<ThreadReply>();
        foreach (var d in ReadDecisions(decisionsJson))
        {
            if (!threads.TryGetValue(d.ThreadId, out var thread)) continue;
            var note = string.IsNullOrWhiteSpace(d.Reply) ? "" : $"\n\n{d.Reply}";
            switch (d.Decision)
            {
                case Fix when fixOutcome == FixOutcomes.Fixed:
                    replies.Add(new(d.ThreadId, $"Fixed in {sha}.{note}", Resolve: thread.IsBot));
                    break;
                case Fix when fixOutcome == FixOutcomes.GateFailed:
                    replies.Add(new(d.ThreadId,
                        $"A fix was pushed in {sha}, but CI or a review gate did not pass afterwards. A person needs to look.{note}", false));
                    break;
                case Fix:
                    var why = string.IsNullOrWhiteSpace(fixError) ? "" : $" ({fixError.Trim()})";
                    replies.Add(new(d.ThreadId, $"Tamma could not apply this fix{why}. A person needs to look.", false));
                    break;
                case Answer:
                    replies.Add(new(d.ThreadId, d.Reply, false));
                    break;
                case Decline:
                    replies.Add(new(d.ThreadId, $"Not changing this: {d.Reply}", false));
                    break;
                default:
                    replies.Add(new(d.ThreadId, $"This needs a person to decide. {d.Reply}".TrimEnd(), false));
                    break;
            }
        }
        return replies;
    }

    /// <summary>Counts per decision, for the CLASSIFIED event.</summary>
    public static IDictionary<string, object?> Counts(string? decisionsJson)
    {
        var d = ReadDecisions(decisionsJson);
        return new Dictionary<string, object?>
        {
            ["threads"] = d.Count,
            ["fix"] = d.Count(x => x.Decision == Fix),
            ["answer"] = d.Count(x => x.Decision == Answer),
            ["decline"] = d.Count(x => x.Decision == Decline),
            ["human"] = d.Count(x => x.Decision == NeedsHuman),
        };
    }

    private static string? ExtractJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
