using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Api.Services.Actions.ShellReader;

namespace Tamma.Api.Tests.ShellReader;

/// <summary>
/// Desktop #587's judge on the API server: the reader builds the prompt and checks the reply, the
/// Orchestrator's model only names actions. At most four run at once, each within its deadline;
/// anything that goes wrong is a person's.
/// </summary>
[TestFixture]
public sealed class ShellJudgeTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private sealed class Reader : IShellCommandReader
    {
        public ShellJudgePrompt Prompt { get; set; } = new("prompt", null);
        public ShellJudgeVerdict Verdict { get; set; } = new("allowed", "fs.read", 30, new[] { new ShellJudgedAction(1, "fs.read", 30) });
        public bool IsConfigured => true;

        public Task<ShellReading> ReadAsync(string command, ShellReadContext context, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ShellJudgePrompt> JudgePromptAsync(string command, ShellReadContext context, int dial, CancellationToken ct = default) =>
            Task.FromResult(Prompt);

        public Task<ShellJudgeVerdict> JudgeReplyAsync(string command, ShellReadContext context, int dial, string reply, CancellationToken ct = default) =>
            Task.FromResult(Verdict);
    }

    private sealed class Model : IShellJudgeModel
    {
        public TaskCompletionSource? Hold { get; set; }
        public Exception? Throw { get; set; }
        public string? Reply { get; set; } = "reply";
        public int Calls;

        public async Task<ShellJudgeModelAnswer> AskAsync(Guid tenantId, string prompt, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Throw is not null) throw Throw;
            if (Hold is not null) await Hold.Task.WaitAsync(ct);
            return new ShellJudgeModelAnswer(Reply, "p/m", Reply is null ? "PROVIDER_ERROR" : null);
        }
    }

    private static ShellJudge Judge(TimeSpan? deadline = null) => new(NullLogger<ShellJudge>.Instance, deadline);

    private static Task<ShellJudgement> Run(ShellJudge judge, Reader reader, Model model, CancellationToken ct = default) =>
        judge.JudgeAsync(Tenant, "eval x", ShellReadContext.None, 70, reader, model, ct);

    [Test]
    public async Task TheEnginesAllow_WithinTheDial_Allows()
    {
        using var judge = Judge();

        var j = await Run(judge, new Reader(), new Model());

        j.Should().BeEquivalentTo(new { Outcome = "allowed", Allowed = true, ModelCalled = true, Model = "p/m", Level = 30 });
    }

    [Test]
    public async Task AFifthJudgeAtOnce_IsBusy_APersonsCall()
    {
        using var judge = Judge();
        var model = new Model { Hold = new TaskCompletionSource() };
        var running = Enumerable.Range(0, ShellJudge.MaxRunning).Select(_ => Run(judge, new Reader(), model)).ToList();
        while (Volatile.Read(ref model.Calls) < ShellJudge.MaxRunning) await Task.Delay(5);

        var fifth = await Run(judge, new Reader(), model);

        fifth.Should().BeEquivalentTo(new { Outcome = "busy", Allowed = false, ModelCalled = false });
        model.Hold.SetResult();
        (await Task.WhenAll(running)).Should().OnlyContain(j => j.Allowed);
        (await Run(judge, new Reader(), new Model())).Allowed.Should().BeTrue("a place is freed when a judge ends");
    }

    [Test]
    public async Task PastTheDeadline_ItIsAPersons()
    {
        using var judge = Judge(TimeSpan.FromMilliseconds(50));

        var j = await Run(judge, new Reader(), new Model { Hold = new TaskCompletionSource() });

        j.Should().BeEquivalentTo(new { Outcome = "timeout", Allowed = false, ModelCalled = true });
    }

    [Test]
    public void TheDefaultDeadline_Is20Seconds_AsDesktop() =>
        Judge().Deadline.Should().Be(TimeSpan.FromSeconds(20));

    [Test]
    public async Task NoReplyFromTheModel_OrAFailure_IsAPersons()
    {
        using var judge = Judge();

        (await Run(judge, new Reader(), new Model { Reply = null })).Outcome.Should().Be("model_failed");
        (await Run(judge, new Reader(), new Model { Throw = new HttpRequestException("down") })).Outcome.Should().Be("failed");
    }

    [Test]
    public async Task ACancelledCall_IsNotSwallowed()
    {
        using var judge = Judge();
        using var cts = new CancellationTokenSource();
        var pending = Run(judge, new Reader(), new Model { Hold = new TaskCompletionSource() }, cts.Token);
        cts.Cancel();

        await FluentActions.Awaiting(() => pending).Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task AReplyAllowedAboveTheDial_IsEscalated()
    {
        using var judge = Judge();
        var reader = new Reader { Verdict = new ShellJudgeVerdict("allowed", "fs.write", 85, new[] { new ShellJudgedAction(1, "fs.write", 85) }) };

        var j = await Run(judge, reader, new Model());

        j.Should().BeEquivalentTo(new { Outcome = "escalated", Allowed = false, Level = 85 });
    }
}
