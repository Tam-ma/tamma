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
using Tamma.Core.CodeReview;

namespace Tamma.Activities.ADL;

/// <summary>
/// Renders the tenant's diff-review prompt for one reviewer (<see cref="Role"/> /
/// <see cref="Action"/>; <c>senior_developer / code-review</c> by default) from the prompt
/// store, with tenant overrides, and packs it, with the base branch and the PR, into the plan
/// JSON a <c>task=review</c> agent run receives. The agent runner turns it into a read-only review that
/// must end in a structured verdict. A prompt that cannot be resolved is the <c>Failed</c>
/// outcome — the review never runs on an empty prompt.
/// </summary>
[Activity("Tamma.ADL", "Resolve Review Prompt",
    "Render one reviewer's diff-review prompt for a PR review run",
    Kind = ActivityKind.Task)]
[FlowNode("Resolved", "Failed")]
public class ResolveReviewPromptActivity : Activity
{
    [Input(Description = "Repository (owner/repo)")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Work item JSON (title / description)")]
    public Input<string?> WorkItemJson { get; set; } = new((string?)null);

    [Input(Description = "Accepted plan JSON")]
    public Input<string?> PlanJson { get; set; } = new((string?)null);

    [Input(Description = "Base branch the PR targets")]
    public Input<string?> BaseBranch { get; set; } = new((string?)null);

    [Input(Description = "PR number")]
    public Input<int> PrNumber { get; set; } = new(0);

    [Input(Description = "PR URL")]
    public Input<string?> PrUrl { get; set; } = new((string?)null);

    [Input(Description = "Repository conventions")]
    public Input<string?> Conventions { get; set; } = new((string?)null);

    [Input(Description = "Tenant id (tenant prompt overrides)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Reviewer role wire (default senior_developer)")]
    public Input<string?> Role { get; set; } = new((string?)null);

    [Input(Description = "Review action wire (default code-review)")]
    public Input<string?> Action { get; set; } = new((string?)null);

    [Input(Description = "Extra prompt variables as a JSON object of strings (optional; they win over the defaults)")]
    public Input<string?> ExtraVariablesJson { get; set; } = new((string?)null);

    [Input(Description = "Choose the reviewer's model so it differs from the author's (Desktop #503); off keeps the runner's default")]
    public Input<bool> ChooseReviewerModel { get; set; } = new(false);

    [Input(Description = "The model that wrote the change (result.json agent_model of the last coding run); null when unknown")]
    public Input<string?> AuthorModel { get; set; } = new((string?)null);

    [Output(Description = "Plan JSON for the review agent run: {reviewPrompt, baseBranch, prNumber, prUrl, model?}")]
    public Output<string?> ReviewPlanJson { get; set; } = default!;

    [Output(Description = "The reviewer-model choice as JSON {authorModel, reviewerModel, reviewerModelListed, reviewerIndependent}; null when not chosen")]
    public Output<string?> ReviewerModelJson { get; set; } = default!;

    [Output(Description = "Why the prompt could not be resolved (Failed outcome)")]
    public Output<string?> Error { get; set; } = default!;

    [JsonConstructor]
    public ResolveReviewPromptActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var logger = context.GetService<ILogger<ResolveReviewPromptActivity>>();
        var configuration = context.GetService<IConfiguration>();
        var callbackUrl = configuration?["Engine:CallbackUrl"];
        if (string.IsNullOrEmpty(callbackUrl))
            callbackUrl = configuration?["PromptRegistry:BaseUrl"] ?? "http://localhost:3100";
        var httpClient = context.GetService<IHttpClientFactory>()?.CreateClient("tamma-engine") ?? new HttpClient();

        var prUrl = PrUrl.GetOrDefault(context);
        var role = Role.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(role)) role = AgentRole.SeniorDeveloper.ToWire();
        var action = Action.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(action)) action = AgentAction.CodeReview.ToWire();
        var variables = new Dictionary<string, object>
        {
            ["role"] = role,
            ["prDescription"] = $"PR #{PrNumber.GetOrDefault(context)} {prUrl}\nWork item: {Cap(WorkItemJson.GetOrDefault(context), MaxWorkItemChars)}",
            ["diff"] = "The runner appends the branch diff below this prompt.",
            ["conventions"] = Cap(Conventions.GetOrDefault(context), MaxWorkItemChars),
        };
        foreach (var (key, value) in ReadExtraVariables(ExtraVariablesJson.GetOrDefault(context)))
            variables[key] = Cap(value, MaxExtraVariableChars);

        try
        {
            var (rendered, system, _, _, _) = await ResolvePromptFromRegistryActivity.CallResolveAsync(
                httpClient, callbackUrl!, role, action,
                TenantId.GetOrDefault(context) ?? "", variables, logger).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(rendered))
                throw new InvalidOperationException($"the prompt store returned an empty {role}/{action} prompt");

            ReviewerModelChoice? choice = null;
            string? authorModel = null;
            if (ChooseReviewerModel.GetOrDefault(context))
            {
                authorModel = AuthorModel.GetOrDefault(context);
                choice = ReviewerModels.Choose(authorModel, ReviewerModels.Read(configuration?[ReviewerModels.ConfigKey]));
                if (choice.Independent is not true)
                    logger?.LogWarning(
                        "The {Role} review of PR #{Pr} runs on {Reviewer} and is not known to be on a different model than the author ({Author})",
                        role, PrNumber.GetOrDefault(context), choice.Model ?? "the runner's default model", authorModel ?? "unknown");
            }
            ReviewPlanJson.Set(context, BuildReviewPlanJson(
                rendered, system, BaseBranch.GetOrDefault(context), PrNumber.GetOrDefault(context), prUrl, PlanJson.GetOrDefault(context),
                choice?.Model));
            ReviewerModelJson.Set(context, choice is null ? null : ChoiceJson(authorModel, choice));
            Error.Set(context, (string?)null);
            await context.CompleteActivityWithOutcomesAsync("Resolved");
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Could not resolve the {Role}/{Action} prompt for PR #{Pr}", role, action, PrNumber.GetOrDefault(context));
            ReviewPlanJson.Set(context, (string?)null);
            ReviewerModelJson.Set(context, (string?)null);
            Error.Set(context, $"{role}/{action} prompt unavailable: {ex.Message}");
            await context.CompleteActivityWithOutcomesAsync("Failed");
        }
    }

    /// <summary>GitHub caps one workflow_dispatch input at 65,535 characters. The work item
    /// in the prompt is capped so a long issue cannot push the review plan past that.</summary>
    internal const int MaxWorkItemChars = 16_000;

    /// <summary>Each extra variable is capped lower, so several of them still fit the dispatch input.</summary>
    internal const int MaxExtraVariableChars = 8_000;

    /// <summary>The extra variables: string values of a JSON object. Anything else is ignored. Pure.</summary>
    public static IReadOnlyList<(string Key, string Value)> ReadExtraVariables(string? json)
    {
        var list = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return list;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String)
                    list.Add((p.Name, p.Value.GetString() ?? ""));
        }
        catch (JsonException)
        {
            list.Clear();
        }
        return list;
    }

    private static string Cap(string? text, int max)
        => string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text[..max] + "\n[work item truncated]";

    /// <summary>The plan JSON the runner reads for a review: only the keys the runner
    /// workflow reads (the full implementation plan is not sent — it does not fit the
    /// dispatch input limit and the reviewer reads the diff and the checkout). Pure.</summary>
    public static string BuildReviewPlanJson(
        string reviewPrompt, string? systemPrompt, string? baseBranch, int prNumber, string? prUrl, string? planJson,
        string? model = null)
    {
        var plan = new Dictionary<string, object?>
        {
            ["reviewPrompt"] = string.IsNullOrWhiteSpace(systemPrompt) ? reviewPrompt : $"{systemPrompt}\n\n{reviewPrompt}",
            ["baseBranch"] = string.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch,
            ["prNumber"] = prNumber,
            ["prUrl"] = prUrl,
        };
        // Runner 1.12.0+ runs the review on this model; an older runner ignores the key.
        if (ModelIds.IsModelId(model)) plan["model"] = model;
        return JsonSerializer.Serialize(plan);
    }

    /// <summary>The choice as the JSON object the member event records. Pure.</summary>
    public static string ChoiceJson(string? authorModel, ReviewerModelChoice choice)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["authorModel"] = ModelIds.IsModelId(authorModel) ? authorModel : null,
            ["reviewerModel"] = choice.Model,
            ["reviewerModelListed"] = choice.Listed,
            ["reviewerIndependent"] = choice.Independent,
            // A runner review can only run on claude-code, so it never moves to another
            // provider: the best it can do is another model on the same provider.
            ["sameProviderFallback"] = true,
        });
}
