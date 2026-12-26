using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.FlowRunner;

/// <summary>
/// Offline <c>graph</c> command for <c>Tamma.FlowRunner</c>: validates Brain flow definition files
/// with <see cref="BrainFlowValidator"/> (without starting a server or database) and writes their
/// exported graphs as deterministic JSON.
/// </summary>
internal static class GraphCommand
{
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<int> RunAsync(
        IReadOnlyList<string> definitions, string? flowsDir, string? outPath, TextWriter stdout, TextWriter stderr, CancellationToken ct)
    {
        List<BrainFlowFile> files;
        try
        {
            if (flowsDir is not null)
            {
                files = BrainFlowCatalog.LoadDirectory(flowsDir).ToList();
            }
            else
            {
                files = definitions.Select(Program.LoadDefinition)
                    .OrderBy(f => f.FlowId, StringComparer.Ordinal)
                    .ThenBy(f => f.Version)
                    .ToList();
            }
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            await stderr.WriteLineAsync($"cannot read flow definition: {e.Message}").ConfigureAwait(false);
            return Program.ExitUsage;
        }

        if (files.Count == 0)
        {
            await stderr.WriteLineAsync("no flow files found").ConfigureAwait(false);
            return Program.ExitUsage;
        }

        await using var validatorServices = await BuildValidatorServicesAsync(ct).ConfigureAwait(false);

        var exported = new List<JsonNode>();
        foreach (var file in files)
        {
            using var scope = validatorServices.CreateScope();
            var problems = BrainFlowValidator.Validate(file, scope.ServiceProvider);
            if (problems.Count > 0)
            {
                var summary = string.Join("; ", problems.Select(p => $"{p.Rule}: {p.Detail}"));
                await stderr.WriteLineAsync($"{file.Key}: validation failed: {summary}").ConfigureAwait(false);
                return Program.ExitFailed;
            }

            exported.Add(ExportFileNode(file));
        }

        string text;
        if (flowsDir is null && definitions.Count == 1)
        {
            text = exported[0].ToJsonString(s_json).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        }
        else
        {
            var bundle = new JsonObject
            {
                ["schema_version"] = 1,
                ["graphs"] = new JsonArray(exported.ToArray()),
            };
            text = bundle.ToJsonString(s_json).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        }

        if (outPath is not null)
        {
            var fullOut = Path.GetFullPath(outPath);
            if (Path.GetDirectoryName(fullOut) is { } dir && dir.Length > 0) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(fullOut, text, ct).ConfigureAwait(false);
        }
        else
        {
            await stdout.WriteAsync(text).ConfigureAwait(false);
        }

        return Program.ExitOk;
    }

    private static JsonNode ExportFileNode(BrainFlowFile file)
    {
        var doc = JsonNode.Parse(file.Json)!.AsObject();
        var name = doc["name"]?.GetValue<string>() ?? file.FlowId;
        var description = doc["description"]?.GetValue<string>();

        var spec = CatalogFlowPolicy.EffectiveSpecOf(file);
        if (spec is not null)
        {
            var graph = CatalogFlowPolicy.ExportGraph(spec with { WorkflowId = file.FlowId }) with
            {
                Name = name,
                Description = description,
                Version = file.Version.ToString(),
            };
            return JsonSerializer.SerializeToNode(graph, s_json)!;
        }

        // Coded flow (no tamma:catalogSpec): emit the validated Elsa definition envelope so the
        // TypeScript converter renders its Flowchart with the coded-flow banner.
        return doc.DeepClone();
    }

    /// <summary>Minimal Elsa activity registry container for <see cref="BrainFlowValidator"/>: no server, no database, no hosted services.</summary>
    private static async Task<ServiceProvider> BuildValidatorServicesAsync(CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        var provider = services.BuildServiceProvider();
        try
        {
            await provider.GetRequiredService<IRegistriesPopulator>().PopulateAsync(ct).ConfigureAwait(false);
            return provider;
        }
        catch
        {
            await provider.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
