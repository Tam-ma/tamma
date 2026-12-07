using System.Text.Json;
using Tamma.Core.Release;

namespace Tamma.Activities.Release;

/// <summary>
/// The text the <c>release</c> workflow builds and reads: model replies, the agent's plan,
/// the PR body. No I/O, so it is unit-tested directly.
/// </summary>
public static class ReleaseFlowText
{
    /// <summary>The coding-agent task for the changelog and version-bump run.</summary>
    public const string AgentTask = "release";

    /// <summary>Commit subjects only ("- abc1234 feat: x"), one per line, for the prompts.</summary>
    public static string ChangeList(string? commitsJson)
    {
        var lines = new List<string>();
        foreach (var (sha, message) in ReadCommits(commitsJson))
        {
            var subject = message.Split('\n', 2)[0].Trim();
            var shortSha = sha.Length > 7 ? sha[..7] : sha;
            lines.Add($"- {shortSha} {subject}");
        }
        return string.Join('\n', lines);
    }

    /// <summary>The full commit messages, for the version rule.</summary>
    public static IReadOnlyList<string> CommitMessages(string? commitsJson)
        => ReadCommits(commitsJson).Select(c => c.Message).ToList();

    private static IEnumerable<(string Sha, string Message)> ReadCommits(string? commitsJson)
    {
        if (string.IsNullOrWhiteSpace(commitsJson)) yield break;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(commitsJson); }
        catch (JsonException) { yield break; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) yield break;
            foreach (var c in doc.RootElement.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                var sha = c.TryGetProperty("sha", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "" : "";
                var message = c.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
                yield return (sha, message);
            }
        }
    }

    /// <summary>The list of strings in a JSON array; anything unreadable is empty.</summary>
    public static IReadOnlyList<string> ReadStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json)?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                ?? (IReadOnlyList<string>)Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>The reply text of a finished <c>llm-call</c>, or null when the call failed.</summary>
    public static string? LlmReply(IDictionary<string, object>? result)
    {
        if (result is null) return null;
        var ok = result.TryGetValue("success", out var s) && s switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            _ => string.Equals(s?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
        };
        if (!ok || !result.TryGetValue("llmResponse", out var r) || r is null) return null;
        var text = r is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() : r.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>What the coding agent gets: the version to set, the notes for the changelog,
    /// and the repo's release config if it has one. The agent picks the files and tools.</summary>
    public static string AgentPlanJson(string version, string lastTag, string notes, string? releaseConfigJson)
    {
        object? config = null;
        if (!string.IsNullOrWhiteSpace(releaseConfigJson))
        {
            try { config = JsonSerializer.Deserialize<JsonElement>(releaseConfigJson); }
            catch (JsonException) { config = null; }
        }
        return JsonSerializer.Serialize(new
        {
            title = $"Release {version}",
            version,
            tag = "v" + version,
            previousTag = lastTag,
            releaseNotes = notes,
            releaseConfig = config,
            tasks = new[]
            {
                new
                {
                    id = "release",
                    title = $"Prepare release {version}",
                    description =
                        $"Set the project's version to {version} wherever this project keeps it, and add a {version} entry " +
                        "to the changelog this project keeps (create CHANGELOG.md if it has none), using the release notes. " +
                        "Use the project's own release tooling if it has some. Do not create the tag or the release: Tamma does that after the pull request merges.",
                },
            },
        });
    }

    /// <summary>The release pull request body: the notes, then how the release goes out.</summary>
    public static string PullRequestBody(string version, string lastTag, string notes)
        => $"## Release {version}\n\n"
           + (string.IsNullOrWhiteSpace(lastTag) ? "First release.\n\n" : $"Changes since {lastTag}.\n\n")
           + notes.Trim()
           + "\n\n---\nMerging this pull request releases v" + version
           + ": Tamma tags the merge commit, publishes the release, and starts the deployment. "
           + "Rejecting it closes the pull request and nothing is released.";
}
