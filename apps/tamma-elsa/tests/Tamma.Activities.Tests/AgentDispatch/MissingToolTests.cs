using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;

namespace Tamma.Activities.Tests.AgentDispatch;

/// <summary>
/// The runner's <c>missing-tool:</c> stop read into a program name and a reason (port of
/// tamma-desktop #538): one program however it was spelled, one line each, capped.
/// </summary>
[TestFixture]
public class MissingToolTests
{
    [TestCase("wrangler")]
    [TestCase("npx wrangler")]
    [TestCase("pnpm dlx wrangler")]
    [TestCase("yarn dlx wrangler")]
    [TestCase("bunx wrangler")]
    [TestCase("wrangler@4")]
    [TestCase("wrangler@4.1.0")]
    [TestCase("./node_modules/.bin/wrangler")]
    [TestCase("node_modules/.bin/wrangler dev --local")]
    [TestCase("wrangler dev")]
    [TestCase("npx wrangler@4 dev")]
    [TestCase("`wrangler`")]
    public void EverySpellingIsOneProgram(string raw)
        => MissingTool.NormalizeProgram(raw).Should().Be("wrangler");

    [Test]
    public void AScopedPackage_IsItsName()
        => MissingTool.NormalizeProgram("npx @cloudflare/wrangler@3").Should().Be("wrangler");

    [Test]
    public void TheStop_IsReadIntoAProgramAndAReason()
    {
        MissingTool.TryRead("missing-tool: npx wrangler dev — npm install --no-save failed: no network", out var program, out var why)
            .Should().BeTrue();
        program.Should().Be("wrangler");
        why.Should().Be("npm install --no-save failed: no network");
    }

    [Test]
    public void AHyphen_AlsoSeparatesTheReason()
    {
        MissingTool.TryRead("missing-tool: wrangler - no network", out var program, out var why).Should().BeTrue();
        program.Should().Be("wrangler");
        why.Should().Be("no network");
    }

    [TestCase("missing-tool: wrangler – no network")]
    [TestCase("missing-tool: wrangler -- no network")]
    public void AnEnDashOrDoubleHyphen_AlsoSeparatesTheReason(string message)
    {
        MissingTool.TryRead(message, out var program, out var why).Should().BeTrue();
        program.Should().Be("wrangler");
        why.Should().Be("no network");
    }

    [Test]
    public void TheCap_NeverSplitsACharacter()
    {
        var capped = MissingTool.OneLine(new string('a', MissingTool.MaxWhyChars - 2) + "😀😀", MissingTool.MaxWhyChars);
        capped.Length.Should().BeLessThanOrEqualTo(MissingTool.MaxWhyChars);
        char.IsHighSurrogate(capped[^2]).Should().BeFalse("a cut emoji is not text");
        capped.Should().EndWith("…");
    }

    [Test]
    public void AStopWithNoReason_StillNamesTheProgram()
    {
        MissingTool.TryRead("missing-tool: wrangler", out var program, out var why).Should().BeTrue();
        program.Should().Be("wrangler");
        why.Should().BeEmpty();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("red-refused: no_failing_test")]
    [TestCase("missing-tool: ")]
    [TestCase("missing-tool:  — no name")]
    public void AnythingElse_IsNotAMissingProgram(string? message)
        => MissingTool.TryRead(message, out _, out _).Should().BeFalse();

    [Test]
    public void TheNameAndReason_AreOneLine_AndCapped()
    {
        MissingTool.TryRead("missing-tool: " + new string('w', 200) + " — line one\nline\u0007two\t" + new string('x', 1000),
            out var program, out var why).Should().BeTrue();
        program.Length.Should().BeLessThanOrEqualTo(MissingTool.MaxProgramChars);
        why.Length.Should().BeLessThanOrEqualTo(MissingTool.MaxWhyChars);
        why.Should().StartWith("line one line two ");
        why.Should().NotContainAny("\n", "\u0007", "\t");
    }

    [TestCase("skip", "skip")]
    [TestCase("Skip", "skip")]
    [TestCase("alternative", "alternative")]
    [TestCase("STOP", "stop")]
    [TestCase("rerun", null)]
    [TestCase("", null)]
    [TestCase(null, null)]
    public void Answers_AreClosed(string? raw, string? expected)
        => MissingTool.NormalizeAnswer(raw).Should().Be(expected);
}
