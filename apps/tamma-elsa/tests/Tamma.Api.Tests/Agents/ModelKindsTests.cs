using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;

namespace Tamma.Api.Tests.Agents;

/// <summary>
/// Port of tamma-desktop #561/#573: every stored model is requested, resolved or reported, and
/// none is filled from another. Only a reported model is "the model that ran".
/// </summary>
[TestFixture]
public class ModelKindsTests
{
    private static JsonElement Json(object o) => JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(o));

    [Test]
    public void AnAnthropicReply_WithoutAModel_ReportsNoModel()
    {
        var r = InlineToolLoopRunner.ParseAnthropicResponse(
            Json(new { content = new[] { new { type = "text", text = "hi" } }, stop_reason = "end_turn" }), 200);
        r.Model.Should().BeNull("the requested or resolved model is never written as the model that ran");
    }

    [Test]
    public void AnOpenAiReply_WithoutAModel_ReportsNoModel()
    {
        var r = InlineToolLoopRunner.ParseOpenAiResponse(
            Json(new { choices = new[] { new { finish_reason = "stop", message = new { content = "hi" } } } }), 200);
        r.Model.Should().BeNull();
    }

    [TestCase("")]
    [TestCase("   ")]
    public void ABlankReportedModel_IsNoModel(string model)
        => InlineToolLoopRunner.ParseOpenAiResponse(
            Json(new { model, choices = new[] { new { finish_reason = "stop", message = new { content = "hi" } } } }), 200)
            .Model.Should().BeNull();

    [Test]
    public void AReportedModel_IsKept()
        => InlineToolLoopRunner.ParseAnthropicResponse(
            Json(new { model = "claude-sonnet-4-20250514", content = Array.Empty<object>() }), 200)
            .Model.Should().Be("claude-sonnet-4-20250514");

    [Test]
    public void TheWire_KeepsTheThreeKindsApart_AndUsedMeansReported()
    {
        var resp = new LlmCallResponseMapper().ToResponse(new AgentRunResult
        {
            Provider = "anthropic", Model = "claude-sonnet-4", ModelRequested = "claude-opus-4",
            ModelReported = "claude-sonnet-4-20250514", Success = true,
        });

        resp.ModelRequested.Should().Be("claude-opus-4");
        resp.ModelResolved.Should().Be("claude-sonnet-4");
        resp.ModelReported.Should().Be("claude-sonnet-4-20250514");
        resp.ModelUsed.Should().Be("claude-sonnet-4-20250514");
    }

    [Test]
    public void AnUnreportedModel_ReadsAsUnknown_OnTheWire()
    {
        var resp = new LlmCallResponseMapper().ToResponse(new AgentRunResult
        {
            Provider = "anthropic", Model = "claude-sonnet-4", Success = true,
        });

        resp.ModelUsed.Should().BeNull("an unreported model is unknown, not the resolved one");
        resp.ModelReported.Should().BeNull();
        resp.ModelResolved.Should().Be("claude-sonnet-4");
    }
}
