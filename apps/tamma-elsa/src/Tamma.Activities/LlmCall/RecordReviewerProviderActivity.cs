using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.LlmCall;

/// <summary>
/// Records which provider ran a reviewer's llm-call against the provider that wrote the document.
/// Writes nothing for a call with no author provider (every non-review call).
/// </summary>
public class RecordReviewerProviderActivity : CodeActivity
{
    public Input<string> AuthorProvider { get; set; } = new("");
    public Input<string> ProviderUsed { get; set; } = new("");
    public Input<List<string>> ProviderChain { get; set; } = new(new List<string>());
    public Input<string> TenantId { get; set; } = new("");
    public Input<string> IssueId { get; set; } = new("");
    public Input<string> Role { get; set; } = new("");

    protected override void Execute(ActivityExecutionContext context)
    {
        var author = AuthorProvider.Get(context);
        if (string.IsNullOrWhiteSpace(author)) return;

        var evt = Build(author, ProviderUsed.Get(context), ProviderChain.Get(context) ?? new List<string>(),
            TenantId.Get(context), IssueId.Get(context), Role.Get(context));
        if (evt.Status == "warning")
            context.GetService<ILogger<RecordReviewerProviderActivity>>()?.LogWarning(
                "A review ran on the author's provider {Provider}: no other provider was enabled or every other one failed", author);
        TammaEventEmitter.Emit(context, this, null, evt);
    }

    /// <summary>The event for one reviewer call. Pure, for the tests.</summary>
    public static TammaEvent Build(string author, string? used, IReadOnlyList<string> chain, string? tenantId, string? issueId, string? role)
    {
        var same = !string.IsNullOrWhiteSpace(used) && string.Equals(used, author, StringComparison.OrdinalIgnoreCase);
        var independent = !string.IsNullOrWhiteSpace(used) && !same;
        var tags = new Dictionary<string, object?> { ["role"] = role };
        if (!string.IsNullOrWhiteSpace(issueId)) tags["issueId"] = issueId;
        if (Guid.TryParse(tenantId, out var t) && t != Guid.Empty) tags["tenantId"] = t.ToString("D");

        return new TammaEvent
        {
            EventType = ReviewerProviderEvents.Recorded,
            Status = same ? "warning" : "info",
            Data = new Dictionary<string, object?>
            {
                ["authorProvider"] = author,
                ["reviewerProvider"] = used ?? "",
                ["providerChain"] = chain.ToList(),
                ["independent"] = independent,
                ["sameProviderFallback"] = same,
                ["otherProviderEnabled"] = chain.Any(p => !string.Equals(p, author, StringComparison.OrdinalIgnoreCase)),
            },
            Tags = tags,
        };
    }
}
