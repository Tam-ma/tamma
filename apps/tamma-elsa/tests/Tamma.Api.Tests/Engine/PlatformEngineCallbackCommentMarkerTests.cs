using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Engine;
using Tamma.Core.Requirements;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.Engine;

/// <summary>
/// Every issue comment Tamma posts carries the hidden marker — including the
/// <c>/api/engine/issue-comment</c> path that <c>update-issue-status</c> (all progress
/// comments and the clarification hand-off) uses. Without it, on a platform that does not flag
/// bot accounts, Tamma's own comment could be read back as a person's answer.
/// </summary>
[TestFixture]
public class PlatformEngineCallbackCommentMarkerTests
{
    [Test]
    public async Task The_engine_issue_comment_path_marks_the_comment()
    {
        string? posted = null;
        var client = new Mock<IGitPlatformClient>();
        client.Setup(c => c.CreateIssueCommentAsync("acme", "widgets", "7", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, CancellationToken>((_, _, _, b, _) => posted = b)
            .ReturnsAsync(PlatformResult<IssueComment>.FromOk(new IssueComment("1", "x", "bot", DateTimeOffset.UtcNow)));
        var driver = new Mock<IGitPlatformDriver>();
        driver.SetupGet(d => d.Client).Returns(client.Object);
        var resolver = new Mock<IPlatformResolver>();
        resolver.Setup(r => r.ResolveForMediationAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediationDriverResolution(driver.Object, MediationCredentialSource.TenantInstallation));

        var sut = new PlatformEngineCallbackService(resolver.Object, Mock.Of<IEventRepository>(),
            NullLogger<PlatformEngineCallbackService>.Instance);

        var result = await sut.PostIssueCommentAsync(Guid.NewGuid(), "acme", "widgets", 7, "🤖 Tamma is processing this issue.");

        result.Result.Should().NotBeNull();
        posted.Should().StartWith("🤖 Tamma is processing this issue.");
        TammaCommentMarker.IsMarked(posted).Should().BeTrue();
    }
}
