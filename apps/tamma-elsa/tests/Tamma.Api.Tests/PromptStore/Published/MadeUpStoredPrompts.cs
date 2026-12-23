using Microsoft.Extensions.DependencyInjection;
using Moq;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.PromptStore.Published;

/// <summary>
/// The real <see cref="StoredPromptReader"/> over made-up Orchestrator prompts, with tenant overrides kept in memory. A
/// tenant's override is only found by a scope bound to that tenant, as in the database.
/// </summary>
internal sealed class MadeUpStoredPrompts
{
    public const string System = "Made-up system prompt of the orchestrator.";
    public const string Decide = "Made-up decision.\n[request]{{request}}[/request]\n[facts]{{reviewFacts}}[/facts]\n"
        + "[lineage]{{lineage}}[/lineage]\n[rules]{{acceptanceRules}}[/rules]\n[level]{{autonomyLevel}}[/level]";
    public const string Escalation = "Made-up escalation.\n{{escalationId}} {{issueId}} {{outcome}}\n[lineage]{{lineage}}[/lineage]";
    public const string Summarize = "Made-up summary task.\n[messages]\n{{messages}}\n[/messages]";

    private readonly SignedPromptStore _store = new();
    private readonly InMemoryKeptPrompts _kept = new();
    private readonly PublishedPromptState _state = new();
    private long _seq;

    public MadeUpStoredPrompts(bool published = true)
    {
        if (published) Publish();
        Reader = new StoredPromptReader(new ServiceCollection()
            .AddScoped<ITenantContext, Ambient>()
            .AddScoped(sp => new PromptStoreService(Repository(sp.GetRequiredService<ITenantContext>()), _state, kept: _kept))
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }

    public IStoredPromptReader Reader { get; }

    /// <summary>By tenant, scope and action.</summary>
    public Dictionary<(Guid Tenant, string Scope, string? Action), PromptOverride> Overrides { get; } = [];

    /// <summary>Publishes the prompts with these changes. A null text leaves the prompt out.</summary>
    public void Publish(params (string Name, string? Body)[] changes)
    {
        var files = new Dictionary<string, string?>
        {
            ["orchestrator/_system"] = System, ["orchestrator/decide-acceptance"] = Decide, ["orchestrator/decide-escalation"] = Escalation,
            ["orchestrator/summarize-conversation"] = Summarize,
        };
        foreach (var (name, body) in changes) files[name] = body;
        _store.Publish(++_seq, files.Where(f => f.Value is not null).ToDictionary(f => f.Key, f => SignedPromptStore.File(f.Value!, extra: f.Key switch
        {
            "orchestrator/decide-acceptance" => "variables: request, reviewFacts, lineage, acceptanceRules, autonomyLevel\nenableTools: true\nmaxTokens: 4096\n",
            "orchestrator/decide-escalation" => "variables: escalationId, issueId, outcome, lineage\nenableTools: true\nmaxTokens: 4096\n",
            "orchestrator/summarize-conversation" => "variables: messages\nenableTools: false\nmaxTokens: 2048\n",
            _ => "",
        })));
        MadeUpPrompts.Read(_store, _state, _kept);
    }

    public void Override(Guid tenant, string? action, string template, string? systemPrompt = null)
        => Overrides[(tenant, action is null ? "role-system" : "role-action", action)] = new PromptOverride
        {
            TenantId = tenant, Role = "orchestrator", Action = action, Template = template, SystemPrompt = systemPrompt, MaxTokens = 2048,
        };

    private IPromptRepository Repository(ITenantContext context)
    {
        var repository = new Mock<IPromptRepository>(MockBehavior.Strict);
        repository.Setup(r => r.GetByTenantAsync(It.IsAny<Guid>(), It.IsAny<string>(), "orchestrator", It.IsAny<string?>()))
            .ReturnsAsync((Guid tenant, string scope, string? _, string? action) => context.TenantId == tenant
                ? Overrides.GetValueOrDefault((tenant, scope, action))
                : throw new InvalidOperationException("The requested tenant must match the bound tenant."));
        return repository.Object;
    }

    private sealed class Ambient : ITenantContext
    {
        public Guid? TenantId { get; private set; }
        public void SetTenantId(Guid tenantId) => TenantId = tenantId;
        public void ClearTenantId() => TenantId = null;
    }
}
