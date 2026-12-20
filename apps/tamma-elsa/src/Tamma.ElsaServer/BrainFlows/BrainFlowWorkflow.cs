using Elsa.Workflows;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// A code handle on a Brain flow whose source of truth is its definition file
/// (<see cref="BrainFlowCatalog"/>): <see cref="Build"/> loads the flow's latest version, so the
/// type can still be named in code (allowlists, structure tests, <c>AddWorkflow&lt;T&gt;()</c>)
/// while the steps, wiring and policy values live in the file. No steps are built in C#.
/// </summary>
public abstract class BrainFlowWorkflow : WorkflowBase
{
    /// <summary>The flow's definition id (its folder under <c>flows/brain/definitions</c>).</summary>
    protected abstract string FlowId { get; }

    protected override void Build(IWorkflowBuilder builder)
    {
        var file = BrainFlowCatalog.Latest(FlowId);
        var workflow = BrainFlowLoader.Load(file);
        builder.DefinitionId = workflow.Identity.DefinitionId;
        builder.Name = workflow.WorkflowMetadata.Name ?? FlowId;
        builder.Description = workflow.WorkflowMetadata.Description ?? string.Empty;
        builder.Version = file.ElsaVersion;
        foreach (var variable in workflow.Variables)
            builder.Variables.Add(variable);
        builder.Root = workflow.Root;
        // The same version markers the seeder stamps on the rows it writes, so a run started from a
        // code registration (tests, the runner) reports and pins its flow version the same way.
        foreach (var (key, value) in StampsFor(file))
            builder.WithCustomProperty(key, value);
    }

    /// <summary>The custom properties a definition row of <paramref name="file"/> carries.</summary>
    public static IReadOnlyDictionary<string, object> StampsFor(BrainFlowFile file)
    {
        var stamps = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [BrainFlowKeys.FlowVersion] = file.Version.ToString(),
            [BrainFlowKeys.FileSha256] = file.Sha256,
            [BrainFlowKeys.RequiresEngine] = file.RequiresEngine.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (file.Subflows.Count > 0)
            stamps[BrainFlowKeys.Subflows] = System.Text.Json.JsonSerializer.Serialize(
                file.Subflows.ToDictionary(kv => kv.Key, kv => kv.Value.ToString()));
        return stamps;
    }

    /// <summary>The code handles of every Brain flow, by flow id.</summary>
    public static IReadOnlyDictionary<string, Func<IWorkflow>> Handles { get; } = new Dictionary<string, Func<IWorkflow>>(StringComparer.Ordinal)
    {
        [DesktopIssueCycleWorkflow.WorkflowDefinitionId] = () => new DesktopIssueCycleWorkflow(),
        [DesktopSubtaskWorkflow.WorkflowDefinitionId] = () => new DesktopSubtaskWorkflow(),
        [DesktopTriageWorkflow.WorkflowDefinitionId] = () => new DesktopTriageWorkflow(),
        [DesktopCodingWorkflow.WorkflowDefinitionId] = () => new DesktopCodingWorkflow(),
        [DesktopRequirementsWorkflow.WorkflowDefinitionId] = () => new DesktopRequirementsWorkflow(),
        [DesktopDebugWorkflow.WorkflowDefinitionId] = () => new DesktopDebugWorkflow(),
        [GitCommitPushWorkflow.WorkflowDefinitionId] = () => new GitCommitPushWorkflow(),
        [RepoHygieneWorkflow.WorkflowDefinitionId] = () => new RepoHygieneWorkflow(),
    };
}
