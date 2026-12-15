using Microsoft.Extensions.Configuration;

namespace Tamma.Activities.ADL;

/// <summary>
/// The operator's force-flag for the production approval wait (<c>Deployment:RequireProdApproval</c>).
/// A run needs the wait when it asked for it OR the operator requires it, whatever started the run
/// (the ADL loop, the API, onboarding, chat). Like the run's own flag, the operator's can only add
/// a wait, never remove one.
/// </summary>
public static class ProdApprovalPolicy
{
    public const string ConfigKey = "Deployment:RequireProdApproval";

    public static bool Required(bool requested, IConfiguration? configuration)
        => requested || (configuration?.GetValue<bool>(ConfigKey) ?? false);
}
