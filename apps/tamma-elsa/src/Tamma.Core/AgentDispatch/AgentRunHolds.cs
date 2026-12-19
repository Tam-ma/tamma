namespace Tamma.Core.AgentDispatch;

/// <summary>
/// Why an agent run waits on its re-run bookmark (one bookmark name serves every kind): the
/// engine says which hold a person's re-run answered, so the API acts only on its own kind
/// (tamma-desktop #897: only a run held for its provider lifts the tenant's refusal holds).
/// </summary>
public static class AgentRunHolds
{
    /// <summary>Held because no provider could take the task (the model is not available to the key).</summary>
    public const string ProviderLimit = "provider_limit";

    /// <summary>Held on a question about a program the agent could not install.</summary>
    public const string MissingTool = "missing_tool";

    /// <summary>Held on the agent's own question to a person.</summary>
    public const string Question = "question";
}
