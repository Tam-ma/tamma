using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Management.Activities.SetOutput;
using Tamma.Activities.Context;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using Tamma.Activities.Security;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// LLM Call Sub-Workflow — the universal building block for all AI operations in Tamma.
///
/// Inputs (via DispatchWorkflow.Input dictionary):
///   - agentRole (string): Agent role for provider chain resolution (e.g. "analyst", "implementer")
///   - taskPrompt (string): User prompt content
///   - context (string): Serialized context object
///   - sessionId (string): Session ID for tracking
///   - InputJson (string): Legacy single-JSON input (fallback)
///
/// Outputs (via SetOutput, readable from DispatchWorkflow.Result):
///   - llmResponse (string): LLM response text
///   - providerUsed (string): Provider that succeeded
///   - costUsd (decimal): Total cost
///   - tokensUsed (int): Total tokens
///   - success (bool): Whether the call succeeded
///   - workflowOutput (string): Full serialized LlmCallWorkflowOutput JSON
///
/// Design: Flowchart with visible nodes for each phase in ELSA Studio.
///
/// Flow:
///   InitInputs → ResolvePrompt → SetupBudget → ResolveAgentConfig → ResolveChain
///     → CheckConcurrency → [OK?]
///       OK      → ForEachProviderChain → FailureCheck → [success?]
///                   Yes → SetOutputs
///                   No  → BuildFailureOutput → SetOutputs
///       AtLimit → ConcurrencyDelay → CheckConcurrency (loop)
/// </summary>
public class LlmCallWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "LLM Call Sub-Workflow";
        builder.DefinitionId = "llm-call";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Universal LLM call with provider chain, circuit breaker, retry, and 6-level prompt resolution";

        // ============================================================
        // Variables
        // ============================================================

        // Input variables (populated from workflow input)
        var agentRoleVar = builder.WithVariable<string>("AgentRole", "assistant").Persisted();
        var actionVar = builder.WithVariable<string>("Action", "").Persisted();
        var variablesJsonVar = builder.WithVariable<string>("VariablesJson", "{}").Persisted();
        var taskPromptVar = builder.WithVariable<string>("TaskPrompt", "").Persisted();
        var contextVar = builder.WithVariable<string>("Context", "").Persisted();
        var sessionIdVar = builder.WithVariable<string>("SessionId", "").Persisted();
        var tenantIdVar = builder.WithVariable<string>("TenantId", "").Persisted();
        // Reviews on another provider than the author (Desktop #503): the provider to try last.
        var avoidProviderVar = builder.WithVariable<string>("AvoidProvider", "").Persisted();
        // The tenant's usable providers for a reviewer's call (a list of names), or null.
        var usableProvidersVar = builder.WithVariable<object>("UsableProviders", null!).Persisted();
        // Story 2-12 (#135): the ranked provider order the API chose for this role/action.
        var rankedProvidersVar = builder.WithVariable<object>("RankedProviders", null!).Persisted();

        // Story 39-9 (D10) — additive/optional repair-ring inputs. Default empty ⇒
        // zero behaviour change for the 30+ existing dispatchers. documentType is the
        // wire KEY gating the server-side repair ring; issueId rides through for the
        // LLM.* event tags; contentValidation surfaces the wire block back to callers.
        var documentTypeVar = builder.WithVariable<string>("DocumentType", "").Persisted();
        var issueIdVar = builder.WithVariable<string>("IssueId", "").Persisted();
        // The run's repository (owner/repo): the API pins the read-only repository tool to it.
        var repositoryVar = builder.WithVariable<string>("Repository", "").Persisted();
        var contentValidationVar = builder.WithVariable<string>("ContentValidationJson", "").Persisted();

        // Legacy input support
        var inputVar = builder.WithVariable<string>("InputJson", "").Persisted();

        // State variables
        var circuitBreakerStatesVar = builder.WithVariable<string>("CircuitBreakerStatesJson", "{}").Persisted();
        var budgetStateVar = builder.WithVariable<string>("BudgetStateJson", "{}").Persisted();
        var diagnosticsListVar = builder.WithVariable<string>("DiagnosticsListJson", "[]").Persisted();
        var workflowOutputVar = builder.WithVariable<string>("WorkflowOutputJson", "").Persisted();
        var successVar = builder.WithVariable<bool>("CallSucceeded", false).Persisted();
        var currentProviderVar = builder.WithVariable<string>("CurrentProvider", "").Persisted();
        var lastDiagnosticVar = builder.WithVariable<string>("LastDiagnostic", "").Persisted();
        var lastResponseVar = builder.WithVariable<string>("LastResponse", "").Persisted();
        var attemptNumberVar = builder.WithVariable<int>("AttemptNumber", 1).Persisted();
        var maxRetriesVar = builder.WithVariable<int>("MaxRetries", 3).Persisted();
        var providerChainVar = builder.WithVariable<object>("ProviderChain", new List<string>()).Persisted();
        var systemPromptOverrideVar = builder.WithVariable<string>("SystemPromptOverride", "").Persisted();
        var resolvedSystemPromptVar = builder.WithVariable<string>("ResolvedSystemPrompt", "").Persisted();
        var systemPromptSha256Var = builder.WithVariable<string>("SystemPromptSha256", "").Persisted();
        var resolvedToolsJsonVar = builder.WithVariable<string>("ResolvedToolsJson", "").Persisted();

        // Registry-resolved MaxTokens (ResolvePromptFromRegistryActivity output).
        // 0 = not yet resolved; the activity always writes ≥ 4096 once it runs.
        // Applied to the wire Params.MaxTokens only on the registry path (non-
        // empty action) — see CallLlmInlineActivity.BuildLlmCallRequest.
        var registryMaxTokensVar = builder.WithVariable<int>("RegistryMaxTokens", 0).Persisted();

        // Story 27-13 — conventions resolved from the convention store (or the
        // legacy `.tamma/config.json` string for the empty-action passthrough
        // path). Feeds {{conventions}} in the prompt-render variables.
        var legacyConventionsVar = builder.WithVariable<string>("LegacyConventions", "").Persisted();
        var resolvedConventionsVar = builder.WithVariable<string>("ResolvedConventions", "").Persisted();

        // Tool loop variables
        var enableToolLoopVar = builder.WithVariable<bool>("EnableToolLoop", false).Persisted();
        // The caller's own enableTools ("true" / "false" / "" = not given). Kept apart from
        // EnableToolLoop because the resolved prompt writes that one: a caller's false must
        // survive the prompt's setting (ResolvePromptFromRegistryActivity.EffectiveEnableTools).
        var callerEnableToolsVar = builder.WithVariable<string>("CallerEnableTools", "").Persisted();
        var toolLoopConfigJsonVar = builder.WithVariable<string>("ToolLoopConfigJson", "").Persisted();
        var toolLoopTokensVar = builder.WithVariable<int>("ToolLoopTokens", 0).Persisted();
        var toolLoopTurnsVar = builder.WithVariable<int>("ToolLoopTurns", 0).Persisted();
        var toolLoopExhaustedVar = builder.WithVariable<bool>("ToolLoopExhausted", false).Persisted();

        // ============================================================
        // Activities
        // ============================================================

        // 1. Initialize from input — supports both new typed inputs and legacy InputJson
        var initInputs = new SetVariable
        {
            Id = "InitInputs",
            Name = "Initialize Inputs",
            Variable = agentRoleVar,
            Value = new(context => {
                // Try new typed inputs first
                // New: role + action + variables pattern (from prompt registry)
                var action = context.GetInput<string>("action") ?? "";
                actionVar.Set(context, action);
                avoidProviderVar.Set(context, context.GetInput<string>("avoidProvider") ?? "");

                // Capture the legacy `.tamma/config.json` conventions string so
                // ResolveConventionsActivity can use it for the empty-action
                // passthrough path (Story 27-13). When Action is non-empty the
                // store result takes precedence and this is ignored.
                var legacyConv = context.GetInput<string>("conventions") ?? "";
                legacyConventionsVar.Set(context, legacyConv);

                // Serialize variables dict if provided, injecting defaults for common template vars
                var inputVariables = context.GetInput<IDictionary<string, object>>("variables");
                if (inputVariables != null)
                {
                    var defaultRole = context.GetInput<string>("agentRole") ?? context.GetInput<string>("role") ?? "assistant";
                    variablesJsonVar.Set(context, BuildVariablesJson(inputVariables, defaultRole, legacyConv));
                }

                // Enable tools from input
                var callerEnableTools = context.GetInput<bool?>("enableTools");
                callerEnableToolsVar.Set(context, callerEnableTools switch { true => "true", false => "false", _ => "" });
                enableToolLoopVar.Set(context, callerEnableTools ?? false);

                // Tenant ID for tenant-scoped prompt resolution (Story 27-6)
                tenantIdVar.Set(context, context.GetInput<string>("tenantId") ?? "");

                // Story 39-9 (D10) — additive/optional repair-ring inputs. Read
                // unconditionally so both the typed-role and legacy-InputJson paths
                // carry them; empty ⇒ no validation (the default).
                documentTypeVar.Set(context, context.GetInput<string>("documentType") ?? "");
                issueIdVar.Set(context, context.GetInput<string>("issueId") ?? "");
                repositoryVar.Set(context, context.GetInput<string>("repository") ?? "");

                var role = context.GetInput<string>("agentRole") ?? context.GetInput<string>("role");
                if (!string.IsNullOrWhiteSpace(role))
                {
                    taskPromptVar.Set(context, context.GetInput<string>("taskPrompt") ?? context.GetInput<string>("prompt") ?? "");
                    contextVar.Set(context, context.GetInput<string>("context") ?? "");
                    sessionIdVar.Set(context, context.GetInput<string>("sessionId") ?? "");
                    systemPromptOverrideVar.Set(context, context.GetInput<string>("systemPromptOverride") ?? "");

                    // Tool loop config from typed inputs
                    var loopConfigJson = context.GetInput<string>("toolLoopConfig") ?? "";
                    toolLoopConfigJsonVar.Set(context, loopConfigJson);

                    return role;
                }

                // Fall back to legacy InputJson
                var raw = context.GetInput<string>("InputJson") ?? "{}";
                inputVar.Set(context, raw);
                var input = ParseInput(raw);
                taskPromptVar.Set(context, input.UserPrompt);
                contextVar.Set(context, "");
                sessionIdVar.Set(context, input.CorrelationId ?? "");
                systemPromptOverrideVar.Set(context, input.SystemPromptOverride ?? "");

                // Tool loop config from legacy input. Its enableToolLoop is the caller's say, so it
                // is recorded as the caller's value too: a prompt with tools on cannot overrule a
                // no. A top-level enableTools: false still wins over the InputJson's true.
                var legacyCallerTools = callerEnableTools != false && input.EnableToolLoop;
                callerEnableToolsVar.Set(context, legacyCallerTools ? "true" : "false");
                enableToolLoopVar.Set(context, legacyCallerTools);
                if (input.ToolLoopConfig != null)
                    toolLoopConfigJsonVar.Set(context, JsonSerializer.Serialize(input.ToolLoopConfig));

                // Also check dict-style inputs (from BlockerDiagnosis etc.)
                var dictRole = context.GetInput<string>("role");
                if (!string.IsNullOrWhiteSpace(dictRole))
                {
                    var content = context.GetInput<string>("content") ?? "";
                    taskPromptVar.Set(context, content);
                    return dictRole;
                }

                // Default to a canonical AgentRole wire — the call-LLM endpoint
                // 422s on a non-canonical/unaliased role. (Empty-safe, not just
                // null-safe: input.Role is non-nullable and may be "".)
                return string.IsNullOrWhiteSpace(input.Role) ? "developer" : input.Role;
            })
        };
        initInputs.SetDisplayText("Initialize Inputs");

        // 1a. Resolve conventions from the convention store (Story 27-13).
        // Output feeds {{conventions}} in the prompt-render variables (the
        // store result takes precedence over any legacy passthrough value).
        // Empty-action callers bypass the store; see ResolveConventionsActivity.
        var resolveConventions = new ResolveConventionsActivity
        {
            Id = "ResolveConventions",
            Name = "Resolve Conventions",
            Role = new Input<string>(ctx => agentRoleVar.Get(ctx)),
            Action = new Input<string>(ctx => actionVar.Get(ctx)),
            TenantId = new Input<string>(ctx => tenantIdVar.Get(ctx)),
            LegacyConventions = new Input<string>(ctx => legacyConventionsVar.Get(ctx)),
            ResolvedConventions = new Output<string>(resolvedConventionsVar),
        };
        resolveConventions.SetDisplayText("Resolve Conventions");

        // 1a'. Merge the resolved conventions back into the variables JSON
        // so {{conventions}} renders the convention-store body (or the legacy
        // passthrough, when Action was empty). This runs unconditionally —
        // the resolve activity already chose the correct value.
        //
        // IMP-1 fix (post-review): the prior catch-all silently swallowed a
        // malformed variablesJsonVar by resetting the dict to empty — which
        // dropped role / workItemJson / every other variable a caller had
        // already wired in. A malformed state at this stage is a real fault
        // (the variables JSON was produced upstream by SerializeVariables in
        // the same workflow, so a parse failure means the upstream write is
        // broken). Rethrow with context as a TammaError so the workflow
        // engine surfaces the failure instead of running the LLM on a
        // stripped variable bag.
        // Coverage: the normal path runs in LlmCallWorkflowExecutionTests. The
        // malformed branch is not reachable from workflow inputs (InitInputs
        // always writes valid JSON via BuildVariablesJson); it guards a future
        // upstream bug.
        var mergeConventionsIntoVariables = new SetVariable
        {
            Id = "MergeConventions",
            Name = "Merge Conventions Into Variables",
            Variable = variablesJsonVar,
            Value = new(context => {
                var json = variablesJsonVar.Get(context) ?? "{}";
                var conventions = resolvedConventionsVar.Get(context) ?? "";
                Dictionary<string, object?> variables;
                try
                {
                    variables = JsonSerializer.Deserialize<Dictionary<string, object?>>(json) ?? new();
                }
                catch (JsonException ex)
                {
                    // IMP-1: fail loud — a malformed VariablesJson at this
                    // stage is a real upstream bug (SerializeVariables wrote
                    // it). Swallowing it would silently strip every variable
                    // the caller wired in (role, workItemJson, …).
                    throw new Tamma.Core.TammaError(
                        "LLM.CONVENTIONS.MERGE.MALFORMED_VARIABLES_JSON",
                        $"MergeConventions could not parse upstream VariablesJson: {ex.Message}",
                        new Dictionary<string, object?>
                        {
                            ["jsonLength"] = json.Length,
                            ["conventionsLength"] = conventions.Length,
                        },
                        retryable: false,
                        severity: Tamma.Core.TammaErrorSeverity.High);
                }
                variables["conventions"] = conventions;
                return JsonSerializer.Serialize(variables);
            })
        };
        mergeConventionsIntoVariables.SetDisplayText("Merge Conventions");

        // 1b. Resolve prompt from registry (role + action → rendered prompt)
        var resolvePrompt = new ResolvePromptFromRegistryActivity
        {
            Id = "ResolvePrompt",
            Name = "Resolve Prompt",
            Role = new Input<string>(ctx => agentRoleVar.Get(ctx)),
            Action = new Input<string>(ctx => actionVar.Get(ctx)),
            VariablesJson = new Input<string>(ctx => variablesJsonVar.Get(ctx)),
            FallbackPrompt = new Input<string>(ctx => taskPromptVar.Get(ctx)),
            TenantId = new Input<string>(ctx => tenantIdVar.Get(ctx)),
            ResolvedPrompt = new Output<string>(taskPromptVar), // overrides taskPrompt with rendered template
            ResolvedSystemPrompt = new Output<string>(resolvedSystemPromptVar),
            SystemPromptSha256 = new Output<string?>(systemPromptSha256Var),
            CallerEnableTools = new Input<bool?>(ctx => callerEnableToolsVar.Get(ctx) switch
            {
                "true" => true,
                "false" => false,
                _ => null,
            }),
            EnableTools = new Output<bool>(enableToolLoopVar),
            MaxTokens = new Output<int>(registryMaxTokensVar),
        };
        resolvePrompt.SetDisplayText("Resolve Prompt");

        // 2. Parse input and set up budget.
        //
        // SCOPE (stated exactly, 2026-08-18): this seeds a PER-CALL bucket. CapUsd comes
        // from the caller's params.budgetCapUsd and SpentUsd starts at 0 on EVERY call, so
        // the CheckBudget gate below can only ever stop a single call from overrunning its
        // own cap — it never accumulates and is not a spend ceiling. Do not read it as one.
        //
        // The cumulative ceiling is owned server-side by RunningSpendBudgetGuard, which
        // every model call passes through: CallLlmInlineActivity is a thin client over
        // POST /api/v1/llm/call, and ManagedAgent.RunAsync consults that guard before the
        // provider call and fails the run closed with BUDGET_EXCEEDED. It reads the PERIOD
        // spend the API tracks, so it is the one check that can accumulate. Duplicating it
        // here would add an HTTP round-trip per provider attempt inside the engine hot path
        // and give two ceilings that can disagree — so this stays per-call by design.
        var setupBudget = new SetVariable
        {
            Id = "SetupBudget",
            Name = "Setup Budget",
            Variable = budgetStateVar,
            Value = new(context => {
                var raw = inputVar.Get(context);
                var input = ParseInput(raw);
                return JsonSerializer.Serialize(new BudgetState { CapUsd = input.BudgetCapUsd });
            })
        };
        setupBudget.SetDisplayText("Setup Budget");

        // 3. Resolve agent config from ELSA Agents DB (prompt, provider chain, settings)
        var resolveAgentConfig = WithLabel(new ResolveAgentConfigActivity
        {
            Id = "ResolveAgentConfig",
            Name = "Resolve Agent Config",
            AgentRoleProp = new(context => agentRoleVar.Get(context) ?? "assistant"),
            SystemPromptOverrideProp = new(context => systemPromptOverrideVar.Get(context))
        }, "Resolve Agent Config");

        // 4. Resolve provider chain — prefers: caller input > DB agent config >
        //    Llm:DefaultProviderChain config > hardcoded default. Precedence +
        //    filtering live in LlmProviderChainHelper (pure, unit-tested).
        //    2026-08-13: the filter now runs against the DI-configured
        //    ProviderAllowlist (defaults + Security:ProviderAllowlist:
        //    AdditionalProviders) instead of the static default instance,
        //    which silently ignored the very config key this node's rejection
        //    message told operators to set. That DI allowlist (plus the
        //    config-tier chain) is how the opt-in "scripted" provider becomes
        //    selectable for the engine-driven E2E — and how any self-hosted
        //    custom provider becomes selectable at all.
        // 4a. A reviewer reads the providers the tenant can call (Desktop #503).
        var readUsableProviders = WithLabel(new Tamma.Activities.LlmCall.ReadUsableProvidersActivity
        {
            Id = "ReadUsableProviders",
            Name = "Read Usable Providers",
            AvoidProvider = new(context => avoidProviderVar.Get(context) ?? ""),
            TenantId = new(context => tenantIdVar.Get(context) ?? ""),
            Result = new(usableProvidersVar),
        }, "Read Usable Providers");

        // 4a'. Story 2-12 (#135) — the API is the runtime source of the provider order: the
        //      tenant's chain for the role/action, else the tenant's agent for the role, else a
        //      fit/cost ranking of the tenant's providers. A caller-supplied chain still wins.
        var readProviderChain = WithLabel(new Tamma.Activities.LlmCall.ReadProviderChainActivity
        {
            Id = "ReadProviderChain",
            Name = "Read Provider Chain",
            Role = new(context => agentRoleVar.Get(context) ?? ""),
            Action = new(context => actionVar.Get(context) ?? ""),
            TenantId = new(context => tenantIdVar.Get(context) ?? ""),
            CallerChainGiven = new(context => ParseInput(inputVar.Get(context)).ProviderChain is { Count: > 0 } c
                && c.Any(p => !string.IsNullOrWhiteSpace(p))),
            Result = new(rankedProvidersVar),
        }, "Read Provider Chain");

        var resolveChain = new SetVariable
        {
            Id = "ResolveChain",
            Name = "Resolve Provider Chain",
            Variable = providerChainVar,
            Value = new(context => {
                var raw = inputVar.Get(context);
                var input = ParseInput(raw);

                var dbChain = providerChainVar.Get(context) as ICollection<string>;

                var configuration = context.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
                var configChain = Microsoft.Extensions.Configuration.ConfigurationBinder
                    .Get<string[]>(configuration.GetSection(Helpers.LlmProviderChainHelper.DefaultChainConfigKey));

                var allowlist = context.GetRequiredService<ProviderAllowlist>();

                // Precedence: caller chain > API-ranked chain (#135) > Elsa agent chain > config.
                // An API chain the allowlist rejects entirely falls back to the agent/config chain
                // rather than faulting the call; only an explicit caller chain fails loud.
                var rankedRaw = Helpers.LlmProviderChainHelper.AsNames(rankedProvidersVar.Get(context));
                IReadOnlyList<string>? ranked = rankedRaw is { Count: > 0 } ? allowlist.FilterAllowed(rankedRaw) : null;
                var callerOrRanked = input.ProviderChain is { Count: > 0 } given && given.Any(p => !string.IsNullOrWhiteSpace(p))
                    ? input.ProviderChain
                    : ranked;

                var filtered = Helpers.LlmProviderChainHelper.Resolve(
                    callerOrRanked, dbChain?.ToList(), configChain, allowlist);

                // A reviewer tries the role's other providers, then the tenant's other usable ones,
                // before the author's.
                return (object)Helpers.LlmProviderChainHelper.PreferOtherThan(
                    filtered, Helpers.LlmProviderChainHelper.AsNames(usableProvidersVar.Get(context)),
                    avoidProviderVar.Get(context), allowlist);
            })
        };
        resolveChain.SetDisplayText("Resolve Provider Chain");

        // 4b. Check LLM concurrency — wait-loop until a slot opens
        var checkConcurrency = new CheckLlmConcurrencyActivity
        {
            Id = "CheckConcurrency",
            Name = "Check LLM Concurrency",
        };
        checkConcurrency.SetDisplayText("Check LLM Concurrency");

        // 4c. Delay before re-checking concurrency
        var concurrencyDelay = new ConcurrencyWaitDelayActivity
        {
            Id = "ConcurrencyDelay",
            Name = "Concurrency Wait",
        };
        concurrencyDelay.SetDisplayText("Concurrency Wait");

        // 5. ForEach provider in chain — reads from the resolved providerChainVar
        var forEachProviders = new ForEach<string>
        {
            Id = "ForEachProviderChain",
            Name = "For Each Provider",
            Items = new(context => {
                var chain = providerChainVar.Get(context);
                if (chain is ICollection<string> list && list.Count > 0)
                    return list;
                // Fallback (should not reach here since ResolveChain always sets a value)
                return (ICollection<string>)new List<string> { "anthropic", "openai", "openrouter" };
            }),
            Body = WithLabel(new Sequence
            {
                Id = "ProviderIterationBody",
                Name = "Provider Iteration",
                Activities =
                {
                    // ── Skip if already succeeded ──
                    WithLabel(new If
                    {
                        Id = "SkipIfSucceeded",
                        Name = "Already Succeeded?",
                        // Port of tamma-desktop #598: after a failure that followed a change,
                        // no other provider runs the call either.
                        Condition = new(context => successVar.Get(context)
                            || HeldAfterChange(diagnosticsListVar.Get(context)) is not null),
                        Then = WithLabel(new Sequence { Id = "SkipNoop", Name = "Skip (No-op)", Activities = { /* skip */ } }, "Skip (No-op)"),
                        Else = WithLabel(new Sequence
                        {
                            Id = "TryProvider",
                            Name = "Try Provider",
                            Activities =
                            {
                                // Set current provider from the ForEach current value
                                WithLabel(new SetVariable
                                {
                                    Id = "SetCurrentProvider",
                                    Name = "Set Current Provider",
                                    Variable = currentProviderVar,
                                    Value = new(context => context.GetVariable<string>("CurrentValue") ?? "anthropic")
                                }, "Set Current Provider"),

                                // Reset attempt counter
                                WithLabel(new SetVariable
                                {
                                    Id = "ResetAttemptNumber",
                                    Name = "Reset Attempt",
                                    Variable = attemptNumberVar,
                                    Value = new(1)
                                }, "Reset Attempt"),

                                // ── 3a. Check circuit breaker ──
                                WithLabel(new If
                                {
                                    Id = "CheckCircuitBreaker",
                                    Name = "Circuit Breaker Open?",
                                    Condition = new(context => {
                                        var provider = currentProviderVar.Get(context);
                                        var statesJson = circuitBreakerStatesVar.Get(context);
                                        return IsCircuitBreakerOpen(provider, statesJson);
                                    }),
                                    // Circuit breaker is OPEN → skip this provider
                                    Then = WithLabel(new Sequence
                                    {
                                        Id = "RecordCBSkip",
                                        Name = "Record CB Skip",
                                        Activities =
                                        {
                                            WithLabel(new SetVariable
                                            {
                                                Id = "DiagCBSkip",
                                                Name = "Diag: CB Skip",
                                                Variable = diagnosticsListVar,
                                                Value = new(context => {
                                                    var list = DeserializeList<ProviderAttemptDiagnostic>(diagnosticsListVar.Get(context));
                                                    var newList = new List<ProviderAttemptDiagnostic>(list);
                                                    newList.Add(new ProviderAttemptDiagnostic
                                                    {
                                                        ProviderName = currentProviderVar.Get(context) ?? "",
                                                        AttemptNumber = 0,
                                                        Succeeded = false,
                                                        CircuitBreakerSkipped = true,
                                                        StartedAtUtc = DateTime.UtcNow,
                                                        ErrorMessage = "Circuit breaker is open"
                                                    });
                                                    return JsonSerializer.Serialize(newList);
                                                })
                                            }, "Diag: CB Skip")
                                        }
                                    }, "Record CB Skip"),
                                    // Circuit breaker is CLOSED or HALF_OPEN → proceed
                                    Else = WithLabel(new Sequence
                                    {
                                        Id = "CBClosed",
                                        Name = "CB Closed",
                                        Activities =
                                        {
                                            // ── 3b. Check the PER-CALL budget ──
                                            // Per-call only — see SetupBudget above for why,
                                            // and for where the cumulative ceiling actually
                                            // lives (RunningSpendBudgetGuard, server-side).
                                            WithLabel(new If
                                            {
                                                Id = "CheckBudget",
                                                Name = "Budget Exhausted?",
                                                Condition = new(context => {
                                                    var budgetJson = budgetStateVar.Get(context);
                                                    return IsBudgetExhausted(budgetJson);
                                                }),
                                                // Budget exhausted → skip
                                                Then = WithLabel(new Sequence
                                                {
                                                    Id = "RecordBudgetSkip",
                                                    Name = "Record Budget Skip",
                                                    Activities =
                                                    {
                                                        WithLabel(new SetVariable
                                                        {
                                                            Id = "DiagBudgetSkip",
                                                            Name = "Diag: Budget Skip",
                                                            Variable = diagnosticsListVar,
                                                            Value = new(context => {
                                                                var list = DeserializeList<ProviderAttemptDiagnostic>(diagnosticsListVar.Get(context));
                                                                var newList = new List<ProviderAttemptDiagnostic>(list);
                                                                newList.Add(new ProviderAttemptDiagnostic
                                                                {
                                                                    ProviderName = currentProviderVar.Get(context) ?? "",
                                                                    AttemptNumber = 0,
                                                                    Succeeded = false,
                                                                    BudgetExhausted = true,
                                                                    StartedAtUtc = DateTime.UtcNow,
                                                                    ErrorMessage = "Budget exhausted"
                                                                });
                                                                return JsonSerializer.Serialize(newList);
                                                            })
                                                        }, "Diag: Budget Skip")
                                                    }
                                                }, "Record Budget Skip"),
                                                // Budget OK → resolve tools and call
                                                // (System prompt is already resolved by ResolveAgentConfigActivity)
                                                Else = WithLabel(new Sequence
                                                {
                                                    Id = "BudgetOk",
                                                    Name = "Budget OK",
                                                    Activities =
                                                    {
                                                        // ── Resolve tools ──
                                                        WithLabel(new SetVariable
                                                        {
                                                            Id = "ResolveTools",
                                                            Name = "Resolve Tools",
                                                            Variable = resolvedToolsJsonVar,
                                                            Value = new(context => {
                                                                var raw = inputVar.Get(context);
                                                                var input = ParseInput(raw);
                                                                if (input.ToolNames == null || input.ToolNames.Count == 0)
                                                                    return "";
                                                                return JsonSerializer.Serialize(input.ToolNames);
                                                            })
                                                        }, "Resolve Tools"),

                                                        // ── Call LLM with retry loop ──
                                                        BuildRetryLoop(
                                                            inputVar,
                                                            taskPromptVar,
                                                            agentRoleVar,
                                                            actionVar,
                                                            variablesJsonVar,
                                                            registryMaxTokensVar,
                                                            currentProviderVar,
                                                            resolvedSystemPromptVar,
                                                            systemPromptSha256Var,
                                                            resolvedToolsJsonVar,
                                                            attemptNumberVar,
                                                            maxRetriesVar,
                                                            successVar,
                                                            lastDiagnosticVar,
                                                            lastResponseVar,
                                                            diagnosticsListVar,
                                                            circuitBreakerStatesVar,
                                                            budgetStateVar,
                                                            workflowOutputVar,
                                                            enableToolLoopVar,
                                                            toolLoopConfigJsonVar,
                                                            tenantIdVar,
                                                            documentTypeVar,
                                                            issueIdVar,
                                                            repositoryVar,
                                                            providerChainVar)
                                                    }
                                                }, "Budget OK")
                                            }, "Budget Exhausted?")
                                        }
                                    }, "CB Closed")
                                }, "Circuit Breaker Open?")
                            }
                        }, "Try Provider")
                    }, "Already Succeeded?")
                }
            }, "Provider Iteration")
        };
        forEachProviders.SetDisplayText("For Each Provider");

        // 5. Check if call succeeded
        var failureCheck = new FlowDecision(context => successVar.Get(context))
        {
            Id = "FailureCheck",
            Name = "Call Succeeded?"
        };
        failureCheck.SetDisplayText("Call Succeeded?");

        // 5a. Build failure output (all providers failed)
        var buildFailureOutput = new SetVariable
        {
            Id = "BuildFailureOutput",
            Name = "Build Failure Output",
            Variable = workflowOutputVar,
            Value = new(context => {
                var diagnostics = DeserializeList<ProviderAttemptDiagnostic>(diagnosticsListVar.Get(context));
                // Port of Desktop #540: a model Tamma refused says why and how to use it anyway.
                var refused = diagnostics.FirstOrDefault(d => d.FailureCode == DiagnosticFailureCodes.ModelRefused
                                                              && !string.IsNullOrWhiteSpace(d.ErrorMessage));
                var held = diagnostics.FirstOrDefault(d => d.NoFailover);
                var output = new LlmCallWorkflowOutput
                {
                    Success = false,
                    ErrorMessage = held is not null
                        ? HeldMessage(held)
                        : refused is null
                        ? "All providers in the chain failed"
                        : $"All providers in the chain failed. {refused.ErrorMessage}",
                    TotalDurationMs = diagnostics.Sum(d => d.DurationMs),
                    Diagnostics = diagnostics
                };
                return JsonSerializer.Serialize(output, SerializerOptions);
            })
        };
        buildFailureOutput.SetDisplayText("Build Failure Output");

        // 6. Set workflow outputs for parent consumption
        var setOutputs = new Sequence
        {
            Id = "SetOutputs",
            Name = "Set Outputs",
            Activities =
            {
                // Reviews on another provider than the author: record which provider reviewed.
                WithLabel(new Tamma.Activities.LlmCall.RecordReviewerProviderActivity
                {
                    Id = "RecordReviewerProvider",
                    Name = "Record Reviewer Provider",
                    AuthorProvider = new(context => avoidProviderVar.Get(context) ?? ""),
                    ProviderUsed = new(context => SafeDeserialize<LlmCallWorkflowOutput>(workflowOutputVar.Get(context))?.SuccessfulProvider ?? ""),
                    ModelUsed = new(context => SafeDeserialize<LlmCallWorkflowOutput>(workflowOutputVar.Get(context)) is { } o
                        ? (!string.IsNullOrWhiteSpace(o.ModelUsed) ? o.ModelUsed : o.ModelResolved ?? "") : ""),
                    ProviderChain = new(context => providerChainVar.Get(context) is ICollection<string> c ? c.ToList() : new List<string>()),
                    TenantId = new(context => tenantIdVar.Get(context) ?? ""),
                    IssueId = new(context => issueIdVar.Get(context) ?? ""),
                    Role = new(context => agentRoleVar.Get(context) ?? ""),
                }, "Record Reviewer Provider"),
                WithLabel(new SetOutput
                {
                    Id = "OutputSuccess",
                    Name = "Output: success",
                    OutputName = new("success"),
                    OutputValue = new(context => (object)successVar.Get(context))
                }, "Output: success"),
                WithLabel(new SetOutput
                {
                    Id = "OutputWorkflowOutput",
                    Name = "Output: workflowOutput",
                    OutputName = new("workflowOutput"),
                    OutputValue = new(context => (object)(workflowOutputVar.Get(context) ?? "{}"))
                }, "Output: workflowOutput"),
                WithLabel(new SetOutput
                {
                    Id = "OutputLlmResponse",
                    Name = "Output: llmResponse",
                    OutputName = new("llmResponse"),
                    OutputValue = new(context =>
                    {
                        var outputJson = workflowOutputVar.Get(context);
                        var output = SafeDeserialize<LlmCallWorkflowOutput>(outputJson);
                        return (object)(output?.ResponseText ?? "");
                    })
                }, "Output: llmResponse"),
                WithLabel(new SetOutput
                {
                    Id = "OutputProviderUsed",
                    Name = "Output: providerUsed",
                    OutputName = new("providerUsed"),
                    OutputValue = new(context =>
                    {
                        var outputJson = workflowOutputVar.Get(context);
                        var output = SafeDeserialize<LlmCallWorkflowOutput>(outputJson);
                        return (object)(output?.SuccessfulProvider ?? "");
                    })
                }, "Output: providerUsed"),
                WithLabel(new SetOutput
                {
                    Id = "OutputCostUsd",
                    Name = "Output: costUsd",
                    OutputName = new("costUsd"),
                    OutputValue = new(context =>
                    {
                        var outputJson = workflowOutputVar.Get(context);
                        var output = SafeDeserialize<LlmCallWorkflowOutput>(outputJson);
                        return (object)(output?.EstimatedCostUsd ?? 0m);
                    })
                }, "Output: costUsd"),
                WithLabel(new SetOutput
                {
                    Id = "OutputTokensUsed",
                    Name = "Output: tokensUsed",
                    OutputName = new("tokensUsed"),
                    OutputValue = new(context =>
                    {
                        var outputJson = workflowOutputVar.Get(context);
                        var output = SafeDeserialize<LlmCallWorkflowOutput>(outputJson);
                        return (object)(output?.TotalTokens ?? 0);
                    })
                }, "Output: tokensUsed"),
                WithLabel(new SetOutput
                {
                    Id = "OutputToolLoopTokens",
                    Name = "Output: toolLoopTokens",
                    OutputName = new("toolLoopTokens"),
                    OutputValue = new(context =>
                    {
                        var outputJson = workflowOutputVar.Get(context);
                        var output = SafeDeserialize<LlmCallWorkflowOutput>(outputJson);
                        return (object)(output?.ToolLoopTokens ?? 0);
                    })
                }, "Output: toolLoopTokens"),
                WithLabel(new SetOutput
                {
                    Id = "OutputToolLoopTurns",
                    Name = "Output: toolLoopTurns",
                    OutputName = new("toolLoopTurns"),
                    OutputValue = new(context =>
                    {
                        var outputJson = workflowOutputVar.Get(context);
                        var output = SafeDeserialize<LlmCallWorkflowOutput>(outputJson);
                        return (object)(output?.ToolLoopTurns ?? 0);
                    })
                }, "Output: toolLoopTurns"),
                WithLabel(new SetOutput
                {
                    Id = "OutputToolLoopExhausted",
                    Name = "Output: toolLoopExhausted",
                    OutputName = new("toolLoopExhausted"),
                    OutputValue = new(context =>
                    {
                        var outputJson = workflowOutputVar.Get(context);
                        var output = SafeDeserialize<LlmCallWorkflowOutput>(outputJson);
                        return (object)(output?.ToolLoopExhausted ?? false);
                    })
                }, "Output: toolLoopExhausted"),
                // Story 39-9 (D10) — surface the content-validation wire block back to
                // the caller (empty when no validator ran). Additive output.
                WithLabel(new SetOutput
                {
                    Id = "OutputContentValidation",
                    Name = "Output: contentValidation",
                    OutputName = new("contentValidation"),
                    OutputValue = new(context => (object)(contentValidationVar.Get(context) ?? ""))
                }, "Output: contentValidation")
            }
        };
        setOutputs.SetDisplayText("Set Outputs");

        // ============================================================
        // Flowchart
        // ============================================================
        builder.Root = new Flowchart
        {
            Id = "LlmCallFlowchart",
            Start = initInputs,
            Activities =
            {
                initInputs, resolveConventions, mergeConventionsIntoVariables,
                resolvePrompt, setupBudget, resolveAgentConfig, readUsableProviders, readProviderChain, resolveChain,
                checkConcurrency, concurrencyDelay,
                forEachProviders, failureCheck, buildFailureOutput, setOutputs
            },
            Connections =
            {
                // InitInputs → Resolve Conventions → Merge Conventions → Resolve Prompt → Setup Budget
                Connect(initInputs, resolveConventions),
                Connect(resolveConventions, mergeConventionsIntoVariables),
                Connect(mergeConventionsIntoVariables, resolvePrompt),
                Connect(resolvePrompt, setupBudget),

                // Setup Budget → Resolve Agent Config (DB lookup)
                Connect(setupBudget, resolveAgentConfig),

                // Resolve Agent Config → Resolve Provider Chain
                Connect(resolveAgentConfig, readUsableProviders),
                Connect(readUsableProviders, readProviderChain),
                Connect(readProviderChain, resolveChain),

                // Resolve Provider Chain → Check Concurrency
                Connect(resolveChain, checkConcurrency),

                // Check Concurrency → [OK] → For Each Provider
                ConnectOutcome(checkConcurrency, "OK", forEachProviders),

                // Check Concurrency → [AtLimit] → Delay → re-check (loop)
                ConnectOutcome(checkConcurrency, "AtLimit", concurrencyDelay),
                Connect(concurrencyDelay, checkConcurrency),

                // For Each Provider → Call Succeeded?
                Connect(forEachProviders, failureCheck),

                // Call Succeeded? Yes → Set Outputs
                ConnectOutcome(failureCheck, "True", setOutputs),

                // Call Succeeded? No → Build Failure Output → Set Outputs
                ConnectOutcome(failureCheck, "False", buildFailureOutput),
                Connect(buildFailureOutput, setOutputs)
            }
        };
    }

    /// <summary>
    /// Builds a retry loop for calling a single LLM provider.
    /// Uses a While activity that retries on transient failures up to MaxRetries.
    /// </summary>
    private static While BuildRetryLoop(
        Variable<string> inputVar,
        Variable<string> taskPromptVar,
        Variable<string> agentRoleVar,
        Variable<string> actionVar,
        Variable<string> variablesJsonVar,
        Variable<int> registryMaxTokensVar,
        Variable<string> currentProviderVar,
        Variable<string> resolvedSystemPromptVar,
        Variable<string> systemPromptSha256Var,
        Variable<string> resolvedToolsJsonVar,
        Variable<int> attemptNumberVar,
        Variable<int> maxRetriesVar,
        Variable<bool> successVar,
        Variable<string> lastDiagnosticVar,
        Variable<string> lastResponseVar,
        Variable<string> diagnosticsListVar,
        Variable<string> circuitBreakerStatesVar,
        Variable<string> budgetStateVar,
        Variable<string> workflowOutputVar,
        Variable<bool> enableToolLoopVar,
        Variable<string> toolLoopConfigJsonVar,
        Variable<string> tenantIdVar,
        Variable<string> documentTypeVar,
        Variable<string> issueIdVar,
        Variable<string> repositoryVar,
        Variable<object> providerChainVar)
    {
        var whileLoop = new While((string?)null);
        whileLoop.Id = "RetryLoop";
        whileLoop.Name = "Retry Loop";
        whileLoop.SetDisplayText("Retry Loop");
        whileLoop.Condition = new Input<bool>(context =>
            !successVar.Get(context) &&
            attemptNumberVar.Get(context) <= maxRetriesVar.Get(context));

        // Build the retry loop body
        var retryCheckIf = new If
        {
            Id = "RetryCheck",
            Name = "Transient Error?",
            Condition = new(context =>
            {
                var diagJson = context.GetVariable<string>("LastDiagnostic") ?? "";
                if (string.IsNullOrWhiteSpace(diagJson)) return false;
                try
                {
                    var diag = JsonSerializer.Deserialize<ProviderAttemptDiagnostic>(diagJson);
                    if (diag == null) return false;
                    // Port of tamma-desktop #598: a retry would run the changes again.
                    if (diag.NoFailover) return false;
                    var code = diag.HttpStatusCode;
                    return code == 429 || code == 502 || code == 503 || code == 504 || code == 0;
                }
                catch { return false; }
            }),
            Then = WithLabel(new SetVariable
            {
                Id = "IncrementAttempt",
                Name = "Increment Attempt",
                Variable = attemptNumberVar,
                Value = new(context => attemptNumberVar.Get(context) + 1)
            }, "Increment Attempt"),
            Else = WithLabel(new SetVariable
            {
                Id = "ExhaustAttempts",
                Name = "Exhaust Attempts",
                Variable = attemptNumberVar,
                Value = new(context => maxRetriesVar.Get(context) + 1)
            }, "Exhaust Attempts")
        };
        retryCheckIf.SetDisplayText("Transient Error?");

        var successCheckIf = new If
        {
            Id = "SuccessCheck",
            Name = "LLM Succeeded?",
            Condition = new(context =>
            {
                var diagJson = context.GetVariable<string>("LastDiagnostic") ?? "";
                if (string.IsNullOrWhiteSpace(diagJson)) return false;
                try
                {
                    var diag = JsonSerializer.Deserialize<ProviderAttemptDiagnostic>(diagJson);
                    return diag?.Succeeded == true;
                }
                catch { return false; }
            }),
            Then = WithLabel(new Sequence
            {
                Id = "RecordSuccess",
                Name = "Record Success",
                Activities =
                {
                    WithLabel(new SetVariable
                    {
                        Id = "SetSuccessTrue",
                        Name = "Set Success",
                        Variable = successVar,
                        Value = new(true)
                    }, "Set Success"),
                    WithLabel(new SetVariable
                    {
                        Id = "BuildSuccessOutput",
                        Name = "Build Success Output",
                        Variable = workflowOutputVar,
                        Value = new(context =>
                        {
                            var respJson = context.GetVariable<string>("LastResponse") ?? "{}";
                            var resp = SafeDeserialize<NormalizedLlmResponse>(respJson);
                            var budgetJson2 = budgetStateVar.Get(context);
                            var budget = SafeDeserialize<BudgetState>(budgetJson2);
                            var allDiags = DeserializeList<ProviderAttemptDiagnostic>(diagnosticsListVar.Get(context));

                            // Read tool loop output variables (set by CallLlmInlineActivity when EnableToolLoop=true)
                            var toolLoopTokens = context.GetVariable<int?>("ToolLoopTokens") ?? 0;
                            var toolLoopTurns = context.GetVariable<int?>("ToolLoopTurns") ?? 0;
                            var toolLoopExhausted = context.GetVariable<bool?>("ToolLoopExhausted") ?? false;

                            var output = new LlmCallWorkflowOutput
                            {
                                Success = true,
                                ResponseText = resp?.ResponseText,
                                SuccessfulProvider = currentProviderVar.Get(context),
                                ModelUsed = resp?.Model,
                                ModelResolved = resp?.ModelResolved,
                                PromptTokens = resp?.PromptTokens ?? 0,
                                CompletionTokens = resp?.CompletionTokens ?? 0,
                                TotalTokens = (resp?.PromptTokens ?? 0) + (resp?.CompletionTokens ?? 0),
                                EstimatedCostUsd = budget?.SpentUsd ?? 0,
                                TotalDurationMs = allDiags.Sum(d => d.DurationMs),
                                Diagnostics = allDiags,
                                ToolCalls = resp?.ToolCalls,
                                ToolLoopTokens = toolLoopTokens,
                                ToolLoopTurns = toolLoopTurns,
                                ToolLoopExhausted = toolLoopExhausted
                            };
                            return JsonSerializer.Serialize(output, SerializerOptions);
                        })
                    }, "Build Success Output")
                }
            }, "Record Success"),
            Else = WithLabel(new Sequence
            {
                Id = "HandleRetry",
                Name = "Handle Retry",
                Activities = { retryCheckIf }
            }, "Handle Retry")
        };
        successCheckIf.SetDisplayText("LLM Succeeded?");

        var loopBody = new Sequence
        {
            Id = "RetryLoopBody",
            Name = "Retry Loop Body",
            Activities =
            {
                WithLabel(new CallLlmInlineActivity
                {
                    Id = "CallLlm",
                    Name = "Call LLM",
                    InputJsonProp = new(context => inputVar.Get(context)),
                    ProviderNameProp = new(context => currentProviderVar.Get(context)),
                    SystemPromptProp = new(context => resolvedSystemPromptVar.Get(context)),
                    // The API uses the text the prompt was rendered with, also after a prompt store refresh.
                    SystemPromptSha256Prop = new(context => systemPromptSha256Var.Get(context)),
                    ToolsJsonProp = new(context => resolvedToolsJsonVar.Get(context)),
                    AttemptNumberProp = new(context => attemptNumberVar.Get(context)),
                    EnableToolLoopProp = new(context => enableToolLoopVar.Get(context)),
                    ToolLoopConfigJsonProp = new(context => toolLoopConfigJsonVar.Get(context)),
                    // Story 32-3 (AC3) — thread the tenant id for BYOK credential
                    // resolution (same pattern as the prompt/convention steps).
                    TenantIdProp = new(context => tenantIdVar.Get(context)),
                    // Typed-dispatch fix — thread the registry-rendered prompt +
                    // role/action/variables + registry MaxTokens so the wire
                    // request carries them on typed dispatches (where InputJson
                    // is empty). BuildLlmCallRequest prefers these when present
                    // and keeps the legacy InputJson mapping otherwise.
                    AgentRoleProp = new(context => agentRoleVar.Get(context)),
                    ActionProp = new(context => actionVar.Get(context)),
                    RenderedPromptProp = new(context => taskPromptVar.Get(context)),
                    // Port of tamma-desktop #621 — earlier attempts that changed only the
                    // workspace and ran out are carried on from their records.
                    HandoverProp = new(context => Handovers(diagnosticsListVar.Get(context))),
                    VariablesJsonProp = new(context => variablesJsonVar.Get(context)),
                    RegistryMaxTokensProp = new(context => registryMaxTokensVar.Get(context)),
                    // Story 39-9 (D10) — thread the additive/optional repair-ring inputs.
                    DocumentTypeProp = new(context => documentTypeVar.Get(context)),
                    IssueIdProp = new(context => issueIdVar.Get(context)),
                    RepositoryProp = new(context => repositoryVar.Get(context))
                }, "Call LLM"),
                WithLabel(new RecordDiagnosticsInlineActivity
                {
                    Id = "RecordDiagnostics",
                    Name = "Record Diagnostics",
                    ProviderNameProp = new(context => currentProviderVar.Get(context)),
                    DiagnosticsListJsonProp = new(context => diagnosticsListVar.Get(context)),
                    CircuitBreakerStatesJsonProp = new(context => circuitBreakerStatesVar.Get(context)),
                    BudgetStateJsonProp = new(context => budgetStateVar.Get(context)),
                    // Port of tamma-desktop #630: provider health goes to the tenant's Orchestrator.
                    ProviderChainProp = new(context => providerChainVar.Get(context)),
                    TenantIdProp = new(context => tenantIdVar.Get(context))
                }, "Record Diagnostics"),
                successCheckIf
            }
        };
        loopBody.SetDisplayText("Retry Loop Body");

        whileLoop.Body = loopBody;
        return whileLoop;
    }

    // ================================================================
    // Flowchart helpers
    // ================================================================

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));

    // ================================================================
    // Helper methods (static, used in expression lambdas)
    // ================================================================

    /// <summary>The records of the attempts handed over to the next provider (port of
    /// tamma-desktop #621), in order, or null when there are none.</summary>
    internal static string? Handovers(string? diagnosticsJson)
    {
        var records = DeserializeList<ProviderAttemptDiagnostic>(diagnosticsJson)
            .Select(d => d.Handover).Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
        return records.Count == 0 ? null : string.Join("\n\n", records.Select(r => r!.Trim()));
    }

    /// <summary>The attempt that failed after a change (port of tamma-desktop #598), or null.</summary>
    internal static ProviderAttemptDiagnostic? HeldAfterChange(string? diagnosticsJson)
        => DeserializeList<ProviderAttemptDiagnostic>(diagnosticsJson).FirstOrDefault(d => d.NoFailover);

    /// <summary>Why the chain stopped at <paramref name="held"/>, in plain words.</summary>
    internal static string HeldMessage(ProviderAttemptDiagnostic held)
    {
        var tools = held.ChangedTools is { Count: > 0 } t ? string.Join(", ", t) : "a tool";
        return $"{held.ProviderName} failed after running {tools}, which may have changed something, "
            + $"so the call is not run again on this or another provider; check its result. {held.ErrorMessage}".TrimEnd();
    }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Serialize the caller's template <paramref name="inputVariables"/>, injecting
    /// <c>role</c> (every template uses <c>{{role}}</c>) and a <c>conventions</c>
    /// placeholder when absent. <c>conventions</c> is overwritten downstream by the
    /// ResolveConventionsActivity result; the placeholder serves callers that bypass
    /// that activity (or use the empty-action path).
    /// <para>
    /// Never mutates <paramref name="inputVariables"/>: an in-process DispatchWorkflow
    /// hands this child the caller's own dictionary instance, which the parent still
    /// holds in its activity state. Writing into it while the parent commits races the
    /// parent's state serialization ("Collection was modified"), so the parent's first
    /// commit fails, its wait bookmark is never persisted, and the parent hangs forever
    /// once this child completes (the nightly Gitea engine-E2E flake).
    /// </para>
    /// </summary>
    internal static string BuildVariablesJson(
        IDictionary<string, object> inputVariables, string defaultRole, string legacyConventions)
    {
        var variables = new Dictionary<string, object>(inputVariables);
        variables.TryAdd("role", defaultRole);
        variables.TryAdd("conventions", legacyConventions);
        return JsonSerializer.Serialize(variables);
    }

    private static LlmCallWorkflowInput ParseInput(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new LlmCallWorkflowInput();

        try
        {
            return JsonSerializer.Deserialize<LlmCallWorkflowInput>(json) ?? new LlmCallWorkflowInput();
        }
        catch
        {
            return new LlmCallWorkflowInput();
        }
    }

    /// <summary>
    /// The live "Circuit Breaker Open?" gate. Reads the run's own breaker states (they start
    /// empty in each LlmCall instance) through <see cref="Tamma.Activities.LlmCall.CheckCircuitBreakerActivity.IsOpen"/>,
    /// so an account refusal's 30-minute hold keeps the provider out, not only the cooldown.
    /// The tenant's breaker (and a person's reset or re-run lifting it) is read by the API
    /// when it builds the chain for each call (ProviderSelectionService), not here.
    /// </summary>
    internal static bool IsCircuitBreakerOpen(string? provider, string? statesJson, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(statesJson))
            return false;

        try
        {
            var states = JsonSerializer.Deserialize<Dictionary<string, CircuitBreakerState>>(statesJson);
            if (states == null || !states.TryGetValue(provider, out var state))
                return false;
            return Tamma.Activities.LlmCall.CheckCircuitBreakerActivity.IsOpen(state, nowUtc ?? DateTime.UtcNow);
        }
        catch
        {
            // SECURITY FIX: Fail closed. If we can't check the circuit breaker,
            // deny the request rather than allowing it through a broken safety check.
            return true;
        }
    }

    internal static bool IsBudgetExhausted(string? budgetJson)
    {
        if (string.IsNullOrWhiteSpace(budgetJson)) return false;

        try
        {
            var budget = JsonSerializer.Deserialize<BudgetState>(budgetJson);
            return budget?.IsExhausted == true;
        }
        catch
        {
            // SECURITY FIX: Fail closed. If we can't check the budget,
            // deny the request rather than allowing unchecked spending.
            return true;
        }
    }

    private static List<T> DeserializeList<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<T>();

        try
        {
            return JsonSerializer.Deserialize<List<T>>(json) ?? new List<T>();
        }
        catch
        {
            return new List<T>();
        }
    }

    private static T? SafeDeserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch
        {
            return null;
        }
    }
}
