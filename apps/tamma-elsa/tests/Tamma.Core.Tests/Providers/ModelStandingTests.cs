using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Providers;

namespace Tamma.Core.Tests.Providers;

/// <summary>
/// Port of tamma-desktop #540: which models Tamma runs without being told to, and how large a
/// prompt each one holds.
/// </summary>
[TestFixture]
public class ModelStandingTests
{
    // Small by name: 14B parameters or fewer, or counted in millions — on any provider.
    [TestCase("ollama", "qwen2.5:7b")]
    [TestCase("ollama", "ollama/qwen2.5:7b")]
    [TestCase("lmstudio", "mistral7b")]
    [TestCase("ollama", "gemma3n:e4b")]
    [TestCase("ollama", "smollm2:135m")]
    [TestCase("openrouter", "qwen/qwen-2.5-7b-instruct")]
    [TestCase("openrouter", "meta-llama/llama-3.1-8b-instruct")]
    [TestCase("ollama", "deepseek-r1:1.5b")]
    [TestCase("openai", "phi-14b")]
    // May run locally, size unknown: weak (fails closed).
    [TestCase("ollama", "phi4-mini")]
    [TestCase("lmstudio", "local-model")]
    [TestCase("openrouter", "ollama/llama3")]
    [TestCase("ollama", "")]
    // A model family's org on a local runner is still local (review of #675).
    [TestCase("lmstudio", "mistralai/mistral-nemo-instruct")]
    [TestCase("ollama", "qwen/qwen2.5-coder")]
    [TestCase("vllm", "microsoft/phi-4")]
    public void A_small_or_possibly_local_model_is_weak(string provider, string model)
        => ModelStanding.IsWeak(provider, model).Should().BeTrue();

    [TestCase("anthropic", "claude-sonnet-4-20250514")]
    [TestCase("anthropic", "claude-3-5-sonnet-20241022")]
    [TestCase("openai", "gpt-4o")]
    [TestCase("openai", "gpt-4o-mini")]
    [TestCase("openai", "o3-mini")]
    [TestCase("gemini", "gemini-1.5-pro")]
    [TestCase("openrouter", "anthropic/claude-sonnet-4")]
    [TestCase("ollama", "llama3.3:70b")]
    [TestCase("ollama", "anthropic/claude-sonnet-4")]
    [TestCase("openai", "gpt-6.2-sol")]
    [TestCase("openrouter", "moonshotai/kimi-k2")]
    // A context length ("1m") is not a size; experts multiply; total parameters govern (review of #675).
    [TestCase("openrouter", "qwen/qwen2.5-72b-instruct-1m")]
    [TestCase("openai", "gpt-4.1-1m")]
    [TestCase("openrouter", "llama-4-scout-17b-16e-10m")]
    [TestCase("openrouter", "mistralai/mixtral-8x7b-instruct")]
    [TestCase("openrouter", "qwen/qwen3-30b-a3b")]
    [TestCase("openrouter", "qwen/qwen3-next-80b-a3b")]
    public void A_hosted_or_large_model_is_not_weak(string provider, string model)
        => ModelStanding.IsWeak(provider, model).Should().BeFalse();

    [TestCase("anthropic", "claude-sonnet-4", 200_000)]
    [TestCase("openai", "gpt-4o", 128_000)]
    [TestCase("openai", "gpt-6.2-sol", 400_000)]
    [TestCase("gemini", "gemini-2.5-pro", 1_048_576)]
    [TestCase("openrouter", "anthropic/claude-sonnet-4", 200_000)]
    [TestCase("openrouter", "google/gemini-2.5-pro", 1_048_576)]
    [TestCase("openrouter", "moonshotai/kimi-k2", 131_072)]
    [TestCase("openrouter", "mistralai/mistral-large", 128_000)]
    [TestCase("openrouter", "x/y", 128_000)]
    [TestCase("ollama", "llama3.3:70b", 8_192)]
    [TestCase("lmstudio", "anything", 8_192)]
    [TestCase("anthropic", "kimi-k3.1-pro", 262_144)]
    [TestCase("vllm", "meta-llama/llama-3.3-70b-instruct", 8_192)]
    [TestCase("lmstudio", "qwen/qwen2.5-72b", 8_192)]
    [TestCase("moonshot", "kimi-k3", 131_072)]
    [TestCase("anthropic-claude", "some-model", 200_000)]
    public void Each_model_has_the_smallest_window_Tamma_knows(string provider, string model, int window)
        => ModelStanding.WindowOf(provider, model).Should().Be(window);

    [Test]
    public void A_call_needs_its_prompt_and_its_reply_cap_or_the_default()
    {
        ModelStanding.Needed(1000, 4096).Should().Be(5096);
        ModelStanding.Needed(1000, 0).Should().Be(1000 + ModelStanding.DefaultReplyTokens);
        ModelStanding.Needed(1000, null).Should().Be(1000 + ModelStanding.DefaultReplyTokens);
    }

    [Test]
    public void The_messages_say_how_to_use_the_model_anyway()
    {
        ModelStanding.WeakMessage("ollama", "qwen2.5:7b").Should().Contain("qwen2.5:7b").And.Contain("Name it");
        ModelStanding.ContextMessage("ollama", "llama3", 9000, 8192).Should().Contain("9000").And.Contain("8192").And.Contain("Name the model");
    }
}
