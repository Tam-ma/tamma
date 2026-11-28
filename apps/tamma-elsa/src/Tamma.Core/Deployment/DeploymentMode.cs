namespace Tamma.Core.Deployment;

/// <summary>Wire tokens for the deployment workflow's approval gate.</summary>
public static class DeploymentMode
{
    public const string Business = "business";
    public const string Dev = "dev";

    public static string Resolve(string? workflowInput) =>
        workflowInput?.Trim().ToLowerInvariant() switch
        {
            "single-user" or "singleuser" or "single_user" or "dev" => Dev,
            _ => Business
        };
}
