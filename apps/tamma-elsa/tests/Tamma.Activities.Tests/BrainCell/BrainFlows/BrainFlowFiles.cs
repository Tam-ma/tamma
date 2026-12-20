using NUnit.Framework;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>Paths to <c>apps/tamma-elsa/flows/brain</c> in the source tree, and the env var that rewrites generated files.</summary>
internal static class BrainFlowFiles
{
    /// <summary>Set to 1 to rewrite the catalog, the release manifest and append new versions to the lock instead of failing.</summary>
    public const string UpdateVariable = "TAMMA_UPDATE_BRAIN_FLOWS";

    public static bool Updating => Environment.GetEnvironmentVariable(UpdateVariable) == "1";

    private static readonly Lazy<string> s_root = new(() =>
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "flows", "brain");
            if (Directory.Exists(Path.Combine(candidate, "definitions"))) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("flows/brain not found above the test directory");
    });

    public static string Root => s_root.Value;
    public static string Definitions => Path.Combine(Root, "definitions");
    public static string Schema => Path.Combine(Root, "schema", "brain-flow.schema.json");
    public static string Catalog => Path.Combine(Root, "catalog", "activity-catalog.json");
    public static string Manifest => Path.Combine(Root, "release-manifest.json");
    public static string Lock => Path.Combine(Root, "published.lock.json");

    public static IReadOnlyList<BrainFlowFile> All => BrainFlowCatalog.LoadDirectory(Definitions);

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
