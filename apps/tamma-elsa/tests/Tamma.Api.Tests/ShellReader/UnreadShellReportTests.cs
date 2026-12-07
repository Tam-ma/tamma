using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Actions;
using Tamma.Api.Services.Actions.ShellReader;
using Tamma.Api.Services.RunnerChannel;
using Tamma.Core.Actions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.ShellReader;

/// <summary>
/// The "can't read" list: the shell decisions the reader graded unknown, shell.invalid,
/// shell.oversize, shell.opaque or shell.run, or failed on, grouped by shape (names only), per
/// tenant (port of Desktop's unread-shell.py, #584).
/// </summary>
[TestFixture]
public sealed class UnreadShellReportTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    private static object Part(string command, string action, int level = 85, string? sub = null, string? cause = null, string? raisedBy = null) =>
        new { command, subcommand = sub, actionId = action, level, raisedBy, opaqueCause = cause };

    /// <summary>A RUNNER.MESSAGE.RECEIVED event as RunnerChannelSocketHost records a tool approval.</summary>
    private static DomainEvent Approval(string action, object[] parts, string? failure = null, DateTime? at = null, Guid? tenant = null, string type = "tool.approval") => new()
    {
        Id = Guid.NewGuid(),
        Type = RunnerChannelEventTypes.MessageReceived,
        TenantId = tenant ?? Tenant,
        CreatedAt = at ?? Now.AddHours(-1),
        Data = JsonSerializer.Serialize(new
        {
            id = "m1", type, bytes = 10,
            record = new
            {
                tool = "Bash", actionKey = "effect:shell.run", decision = "ask", decidedBy = "dial", dial = 70, decisionMs = 3.2,
                reading = new { actionId = action, level = 85, routingKind = (string?)null, failure, parts },
            },
            failed = false,
        }),
    };

    [Test]
    public void ReadCommands_AreNotListed_TheUnreadOnesAreGroupedByShape()
    {
        var report = UnreadShellReport.Build(new[]
        {
            Approval("fs.read", new[] { Part("cat", "fs.read", 5) }),
            Approval("shell.opaque", new[] { Part("eval", "shell.opaque", 101, cause: "dynamic") }),
            Approval("shell.opaque", new[] { Part("eval", "shell.opaque", 101, cause: "dynamic") }),
            Approval("git.push", new[] { Part("git", "git.push", 90, sub: "push"), Part("<unread>", "shell.opaque", 101, cause: "unread") }),
            Approval("shell.run", new[] { Part("mytool", "shell.run") }),
        });

        report.ShellDecisions.Should().Be(5);
        report.Watched.Should().BeEquivalentTo(new Dictionary<string, int> { ["shell.opaque"] = 2, ["git.push"] = 1, ["shell.run"] = 1 });
        report.Shapes.Select(s => (s.Action, s.Shape, s.Count)).Should().Equal(
            ("shell.opaque", "eval=shell.opaque(dynamic)", 2),
            ("git.push", "git push ; <unread>=shell.opaque(unread)", 1),
            ("shell.run", "mytool=shell.run()", 1));
    }

    [Test]
    public void AReaderFailure_IsListedByItsCode()
    {
        var report = UnreadShellReport.Build(new[] { Approval("shell.opaque", Array.Empty<object>(), failure: "timeout") });

        report.Shapes.Should().ContainSingle().Which.Shape.Should().Be("(the reader failed: timeout)");
    }

    [Test]
    public void OtherMessages_ResendsAndRecordsWithoutAReading_AreSkipped()
    {
        var other = Approval("shell.opaque", new[] { Part("eval", "shell.opaque", 101) }, type: "progress");
        var resend = new DomainEvent { Type = RunnerChannelEventTypes.MessageReceived, Data = """{"id":"m1","type":"tool.approval","resent":true}""" };
        var noReading = new DomainEvent { Type = RunnerChannelEventTypes.MessageReceived, Data = """{"type":"tool.approval","record":{"tool":"Read"}}""" };
        var broken = new DomainEvent { Type = RunnerChannelEventTypes.MessageReceived, Data = "{not json" };
        var sent = Approval("shell.opaque", new[] { Part("eval", "shell.opaque", 101) });
        sent.Type = RunnerChannelEventTypes.MessageSent;

        UnreadShellReport.Build(new[] { other, resend, noReading, broken, sent }).ShellDecisions.Should().Be(0);
    }

    [Test]
    public void TheListHoldsNoCommandText()
    {
        // The record never has the command; a reading's names are all the list can show.
        var report = UnreadShellReport.Build(new[] { Approval("shell.opaque", new[] { Part("curl", "shell.opaque", 101, cause: "dynamic") }) });

        JsonSerializer.Serialize(report).Should().NotContain("http").And.Contain("curl=shell.opaque(dynamic)");
    }

    private static (Mock<IGovernancePrincipalResolver>, Mock<IEventRepository>) Seams(Guid? tenant, IEnumerable<DomainEvent> events)
    {
        var principals = new Mock<IGovernancePrincipalResolver>();
        principals.Setup(p => p.ResolveAsync(It.IsAny<ClaimsPrincipal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GovernancePrincipal(tenant, Guid.NewGuid()));
        var repo = new Mock<IEventRepository>();
        repo.Setup(r => r.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>()))
            .ReturnsAsync((Guid? t, string? type, int? _, int limit) =>
                events.Where(e => e.TenantId == t && e.Type == type).OrderByDescending(e => e.CreatedAt).Take(limit).ToList());
        return (principals, repo);
    }

    private static async Task<JsonElement> OkBody(IResult result)
    {
        var ctx = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance).BuildServiceProvider(),
        };
        ctx.Response.Body = new MemoryStream();
        await result.ExecuteAsync(ctx);
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ctx.Response.Body.Position = 0;
        return (await JsonDocument.ParseAsync(ctx.Response.Body)).RootElement.Clone();
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    [Test]
    public async Task TheEndpoint_ReadsOnlyTheCallersTenant_InTheWindow()
    {
        var mine = Approval("shell.opaque", new[] { Part("eval", "shell.opaque", 101) });
        var old = Approval("shell.opaque", new[] { Part("old", "shell.opaque", 101) }, at: Now.AddDays(-8));
        var theirs = Approval("shell.opaque", new[] { Part("theirs", "shell.opaque", 101) }, tenant: Guid.NewGuid());
        var (principals, repo) = Seams(Tenant, new[] { mine, old, theirs });

        var body = await OkBody(await UnreadShellEndpoints.List(7, principals.Object, repo.Object, new ClaimsPrincipal(), new FixedTime(Now)));

        body.GetProperty("shellDecisions").GetInt32().Should().Be(1);
        body.GetProperty("shapes")[0].GetProperty("shape").GetString().Should().Be("eval=shell.opaque()");
        body.GetProperty("truncated").GetBoolean().Should().BeFalse();
        repo.Verify(r => r.QueryAsync(Tenant, RunnerChannelEventTypes.MessageReceived, null, UnreadShellEndpoints.MaxEvents), Times.Once);
    }

    [TestCase(0)]
    [TestCase(31)]
    public async Task ADayCountOutsideOneTo30_IsRefused(int days)
    {
        var (principals, repo) = Seams(Tenant, Array.Empty<DomainEvent>());

        var result = await UnreadShellEndpoints.List(days, principals.Object, repo.Object, new ClaimsPrincipal());

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        repo.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ACallerWithNoTenant_IsRefused()
    {
        var (principals, repo) = Seams(null, Array.Empty<DomainEvent>());

        var result = await UnreadShellEndpoints.List(null, principals.Object, repo.Object, new ClaimsPrincipal());

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        repo.VerifyNoOtherCalls();
    }
}
