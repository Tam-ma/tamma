using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.Security;

namespace Tamma.Activities.LlmCall;

/// <summary>
/// Records diagnostics, updates circuit breaker and budget state inline.
/// Reads "LastDiagnostic" and "LastResponse" from workflow variables.
/// Used inside the Sequence-based retry loop of LlmCallWorkflow.
/// </summary>
[Activity(
    "Tamma.LlmCall",
    "Record Diagnostics Inline",
    "Record attempt diagnostics and update circuit breaker/budget state inline",
    Kind = ActivityKind.Task
)]
public class RecordDiagnosticsInlineActivity : CodeActivity
{
    [Input(Description = "Provider name")]
    public Input<string> ProviderNameProp { get; set; } = default!;

    [Input(Description = "Accumulated diagnostics list JSON")]
    public Input<string> DiagnosticsListJsonProp { get; set; } = default!;

    [Input(Description = "Circuit breaker states JSON")]
    public Input<string> CircuitBreakerStatesJsonProp { get; set; } = default!;

    [Input(Description = "Budget state JSON")]
    public Input<string> BudgetStateJsonProp { get; set; } = default!;

    /// <summary>The resolved provider chain, for the provider the work moves to next (tamma-desktop #630).</summary>
    [Input(Description = "Resolved provider chain")]
    public Input<object?> ProviderChainProp { get; set; } = new((object?)null);

    /// <summary>The tenant the call ran for; its provider health is reported to the API.</summary>
    [Input(Description = "Tenant id")]
    public Input<string?> TenantIdProp { get; set; } = new((string?)null);

    private readonly IErrorRedactor? _errorRedactor;

    [JsonConstructor]
    public RecordDiagnosticsInlineActivity() : this(null)
    {
    }

    public RecordDiagnosticsInlineActivity(IErrorRedactor? errorRedactor)
    {
        _errorRedactor = errorRedactor;
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var providerName = ProviderNameProp.Get(context);
        var diagnosticsListJson = DiagnosticsListJsonProp.Get(context);
        var cbStatesJson = CircuitBreakerStatesJsonProp.Get(context);
        var budgetJson = BudgetStateJsonProp.Get(context);

        var diagJson = context.GetVariable<string>("LastDiagnostic") ?? "{}";

        ProviderAttemptDiagnostic? diagnostic;
        try { diagnostic = JsonSerializer.Deserialize<ProviderAttemptDiagnostic>(diagJson); }
        catch { diagnostic = new ProviderAttemptDiagnostic { ProviderName = providerName }; }
        diagnostic ??= new ProviderAttemptDiagnostic { ProviderName = providerName };

        // Redact sensitive information from error messages before storage
        if (_errorRedactor != null && !string.IsNullOrEmpty(diagnostic.ErrorMessage))
        {
            diagnostic.ErrorMessage = _errorRedactor.Redact(diagnostic.ErrorMessage);
        }

        // 1. Append diagnostic
        List<ProviderAttemptDiagnostic> list;
        try { list = JsonSerializer.Deserialize<List<ProviderAttemptDiagnostic>>(diagnosticsListJson ?? "[]") ?? new(); }
        catch { list = new(); }
        list.Add(diagnostic);

        // 2. Update circuit breaker
        Dictionary<string, CircuitBreakerState> cbStates;
        try { cbStates = JsonSerializer.Deserialize<Dictionary<string, CircuitBreakerState>>(cbStatesJson ?? "{}") ?? new(); }
        catch { cbStates = new(); }

        cbStates = RecordAttempt(cbStates, providerName, diagnostic);

        // 3. Update budget (simple cost estimate)
        BudgetState? budget;
        try { budget = JsonSerializer.Deserialize<BudgetState>(budgetJson ?? "{}"); }
        catch { budget = new BudgetState(); }
        budget ??= new BudgetState();

        if (diagnostic.PromptTokens > 0 || diagnostic.CompletionTokens > 0)
        {
            // Rough default cost estimate
            var costPer1KPrompt = 0.003m;
            var costPer1KCompletion = 0.015m;
            var cost = (diagnostic.PromptTokens / 1000m * costPer1KPrompt) +
                       (diagnostic.CompletionTokens / 1000m * costPer1KCompletion);
            budget.SpentUsd += cost;
        }

        // Write all state back
        var opts = new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        context.SetVariable("DiagnosticsListJson", JsonSerializer.Serialize(list, opts));
        context.SetVariable("CircuitBreakerStatesJson", JsonSerializer.Serialize(cbStates, opts));
        context.SetVariable("BudgetStateJson", JsonSerializer.Serialize(budget, opts));

        // Port of tamma-desktop #630: the tenant's provider health is told to the API, which
        // has the Orchestrator say a problem (out of usage, key refused, not responding) and
        // its end in the chat. Best effort: a lost report never fails the call.
        await ReportProviderHealthAsync(context, providerName, diagnostic, cbStates).ConfigureAwait(false);
    }

