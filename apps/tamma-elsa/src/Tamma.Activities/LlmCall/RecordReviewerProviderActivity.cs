using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.LlmCall;

/// <summary>
/// Records which provider ran a reviewer's llm-call against the provider that wrote the document.
/// Writes nothing for a call with no author provider (every non-review call, and a review of a
/// draft loaded on re-entry, whose author is not known). <c>providerChain</c> is the reviewer role's
/// resolved chain in the order it was tried from, not the list of providers actually called.
/// </summary>
[Activity(
    "Tamma.LlmCall",
    "Record Reviewer Provider",
    "Record which provider ran a reviewer's llm-call against the provider that wrote the document")]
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
        try
        {
            var author = AuthorProvider.Get(context);
            if (string.IsNullOrWhiteSpace(author)) return;

            var evt = Build(author, ProviderUsed.Get(context), ProviderChain.Get(context) ?? new List<string>(),
                TenantId.Get(context), IssueId.Get(context), Role.Get(context));
            if (evt.Status == "warning")
                context.GetService<ILogger<RecordReviewerProviderActivity>>()?.LogWarning(
                    "A review ran on the author's provider {Provider}: no other provider was in the reviewer's chain or every other one failed", author);
            TammaEventEmitter.Emit(context, this, null, evt);
        }
        catch (Exception ex)
        {
            // A record, never a reason to fail the review call.
            context.GetService<ILogger<RecordReviewerProviderActivity>>()?.LogWarning(ex, "The reviewer's provider was not recorded");
        }
    }

    /// <summary>The event for one reviewer call. Pure, for the tests.</summary>
    public static TammaEvent Build(string author, string? used, IReadOnlyList<string> chain, string? tenantId, string? issueId, string? role)
    {
        var same = !string.IsNullOrWhiteSpace(used) && string.Equals(used, author, StringComparison.OrdinalIgnoreCase);
        var failed = string.IsNullOrWhiteSpace(used);
        var independent = !failed && !same;
        var tags = new Dictionary<string, object?> { ["role"] = role };
        if (!string.IsNullOrWhiteSpace(issueId)) tags["issueId"] = issueId;
        if (Guid.TryParse(tenantId, out var t) && t != Guid.Empty) tags["tenantId"] = t.ToString("D");

        return new TammaEvent
        {
            EventType = ReviewerProviderEvents.Recorded,
            Status = failed ? "error" : same ? "warning" : "info",
            Data = new Dictionary<string, object?>
            {
                ["authorProvider"] = author,
                ["reviewerProvider"] = used ?? "",
                ["providerChain"] = chain.ToList(),
                ["independent"] = independent,
                ["sameProviderFallback"] = same,
                ["reviewFailed"] = failed,
                ["otherProviderInChain"] = chain.Any(p => !string.Equals(p, author, StringComparison.OrdinalIgnoreCase)),
            },
            Tags = tags,
        };
    }
}
