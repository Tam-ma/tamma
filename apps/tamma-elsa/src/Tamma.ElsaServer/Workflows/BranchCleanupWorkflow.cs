using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Models;
using Tamma.Activities.BranchCleanup;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// branch-cleanup — a scheduled flow that deletes the Tamma branches (<c>tamma/</c>, and the
/// older <c>adl/</c>) of one repository that are no longer needed. Fixed rules, no model
/// calls (see <see cref="Tamma.Core.Git.BranchCleanupPolicy"/>).
///
/// <para>Started by a tenant schedule (<c>scheduled_triggers</c>, definition id
/// <c>branch-cleanup</c>, input <c>{"repository":"owner/name"}</c>); the scheduler adds
/// <c>tenantId</c>. Can also be started by hand with the same inputs.</para>
/// </summary>
public class BranchCleanupWorkflow : WorkflowBase
{
    public const string DefinitionId = "branch-cleanup";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Branch Cleanup";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description =
            "Deletes Tamma branches whose PR merged, whose PR closed more than 7 days ago, or that have no PR and no commit in 30 days. Keeps anything a human committed to, with an open PR, used by a running flow, or unsure.";

        var repository = builder.WithVariable<string>("Repository", string.Empty).Persisted();
        // Named TenantId so the engine event drain stamps the events on the tenant.
        var tenantId = builder.WithVariable<string>("TenantId", string.Empty).Persisted();
        var deleted = builder.WithVariable<int>("Deleted", 0).Persisted();
        var kept = builder.WithVariable<int>("Kept", 0).Persisted();

        var readRepository = new SetVariable
        {
            Id = "ReadRepository",
            Name = "Read Repository",
            Variable = repository,
            Value = new Input<object?>(ctx => ReadString(ctx.GetInput<object?>("repository"))),
        };

        var readTenant = new SetVariable
        {
            Id = "ReadTenant",
            Name = "Read Tenant",
            Variable = tenantId,
            Value = new Input<object?>(ctx => ReadString(ctx.GetInput<object?>("tenantId"))),
        };

        var cleanUp = new BranchCleanupActivity
        {
            Id = "CleanUpBranches",
            Name = "Clean Up Branches",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Deleted = new Output<int>(deleted),
            Kept = new Output<int>(kept),
        };

        builder.Root = new Sequence
        {
            Activities =
            {
                readRepository,
                readTenant,
                cleanUp,
            },
        };
    }

    /// <summary>Schedule inputs arrive as <see cref="System.Text.Json.JsonElement"/>s; manual
    /// runs as strings.</summary>
    internal static string ReadString(object? raw) => raw switch
    {
        string s => s.Trim(),
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } e => e.GetString()?.Trim() ?? string.Empty,
        _ => string.Empty,
    };
}
