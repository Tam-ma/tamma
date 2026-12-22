using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;
using Tamma.Api.Services.Agents;

namespace Tamma.Activities.ADL;

/// <summary>
/// branch-sync — renders the <c>developer/resolve-conflicts</c> prompt (tenant override,
/// then the system default) and packs it into the plan JSON the runner reads for a
/// <c>task=resolve-conflicts</c> run: <c>{resolvePrompt, baseBranch, prNumber, method}</c>.
/// The runner starts the merge and appends the list of conflicted files.
/// </summary>
[Activity("Tamma.ADL", "Resolve Conflicts Prompt",
    "Render the developer/resolve-conflicts prompt for a conflict-resolution run",
    Kind = ActivityKind.Task)]
[FlowNode("Resolved", "Failed")]
public class ResolveConflictsPromptActivity : Activity
{
    [Input(Description = "Work item JSON (title / description)")]
    public Input<string?> WorkItemJson { get; set; } = new((string?)null);

    [Input(Description = "Base branch the PR targets")]
    public Input<string?> BaseBranch { get; set; } = new((string?)null);

    [Input(Description = "PR number")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "Repository conventions")]
    public Input<string?> Conventions { get; set; } = new((string?)null);

    [Input(Description = "Tenant id (tenant prompt overrides)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "Plan JSON for the resolve-conflicts run")]
    public Output<string?> PlanJson { get; set; } = default!;

    [Output(Description = "Why the prompt could not be resolved (Failed outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public ResolveConflictsPromptActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<ResolveConflictsPromptActivity>>();
        var configuration = context.GetService<IConfiguration>();
        var callbackUrl = configuration?["Engine:CallbackUrl"];
        if (string.IsNullOrEmpty(callbackUrl))
            callbackUrl = configuration?["PromptRegistry:BaseUrl"] ?? "http://localhost:3100";
        var httpClient = context.GetService<IHttpClientFactory>()?.CreateClient("tamma-engine") ?? new HttpClient();

        var role = AgentRole.Developer.ToWire();
        var action = AgentAction.ResolveConflicts.ToWire();
        var baseBranch = BaseBranch.GetOrDefault(context);
        var variables = new Dictionary<string, object>
        {
            ["role"] = role,
            ["workItemJson"] = Cap(WorkItemJson.GetOrDefault(context)),
            ["baseBranch"] = string.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch,
            ["conflicts"] = "The runner lists the conflicted files below this prompt.",
            ["conventions"] = Cap(Conventions.GetOrDefault(context)),
        };

        try
        {
            var (rendered, system, _, _, _) = await ResolvePromptFromRegistryActivity.CallResolveAsync(
                httpClient, callbackUrl!, role, action,
                TenantId.GetOrDefault(context) ?? "", variables, logger).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(rendered))
                throw new InvalidOperationException($"the prompt store returned an empty {role}/{action} prompt");

            PlanJson.Set(context, BuildPlanJson(rendered, system, baseBranch, PrNumber.GetOrDefault(context)));
            Error.Set(context, (string?)null);
            await context.CompleteActivityWithOutcomesAsync("Resolved");
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Could not resolve the {Role}/{Action} prompt", role, action);
            PlanJson.Set(context, (string?)null);
            Error.Set(context, $"{role}/{action} prompt unavailable: {ex.Message}");
            await context.CompleteActivityWithOutcomesAsync("Failed");
        }
    }

    /// <summary>GitHub caps one workflow_dispatch input at 65,535 characters.</summary>
    internal const int MaxTextChars = 16_000;

    private static string Cap(string? text)
        => string.IsNullOrEmpty(text) || text.Length <= MaxTextChars ? text ?? "" : text[..MaxTextChars] + "\n[truncated]";

    /// <summary>The plan JSON the runner reads for task=resolve-conflicts. Conflicts are
    /// always resolved by merging the base in (no rebase). Pure.</summary>
    public static string BuildPlanJson(string prompt, string? systemPrompt, string? baseBranch, int prNumber)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["resolvePrompt"] = string.IsNullOrWhiteSpace(systemPrompt) ? prompt : $"{systemPrompt}\n\n{prompt}",
            ["baseBranch"] = string.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch,
            ["prNumber"] = prNumber,
        });
}
