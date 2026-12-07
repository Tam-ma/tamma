using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Text;

namespace Tamma.Core.Tests.Text;

/// <summary>
/// Port of tamma-desktop #540 (P0 #1 and round 3): a reply with nothing to read is an empty
/// reply, so the call fails instead of passing as a success.
/// </summary>
[TestFixture]
public class EmptyReplyTests
{
    [TestCase(null)]
    [TestCase("")]
    [TestCase("   \n\t ")]
    [TestCase("{}")]
    [TestCase("[]")]
    [TestCase("null")]
    [TestCase("\"\"")]
    [TestCase("\"   \"")]
    [TestCase("[\"\"]")]
    [TestCase("[null]")]
    [TestCase("{\"result\":\"\"}")]
    [TestCase("{\"text\":\"\"}")]
    [TestCase("[{\"type\":\"text\",\"text\":\"\"}]")]
    [TestCase("{\"content\":[]}")]
    [TestCase("{\"text\":null}")]
    [TestCase("{\"result\":{\"content\":[]}}")]
    [TestCase("{\"type\":\"text\"}")]
    [TestCase("{\"content\":{}}")]
    [TestCase("```")]
    [TestCase("```\n```")]
    [TestCase("```text\n```")]
    [TestCase("```json\n   \n```")]
    [TestCase("~~~\n~~~")]
    [TestCase("​")]
    [TestCase("﻿")]
    [TestCase("‌‍⁠")]
    [TestCase("͏ㅤ⠀")]
    [TestCase("<think></think>")]
    [TestCase("<THINKING>  </thinking>")]
    [TestCase("<think><think></think></think>")]
    [TestCase("\u001b[0m")]
    [TestCase("\u001b]0;title\u0007")]
    [TestCase("\u001b(B")]
    [TestCase("\u0000")]
    [TestCase("<think>")]
    [TestCase("<think>\n")]
    [TestCase("\U000E0041\U000E007F")]
    [TestCase("\u17B4")]
    public void Nothing_to_read_is_empty(string? reply)
    {
        EmptyReply.IsEmpty(reply).Should().BeTrue();
    }

    [TestCase("0")]
    [TestCase("false")]
    [TestCase("done")]
    [TestCase("{\"verdict\":null,\"findings\":[]}")]
    [TestCase("{\"type\":\"bug\"}")]
    [TestCase("{\"issues\":{}}")]
    [TestCase("{\"issues\":[]}")]
    [TestCase("{\"text\":\"hi\"}")]
    [TestCase("```ls -la```")]
    [TestCase("```bash\nls -la\n```")]
    [TestCase("<think>plan</think>")]
    [TestCase("<think></think>answer")]
    [TestCase("\u001b[日本語")]
    [TestCase("[1]")]
    [TestCase("[\"\", \"x\"]")]
    [TestCase("{\"text\":\"\\ud83d\"}")]
    [TestCase("\"\\ud800\"")]
    [TestCase("{\"\\ud800\":1}")]
    [TestCase("<think>reasoning that was cut off")]
    public void A_real_reply_is_not_empty(string reply)
    {
        EmptyReply.IsEmpty(reply).Should().BeFalse();
    }

    [Test]
    public void A_looping_reply_is_checked_quickly()
    {
        var inputs = new[]
        {
            string.Concat(Enumerable.Repeat("<think></think>", 20_000)),
            string.Concat(Enumerable.Repeat("<think>", 20_000)),
            string.Concat(Enumerable.Repeat("\u001b]", 20_000)),
            string.Concat(Enumerable.Repeat("```\n", 20_000)),
            new string('[', 20_000),
            "```" + new string(' ', 50_000) + "!",
        };
        foreach (var input in inputs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _ = EmptyReply.IsEmpty(input);
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
        }
    }
}
