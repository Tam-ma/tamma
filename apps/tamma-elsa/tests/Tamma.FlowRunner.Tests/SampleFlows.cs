using System.Reflection;
using System.Text.Json.Nodes;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Models;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.FlowRunner.Tests;

/// <summary>
/// Small sample flows, written to a definitions folder for the tests. All share one plain loop
/// (prepare a step, hand it to the client or ask the person, advance) wired by name from the
/// activities' own inputs and outputs. They carry no limits, labels or other content of a real
/// flow. Their ids are the ones the bridge starts.
/// </summary>
internal static class SampleFlows
{
    public const string Version = "1.0.0";

    private static readonly System.Text.Json.JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly Lazy<string> s_folder = new(Write);

    /// <summary>The definitions folder: <c>&lt;id&gt;/1.0.0.json</c>.</summary>
    public static string Folder => s_folder.Value;

    private static string Write()
    {
        var folder = Path.Combine(NUnit.Framework.TestContext.CurrentContext.WorkDirectory, "sample-flows", "definitions");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);

        JsonObject Cycle(string id, bool child, params string[] subflows) => Build(id, typeof(DesktopCycleInitActivity),
            typeof(DesktopCyclePrepareStepActivity), typeof(DesktopCycleAdvanceActivity), typeof(DesktopCycleApplyHumanResponseActivity),
            typeof(DesktopCycleFinishActivity), new() { ["isChild"] = child, ["maxSteps"] = 100 }, subflows);
        JsonObject Repo(string id) => Build(id, typeof(RepoGitInitActivity), typeof(RepoGitPrepareStepActivity),
            typeof(RepoGitAdvanceActivity), null, typeof(RepoGitReportActivity), new() { ["workflowId"] = id });

