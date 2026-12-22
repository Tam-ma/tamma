using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;

namespace Tamma.Api.Tests.PromptStore;

/// <summary>
/// System prompts live in the prompt store (published from Tam-ma/flows), never in this repo's code or settings.
/// If this fails, name a stored prompt instead of writing its text here.
/// </summary>
[TestFixture]
public class NoPromptTextInSourceTests
{
    /// <summary>Still here until their prompts are published. Remove the line together with the text.</summary>
    private static readonly string[] NotMovedYet =
    [
        "Tamma.Api/Services/Agents/InlineToolLoopRunner.cs",
        "Tamma.Api/Services/Orchestrator/OrchestratorSession.cs",
    ];

    private static readonly string[] Extensions = [".cs", ".json", ".md", ".txt", ".yml", ".yaml"];

    /// <summary>"You are a …" (but not the account page's "You are the only owner …"), or a SystemPrompt set to a text.</summary>
    private static readonly Regex PromptText = new(
        @"\bYou are (?:an?|the|Tamma)\b(?! only owner)|SystemPrompt\s*=\s*[$@]*""+[^""\s]", RegexOptions.IgnoreCase);

    private static readonly Regex CommentLine = new(@"^\s*//.*$", RegexOptions.Multiline);

    [Test]
    public void No_system_prompt_text_is_in_src()
    {
        var src = Src();
        var found = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories)
            .Where(f => Extensions.Contains(Path.GetExtension(f)))
            .Select(f => (Path: f, Name: Path.GetRelativePath(src, f).Replace('\\', '/')))
            .Where(f => !f.Name.Split('/').Any(part => part is "bin" or "obj" or "node_modules"))
            .Where(f => PromptText.IsMatch(CommentLine.Replace(File.ReadAllText(f.Path), "")))
            .Select(f => f.Name);

        found.Should().BeEquivalentTo(NotMovedYet);
    }

    private static string Src()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Tamma.Api")))
                return Path.Combine(dir.FullName, "src");
        throw new DirectoryNotFoundException("apps/tamma-elsa/src was not found above the test's folder.");
    }
}
