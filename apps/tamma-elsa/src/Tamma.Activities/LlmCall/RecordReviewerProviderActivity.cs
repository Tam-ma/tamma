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
    /// <summary>The model the reviewer's call ran on (port of Desktop #540: a weak one is never independence).</summary>
    public Input<string> ModelUsed { get; set; } = new("");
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
                TenantId.Get(context), IssueId.Get(context), Role.Get(context), ModelUsed.Get(context));
            if (evt.Data["weakModel"] is true)
                context.GetService<ILogger<RecordReviewerProviderActivity>>()?.LogWarning(
                    "A review ran on a weak model ({Model}): it is recorded as weak_fallback, not as independent", ModelUsed.Get(context));
            else if (evt.Status == "warning")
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
    public static TammaEvent Build(string author, string? used, IReadOnlyList<string> chain, string? tenantId, string? issueId, string? role,
        string? modelUsed = null)
    {
        var same = !string.IsNullOrWhiteSpace(used) && string.Equals(used, author, StringComparison.OrdinalIgnoreCase);
        var failed = string.IsNullOrWhiteSpace(used);
        // Port of Desktop #540: independence is never bought with a weak model. The check comes
        // before the provider comparison, so a weak model on another provider is not independent.
        // An unreported model on a local provider is weak too (fails closed).
        var weak = !failed && Tamma.Core.Providers.ModelStanding.IsWeak(used, modelUsed);
        var independent = !failed && !same && !weak;
        var independence = failed ? "review_failed" : weak ? "weak_fallback" : same ? "same_provider" : "cross_provider";
        var tags = new Dictionary<string, object?> { ["role"] = role };
        if (!string.IsNullOrWhiteSpace(issueId)) tags["issueId"] = issueId;
        if (Guid.TryParse(tenantId, out var t) && t != Guid.Empty) tags["tenantId"] = t.ToString("D");

        return new TammaEvent
        {
            EventType = ReviewerProviderEvents.Recorded,
            Status = failed ? "error" : same || weak ? "warning" : "info",
            Data = new Dictionary<string, object?>
            {
                ["authorProvider"] = author,
                ["reviewerProvider"] = used ?? "",
                ["reviewerModel"] = modelUsed ?? "",
                ["independence"] = independence,
                ["weakModel"] = weak,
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
