using System.Text.Json.Nodes;

namespace Tamma.Api.Services.Accounts;

/// <summary>
/// Removes personal fields (email, IP, user agent, name) from an event's
/// tags/data JSON. Ids stay; once the user row is erased they no longer
/// lead to a person.
/// </summary>
public static class EventPiiScrubber
{
    public static readonly IReadOnlySet<string> PersonalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "email", "actorEmail", "actorEmailSnapshot", "targetEmail", "userEmail", "invitedEmail",
        "ip", "actorIp", "clientIp", "ipAddress", "userAgent", "ua",
        "displayName", "userName", "actorName", "inviterName", "githubLogin", "githubId", "avatarUrl",
    };

    /// <summary>Returns the scrubbed JSON, or null when nothing changed.</summary>
    public static string? Scrub(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (System.Text.Json.JsonException) { return null; }
        if (node is null) return null;
        return Walk(node) ? node.ToJsonString() : null;
    }

    private static bool Walk(JsonNode node)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (PersonalKeys.Contains(key)) { obj.Remove(key); changed = true; }
                    else if (obj[key] is { } child) changed |= Walk(child);
                }
                break;
            case JsonArray arr:
                foreach (var child in arr)
                    if (child is not null) changed |= Walk(child);
                break;
        }
        return changed;
    }
}
