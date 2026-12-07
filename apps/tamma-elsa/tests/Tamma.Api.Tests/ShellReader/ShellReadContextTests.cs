using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Actions.ShellReader;

namespace Tamma.Api.Tests.ShellReader;

/// <summary>The run's folders sent with each read: absolute paths of at most 4096 UTF-8 bytes, as the reader counts them.</summary>
[TestFixture]
public sealed class ShellReadContextTests
{
    [Test]
    public void APathPastTheReadersLimitInUtf8Bytes_IsDropped()
    {
        // 2,000 characters, 6,000 UTF-8 bytes: under 4096 characters, over 4096 bytes.
        var wide = "/" + new string('\u20ac', 2000);
        var ascii = "/" + new string('a', ShellReadContext.MaxPathChars - 1);

        var context = ShellReadContext.From(new JsonObject { ["cwd"] = wide, ["run_root"] = ascii });

        context.Cwd.Should().BeNull("the reader would refuse every request that carried it");
        context.RunRoot.Should().Be(ascii);
    }
}
