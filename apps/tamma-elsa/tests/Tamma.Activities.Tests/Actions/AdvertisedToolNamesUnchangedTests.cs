using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// Story 43-4 AC2 (D3) — the policy alias map (<c>ToolNameAliases</c>) is RESOLUTION-ONLY.
/// Pins (1) the exact <c>DefaultAgentConfig.Tools</c> arrays, (2) what the API's tool loop
/// runs a Claude-Code-named config as, and (3) — the grep-shaped assertion — that
/// <c>ToolNameAliases</c> is not referenced from any advertisement-path file.
///
/// <para><b>Changed deliberately (review of #744, critical):</b> the arrays were the Claude
/// Code full set (<c>Read, Write, Edit, Bash, Grep, Glob</c>) for the code roles. In the API
/// they ran as the host's own file, shell and search tools, on the app's directory, for a
/// tenant's model. Default personas now offer <c>Read</c> only, which runs as the tenant's
/// read-only <c>git_read</c>; Grep and Glob have no mediated equivalent and are not offered.</para>
/// </summary>
[TestFixture]
public class AdvertisedToolNamesUnchangedTests
{
    private static readonly string[] ReadOnlyRepo = { "Read" };

    // The eight seeded roles' arrays — order-sensitive.
    private static readonly IReadOnlyDictionary<string, string[]> ExpectedAdvertisedTools =
        new Dictionary<string, string[]>
        {
            ["developer"] = ReadOnlyRepo,
            ["tester"] = ReadOnlyRepo,
            ["security"] = ReadOnlyRepo,
            ["devops"] = ReadOnlyRepo,
            ["architect"] = ReadOnlyRepo,
            ["product_owner"] = Array.Empty<string>(),
            ["senior_developer"] = ReadOnlyRepo,
            ["tech_writer"] = ReadOnlyRepo,
        };

    [Test]
    public void The_default_agent_config_arrays_are_pinned()
    {
        // Roles other stories add later are not this pin's concern PROVIDED their names are
        // backed and not host-local — which the startup validator enforces for every role.
        RolePhaseMap.ValidRoles.Should().Contain(ExpectedAdvertisedTools.Keys,
            "a seeded role was removed or renamed — update this pin deliberately");

        foreach (var (role, expected) in ExpectedAdvertisedTools)
        {
            DefaultAgentConfig.ForRole(role).Tools.Should().Equal(expected,
                $"role '{role}' must offer exactly its pinned tool names, in order");
        }
    }

    [Test]
    public void The_claude_code_names_run_as_the_mediated_read_or_the_refused_host_tools()
    {
        ToolExecutionNames.ToApiTool("Read").Should().Be("git_read");
        ToolExecutionNames.ToApiTool("Grep").Should().BeNull("there is no mediated search");
        ToolExecutionNames.ToApiTool("Glob").Should().BeNull("there is no mediated search");
        // Write/Edit/Bash map to the host tools they ran as, so naming one is refused and recorded.
        foreach (var name in new[] { "Write", "Edit", "Bash" })
        {
            ToolExecutionNames.IsHostLocal(ToolExecutionNames.ToApiTool(name)!).Should().BeTrue(name);
        }
    }

    [Test]
    public void ToolNameAliases_is_not_referenced_from_the_advertisement_path()
    {
        // D3's grep-shaped assertion: the map exists but MUST NOT be wired into
        // ManagedAgent, the registry, the advertised config, or ResolvedTool.
        var root = RepoRoot();
        var advertisementPathFiles = new[]
        {
            "src/Tamma.Api/Services/Agents/ManagedAgent.cs",
            "src/Tamma.Api/Services/Agents/DefaultAgentConfig.cs",
            "src/Tamma.Activities/LlmCall/Tools/ToolExecutorRegistry.cs",
        };

        foreach (var relative in advertisementPathFiles)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(path).Should().BeTrue($"advertisement-path file '{relative}' moved — update this scan");
            File.ReadAllText(path).Should().NotContain("ToolNameAliases",
                $"'{relative}' is on the advertisement path; wiring the alias map there is the "
                + "privilege expansion Story 43-4 explicitly does not ship");
        }

        // ResolvedTool's declaring file, wherever it lives.
        var resolvedToolFiles = Directory.EnumerateFiles(
                Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("class ResolvedTool"))
            .ToList();
        resolvedToolFiles.Should().NotBeEmpty("ResolvedTool's declaration should be findable");
        foreach (var file in resolvedToolFiles)
        {
            File.ReadAllText(file).Should().NotContain("ToolNameAliases");
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            "Could not locate apps/tamma-elsa (Tamma.sln) from " + AppContext.BaseDirectory);
    }
}
