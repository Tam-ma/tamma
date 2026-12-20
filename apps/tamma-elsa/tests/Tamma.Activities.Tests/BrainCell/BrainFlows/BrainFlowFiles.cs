using NUnit.Framework;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>
/// The folders of definitions the flow tests run on: the made-up sample flows next to these tests,
/// always, and a second folder when there is one: <c>TAMMA_FLOW_DEFINITIONS</c>, else
/// <c>apps/tamma-elsa/flows/brain/definitions</c>, which this repo does not have. The flows repo's CI
/// gives its flows that way. A folder given by the variable that is missing or empty fails the tests.
/// </summary>
internal static class BrainFlowFiles
{
    /// <summary>Set to 1 to rewrite the catalog instead of failing.</summary>
    public const string UpdateVariable = "TAMMA_UPDATE_BRAIN_FLOWS";

    public const string FolderVariable = "TAMMA_FLOW_DEFINITIONS";

    public static bool Updating => Environment.GetEnvironmentVariable(UpdateVariable) == "1";

    private static readonly Lazy<string> s_root = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "flows", "brain");
            if (Directory.Exists(Path.Combine(candidate, "schema"))) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("flows/brain not found above the test directory");
    });

    public static string Root => s_root.Value;
    private static string? Given => Environment.GetEnvironmentVariable(FolderVariable) is { Length: > 0 } path ? path : null;
    public static string Definitions => Given is { } path ? Path.GetFullPath(path) : Path.Combine(Root, "definitions");
    public static string Samples { get; } = Path.Combine(AppContext.BaseDirectory, "BrainCell", "BrainFlows", "Samples");
    public static string Catalog => Path.Combine(Root, "catalog", "activity-catalog.json");

    private static readonly Lazy<IReadOnlyList<BrainFlowFile>> s_definitions = new(() =>
        Directory.Exists(Definitions) ? BrainFlowCatalog.LoadDirectory(Definitions) : Array.Empty<BrainFlowFile>());

    /// <summary>The flows of one folder: <c>samples</c> or <c>definitions</c>. Fails when there are none.</summary>
    public static IReadOnlyList<BrainFlowFile> In(string folder)
    {
        var files = folder == "samples" ? BrainFlowCatalog.LoadDirectory(Samples) : s_definitions.Value;
        if (files.Count == 0) Assert.Fail($"{FolderVariable}: no flow definitions (<id>/<x.y.z>.json) in {Definitions}");
        return files;
    }

    public static IEnumerable<string> Folders
        => Given is null && !Directory.Exists(Definitions) ? new[] { "samples" } : new[] { "samples", "definitions" };

    /// <summary>The paths in a folder; one that fails every test of it when the folder holds none or cannot be read.</summary>
    public static IEnumerable<string> PathsIn(string folder)
    {
        if (folder == "samples") return In(folder).Select(f => f.Path);
        try
        {
            if (s_definitions.Value.Count > 0) return s_definitions.Value.Select(f => f.Path);
        }
        catch (Exception)
        {
            // The test on it reports the file that cannot be read.
        }
        return new[] { "(none)" };
    }

    /// <summary>Compares a generated file with the checked-in one, or rewrites it when <see cref="Updating"/>.</summary>
    public static void CheckGenerated(string path, string expected)
    {
        var actual = File.Exists(path) ? File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal) : null;
        if (actual == expected) return;
        if (Updating)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, expected);
            return;
        }
        Assert.Fail($"{Path.GetRelativePath(Root, path)} is out of date. Run the Brain flow tests with {UpdateVariable}=1 to rewrite it, then commit it.");
    }
}
