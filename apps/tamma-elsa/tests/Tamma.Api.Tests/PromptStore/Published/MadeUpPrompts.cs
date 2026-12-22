using Microsoft.Extensions.Logging.Abstractions;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.PromptStore.Published;

namespace Tamma.Api.Tests.PromptStore.Published;

/// <summary>
/// A made-up prompt for every typed role and action, published to a store signed with a test key and read back as the
/// API reads the real one. The texts only name their role and action.
/// </summary>
internal static class MadeUpPrompts
{
    public static string Task(string role, string action)
        => $"Made-up task {role}/{action}.\n\n[work_item]\n{{{{workItemJson}}}}\n[/work_item]\n{{{{contextFindings}}}}\n{{{{conventions}}}}\n";

    public static string System(string role) => $"Made-up text of {role}.\n";

    public static Dictionary<string, string> Files()
    {
        var files = new Dictionary<string, string>();
        foreach (var (role, actions) in RolePhaseMap.EligibleActions)
        {
            files[$"{role.ToWire()}/_system"] = SignedPromptStore.File(System(role.ToWire()));
            foreach (var action in actions)
                files[$"{role.ToWire()}/{action.ToWire()}"] = SignedPromptStore.File(
                    Task(role.ToWire(), action.ToWire()), extra: "variables: workItemJson, contextFindings, conventions\nmaxTokens: 4096\n");
        }
        return files;
    }

    /// <summary>The state after the API read a store with these files.</summary>
    public static PublishedPromptState State(IReadOnlyDictionary<string, string>? files = null)
    {
        var store = new SignedPromptStore();
        store.Publish(1, files ?? Files());
        return Read(store, new PublishedPromptState(), new InMemoryKeptPrompts());
    }

    /// <summary>Reads the store's current index into the state.</summary>
    public static PublishedPromptState Read(SignedPromptStore store, PublishedPromptState state, IKeptPrompts kept)
    {
        new PublishedPromptReader(store.Options, state, kept, NullLogger<PublishedPromptReader>.Instance, store)
            .RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
        return state;
    }
}