    /// <summary>
    /// The run's breaker after one attempt. A success closes it; a provider failure counts
    /// toward opening it, except an account refusal (a payment past due, an unusable
    /// subscription, a lost sign-in; tamma-desktop #897), which opens it at once for
    /// <see cref="Tamma.Core.Text.AccountRefusal.Hold"/> because the same account only fails again.
    /// Story 39-9 (AC5, D6): a content_validation failure is the provider working fine on a
    /// wrong document, so it records neither a failure nor a success.
    /// </summary>
    internal static Dictionary<string, CircuitBreakerState> RecordAttempt(
        Dictionary<string, CircuitBreakerState> cbStates, string providerName, ProviderAttemptDiagnostic diagnostic)
    {
        if (diagnostic.Succeeded)
            return CheckCircuitBreakerActivity.RecordSuccess(cbStates, providerName);
        if (!DiagnosticFailureCodes.CountsAsProviderFailure(diagnostic))
            return cbStates;
        if (IsAccountRefusal(diagnostic))
            return CheckCircuitBreakerActivity.OpenFor(cbStates, providerName, Tamma.Core.Text.AccountRefusal.Hold);
        return CheckCircuitBreakerActivity.RecordFailure(cbStates, providerName);
    }

    /// <summary>
    /// The provider refused the account itself (a billing or sign-in refusal, or its key: HTTP
    /// 401/403), read from its own error message and status only; the API reads the same rule
    /// (<see cref="Tamma.Core.Text.ProviderWire.RefusesAccount"/>).
    /// </summary>
    internal static bool IsAccountRefusal(ProviderAttemptDiagnostic d) =>
        !d.Succeeded && DiagnosticFailureCodes.CountsAsProviderFailure(d) && d.FailureCode != DiagnosticFailureCodes.Budget
        && Tamma.Core.Text.ProviderWire.RefusesAccount(d.ErrorMessage, d.HttpStatusCode);

    /// <summary>How often a provider's ordinary successes are reported, per tenant.</summary>
    internal static readonly TimeSpan SuccessReportInterval = TimeSpan.FromMinutes(1);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> LastSuccessReport = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> FailedSinceReport = new();

    /// <summary>
    /// At most one success report per tenant and provider a minute, unless a failure was
    /// reported since: that success is what ends a told problem.
    /// </summary>
    internal static bool ShouldReportSuccess(string key, DateTime now) =>
        FailedSinceReport.ContainsKey(key)
        || !LastSuccessReport.TryGetValue(key, out var last)
        || now - last >= SuccessReportInterval;

    /// <summary>Only a delivered report starts the quiet minute and ends the failure flag.</summary>
    internal static void SuccessReported(string key, DateTime now, bool delivered)
    {
        if (!delivered) return;
        LastSuccessReport[key] = now;
        FailedSinceReport.TryRemove(key, out _);
    }

