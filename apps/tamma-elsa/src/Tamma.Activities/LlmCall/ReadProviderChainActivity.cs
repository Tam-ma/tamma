using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.LlmCall;

/// <summary>The API's answer to "which providers, in what order, for this step".</summary>
public sealed record ProviderChainSelection(
    string? Role,
    string? Action,
    string? Source,
    string? RequiredTier,
    List<string>? Providers,
    List<ProviderChainSelectionEntry>? Entries);

public sealed record ProviderChainSelectionEntry(string Provider, string? Model, string? Health, string? Rationale);

/// <summary>
/// Story 2-12 (#135) — reads the step's provider order from the API (tenant chain, then the
/// tenant's agent for the role, then a fit/cost ranking) and records the choice and its
/// reasons as a <c>PROVIDER.SELECTION.RANKED</c> event. Skipped when the caller passed its own
/// chain. Any failure leaves the result null and <c>llm-call</c> keeps its configured chain.
/// </summary>
[Activity(
    "Tamma.LlmCall",
    "Read Provider Chain",
    "Read the ranked provider order for this role and action from the API")]
public class ReadProviderChainActivity : CodeActivity
{
    public const string SelectionEventType = "PROVIDER.SELECTION.RANKED";

    public Input<string> Role { get; set; } = new("");
    public Input<string> Action { get; set; } = new("");
    public Input<string> TenantId { get; set; } = new("");

    /// <summary>True when the caller supplied a chain: nothing to read.</summary>
    public Input<bool> CallerChainGiven { get; set; } = new(false);

    public Output<List<string>?> Result { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        List<string>? providers = null;
        if (!CallerChainGiven.Get(context))
        {
            var logger = context.GetService<ILogger<ReadProviderChainActivity>>();
            try
            {
                var api = context.GetService<TammaApiClient>();
                var selection = api is null
                    ? null
                    : await api.GetProviderChainAsync(TenantId.Get(context), Role.Get(context), Action.Get(context), context.CancellationToken)
                        .ConfigureAwait(false);
                if (selection?.Providers is { Count: > 0 } list)
                {
                    providers = list.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
                    TammaEventEmitter.Emit(context, this, logger, BuildEvent(selection, TenantId.Get(context)));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning(ex, "The ranked provider chain could not be read; the configured chain is used");
                providers = null;
            }
        }
        context.Set(Result, providers);
    }

    public static TammaEvent BuildEvent(ProviderChainSelection selection, string? tenantId)
    {
        var tags = new Dictionary<string, object?>
        {
            ["role"] = selection.Role,
            ["action"] = selection.Action,
            ["source"] = selection.Source,
        };
        if (!string.IsNullOrWhiteSpace(tenantId)) tags["tenantId"] = tenantId;
        if (selection.Providers is { Count: > 0 } p) tags["provider"] = p[0];

        return new TammaEvent
        {
            EventType = SelectionEventType,
            Status = "success",
            Tags = tags,
            Data = new Dictionary<string, object?>
            {
                ["requiredTier"] = selection.RequiredTier,
                ["providers"] = selection.Providers,
                ["rationale"] = selection.Entries?
                    .Select(e => new Dictionary<string, object?>
                    {
                        ["provider"] = e.Provider,
                        ["health"] = e.Health,
                        ["reason"] = e.Rationale,
                    })
                    .ToList(),
            },
        };
    }
}
