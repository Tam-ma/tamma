using NUnit.Framework;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>
/// The folders of definitions the flow tests run on: the made-up sample flows next to these tests,
/// always, and <c>apps/tamma-elsa/flows/brain/definitions</c> when it holds any. The flows repo's CI
/// puts its flows in that second folder of a temporary clone and runs these tests.
/// </summary>
internal static class BrainFlowFiles
{
    /// <summary>Set to 1 to rewrite the catalog and append new versions to the lock instead of failing.</summary>
    public const string UpdateVariable = "TAMMA_UPDATE_BRAIN_FLOWS";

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
    public static string Definitions => Path.Combine(Root, "definitions");
    public static string Samples { get; } = Path.Combine(AppContext.BaseDirectory, "BrainCell", "BrainFlows", "Samples");
    public static string Catalog => Path.Combine(Root, "catalog", "activity-catalog.json");
    public static string Lock => Path.Combine(Root, "published.lock.json");

    /// <summary>The flows under <c>flows/brain/definitions</c>; empty once they live only in the flows repo.</summary>
    public static IReadOnlyList<BrainFlowFile> Shipped { get; } = Directory.Exists(Path.Combine(Root, "definitions"))
        ? BrainFlowCatalog.LoadDirectory(Definitions)
        : Array.Empty<BrainFlowFile>();

    /// <summary>The flows of one folder: <c>samples</c> or <c>definitions</c>.</summary>
    public static IReadOnlyList<BrainFlowFile> In(string folder)
        => folder == "samples" ? BrainFlowCatalog.LoadDirectory(Samples) : Shipped;

    public static IEnumerable<string> Folders => Shipped.Count == 0 ? new[] { "samples" } : new[] { "samples", "definitions" };

    /// <summary>Skips a test that needs the flows a cell runs, when this checkout has none.</summary>
    public static void RequireShipped()
    {
        if (Shipped.Count == 0) Assert.Ignore("flows/brain/definitions is empty: the flows repo's CI runs this test.");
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