    internal static void FailureReported(string key) => FailedSinceReport[key] = 0;

    /// <summary>
    /// A failure that is the provider's own (port of tamma-desktop #630): not one Tamma decided
    /// itself (entitlement, spend cap, config, loop limit, empty or invalid output). The API's
    /// reporter reads the same rule (<see cref="Tamma.Core.Text.ProviderWire.IsProvidersOwn"/>).
    /// </summary>
    internal static bool IsProvidersOwnFailure(ProviderAttemptDiagnostic d)
    {
        if (d.Succeeded || !DiagnosticFailureCodes.CountsAsProviderFailure(d)) return false;
        if (d.FailureCode == DiagnosticFailureCodes.Budget) return false;
        return Tamma.Core.Text.ProviderWire.IsProvidersOwn(d.ErrorMessage);
    }

    private async Task ReportProviderHealthAsync(
        ActivityExecutionContext context, string providerName, ProviderAttemptDiagnostic diagnostic,
        Dictionary<string, CircuitBreakerState> cbStates)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return;
        var tenantId = TenantIdProp.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(tenantId) || !Guid.TryParse(tenantId, out _)) return;
        if (!diagnostic.Succeeded && !IsProvidersOwnFailure(diagnostic)) return;
        var api = context.GetService<TammaApiClient>();
        if (api is null) return;
        try
        {
            var key = $"{tenantId.Trim().ToLowerInvariant()}|{providerName}";
            if (diagnostic.Succeeded)
            {
                var now = DateTime.UtcNow;
                if (!ShouldReportSuccess(key, now)) return;
                var sent = await api.RecordProviderSuccessAsync(providerName, tenantId, context.CancellationToken).ConfigureAwait(false);
                SuccessReported(key, now, sent);
                return;
            }
            FailureReported(key);
            // A held failure (#598) runs on no other provider: the work waits.
            var chain = ChainNames(ProviderChainProp.GetOrDefault(context));
            var fallback = diagnostic.NoFailover ? null : NextProvider(chain, providerName, cbStates);
            await api.RecordProviderFailureAsync(
                providerName, diagnostic.ErrorMessage, tenantId, context.CancellationToken,
                diagnostic.FailureCode, diagnostic.HttpStatusCode, fallback,
                held: diagnostic.NoFailover, chain: chain).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.GetService<ILogger<RecordDiagnosticsInlineActivity>>()?.LogWarning(ex,
                "Provider health for {Provider} was not reported", providerName);
        }
    }

    /// <summary>The provider names of a chain input (a list, or a persisted JSON array), or null.</summary>
    internal static List<string>? ChainNames(object? chain) => chain switch
    {
        null or string => null,
        IEnumerable<string> list => list.ToList(),
        JsonElement { ValueKind: JsonValueKind.Array } e =>
            e.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList(),
        System.Collections.IEnumerable items => items.Cast<object?>().Select(x => x?.ToString())
            .Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList(),
        _ => null,
    };

    /// <summary>
    /// The provider after <paramref name="current"/> in the chain whose breaker is not open in
    /// this run, or null when none is left. A provider with an open problem told for another
    /// run is ruled out by the API, which knows it.
    /// </summary>
    internal static string? NextProvider(object? chain, string current, IReadOnlyDictionary<string, CircuitBreakerState> cbStates)
    {
        var names = ChainNames(chain);
        if (names is null) return null;
        var at = names.FindIndex(n => string.Equals(n, current, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return null;
        return names.Skip(at + 1).FirstOrDefault(n =>
            !string.Equals(n, current, StringComparison.OrdinalIgnoreCase)
            // The live gate's own check: a refusal's hold, or an ordinary trip's cooldown.
            && !(cbStates.TryGetValue(n, out var st) && CheckCircuitBreakerActivity.IsOpen(st, DateTime.UtcNow)));
    }
}