        var flows = new[]
        {
            Repo(RepoGitPolicy.GitCommitPushId),
            Repo(RepoGitPolicy.RepoHygieneId),
            Cycle(DesktopCyclePolicy.RootWorkflowId, child: false, DesktopCyclePolicy.ChildWorkflowId, DesktopCodingPolicy.WorkflowId),
            Cycle(DesktopCyclePolicy.ChildWorkflowId, child: true),
            Build(DesktopCodingPolicy.WorkflowId, typeof(DesktopCodingInitActivity), typeof(DesktopCodingPrepareStepActivity),
                typeof(DesktopCodingAdvanceActivity), typeof(DesktopCodingApplyHumanResponseActivity), typeof(DesktopCodingFinishActivity)),
            Build(DesktopDebugPolicy.WorkflowId, typeof(DesktopDebugInitActivity), typeof(DesktopDebugPrepareStepActivity),
                typeof(DesktopDebugAdvanceActivity), typeof(DesktopDebugApplyHumanResponseActivity), typeof(DesktopDebugFinishActivity)),
            Build(DesktopTriagePolicy.WorkflowId, typeof(DesktopTriageInitActivity), typeof(DesktopTriagePrepareStepActivity),
                typeof(DesktopTriageAdvanceActivity), typeof(DesktopTriageApplyHumanResponseActivity), typeof(DesktopTriageFinishActivity)),
            Build(DesktopRequirementsPolicy.WorkflowId, typeof(DesktopRequirementsInitActivity), typeof(DesktopRequirementsPrepareStepActivity),
                typeof(DesktopRequirementsAdvanceActivity), typeof(DesktopRequirementsApplyHumanResponseActivity), typeof(DesktopRequirementsFinishActivity)),
        };
        foreach (var flow in flows)
        {
            var dir = Directory.CreateDirectory(Path.Combine(folder, flow["definitionId"]!.GetValue<string>()));
            File.WriteAllText(Path.Combine(dir.FullName, Version + ".json"), flow.ToJsonString(s_json));
        }
        return folder;
    }

    private static JsonObject Build(string id, Type init, Type prepare, Type advance, Type? apply, Type finish,
        Dictionary<string, JsonNode>? initInputs = null, params string[] subflows)
    {
        var step = typeof(WaitForDesktopStepActivity);
        var human = typeof(WaitForHumanResponseActivity);
        var activities = new List<(string Id, Type Type)>
        {
            ("Init", init), ("Prepare", prepare), ("Step", step), ("Human", human), ("Advance", advance), ("Finish", finish),
        };
        if (apply is not null) activities.Add(("Apply", apply));

        // One variable per output name; an input reads the variable of its name, when some step writes it.
        var variables = activities.SelectMany(a => Ports(a.Type, typeof(Output<>)))
            .GroupBy(p => p.Variable).ToDictionary(g => g.Key, g => g.First().TypeName);
        // What a flow without prepared waits (the repo flows) has to say itself.
        var waits = apply is not null ? new() : new Dictionary<string, JsonNode>
        {
            ["waitKind"] = "action_approval", ["optionsJson"] = RepoGitPolicy.ApprovalOptionsJson,
        };

        JsonObject Activity(string name, Type type)
        {
            var literals = name switch { "Init" => initInputs, "Human" => waits, _ => null } ?? new();
            var o = new JsonObject { ["id"] = name, ["type"] = "Tamma.BrainCell." + type.Name, ["version"] = 1 };
            foreach (var p in Ports(type, typeof(Output<>)))
                o[p.Name] = new JsonObject { ["typeName"] = p.TypeName, ["memoryReference"] = new JsonObject { ["id"] = p.Variable } };
            foreach (var p in Ports(type, typeof(Input<>)))
            {
                if (literals.TryGetValue(p.Name, out var value))
                    o[p.Name] = Input(p.TypeName, "Literal", value.DeepClone());
                else if (variables.TryGetValue(p.Variable, out var typeName))
                    o[p.Name] = Input(p.TypeName, "Variable", new JsonObject { ["id"] = p.Variable, ["name"] = p.Variable, ["typeName"] = typeName });
            }
            return o;
        }

        var connections = new JsonArray();
        void Connect(string from, string to, string? port = null)
        {
            var source = new JsonObject { ["activity"] = from };
            if (port is not null) source["port"] = port;
            connections.Add(new JsonObject { ["source"] = source, ["target"] = new JsonObject { ["activity"] = to } });
        }
        Connect("Init", "Prepare");
        foreach (var port in Outcomes(prepare))
            Connect("Prepare", port switch { "ExecuteStep" => "Step", "Terminal" => "Finish", _ => "Human" }, port);
        foreach (var port in Outcomes(step)) Connect("Step", "Advance", port);
        foreach (var port in Outcomes(human)) Connect("Human", apply is null ? "Advance" : "Apply", port);
        Connect("Advance", "Prepare");
        if (apply is not null) Connect("Apply", "Prepare");
        Connect("Finish", "Done");

        var requires = new JsonObject { ["engine"] = ">=1" };
        if (subflows.Length > 0)
            requires["flows"] = new JsonObject(subflows.Select(s => KeyValuePair.Create(s, (JsonNode?)"^1.0.0")));
        return new JsonObject
        {
            ["definitionId"] = id,
            ["name"] = "Sample " + id,
            ["version"] = 1,
            ["requires"] = requires,
            ["customProperties"] = new JsonObject { ["tamma:flowVersion"] = Version, ["tamma:pools"] = new JsonArray("desktop", "saas") },
            ["variables"] = new JsonArray(variables.Select(v => (JsonNode)new JsonObject
            {
                ["id"] = v.Key, ["name"] = v.Key, ["typeName"] = v.Value,
                ["storageDriverTypeName"] = "Elsa.Workflows.WorkflowInstanceStorageDriver, Elsa.Workflows.Core",
            }).ToArray()),
            ["root"] = new JsonObject
            {
                ["id"] = "Sample",
                ["type"] = "Elsa.Flowchart",
                ["version"] = 1,
                ["activities"] = new JsonArray(activities.Select(a => (JsonNode)Activity(a.Id, a.Type))
                    .Append(new JsonObject { ["id"] = "Done", ["type"] = "Elsa.Finish", ["version"] = 1 }).ToArray()),
                ["connections"] = connections,
            },
        };
    }

    private static JsonObject Input(string typeName, string kind, JsonNode value)
        => new() { ["typeName"] = typeName, ["expression"] = new JsonObject { ["type"] = kind, ["value"] = value } };

    private static IEnumerable<string> Outcomes(Type activity) => activity.GetCustomAttribute<FlowNodeAttribute>()!.Outcomes;

    private sealed record Port(string Name, string Variable, string TypeName);

    private static IEnumerable<Port> Ports(Type activity, Type kind)
        => from p in activity.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
           where p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == kind
           let type = p.PropertyType.GetGenericArguments()[0]
           select new Port(Camel(p.Name), VariableOf(activity, p.Name), Nullable.GetUnderlyingType(type) is { } inner ? inner.Name + "?" : type.Name);

    /// <summary>The variable a port reads or writes: the state, a wait's field, or the port's own name.</summary>
    private static string VariableOf(Type activity, string name)
        => name.EndsWith("StateJson", StringComparison.Ordinal) ? "state"
            : name.StartsWith("Approval", StringComparison.Ordinal) ? "wait" + name["Approval".Length..]
            : activity == typeof(WaitForHumanResponseActivity)
              && name is "ReasonCode" or "Question" or "OptionsJson" or "QuestionsJson" or "ActionKey" or "TimeoutSeconds" or "Assumed" or "AssumptionReason"
                ? "wait" + name
                : Camel(name);

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}
