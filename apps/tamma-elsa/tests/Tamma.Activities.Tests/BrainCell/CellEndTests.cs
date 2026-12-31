using System.Collections.Concurrent;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class CellEndTests
{
    /// <summary>A new one for each test and never disposed: a limit may still run out after its test.</summary>
    private BlockingCollection<int> _ended = null!;

    [Test]
    public void A_stop_that_hangs_is_ended_after_its_limit()
    {
        var cell = new CellEnd(_ended.Add, TextWriter.Null);

        cell.Stopping(TimeSpan.FromMilliseconds(300));

        _ended.TryTake(out _, 50).Should().BeFalse("services get their time to stop first");
        _ended.TryTake(out var code, 10_000).Should().BeTrue();
        code.Should().NotBe(0);
    }

    [Test]
    public void An_unhandled_error_is_written_down_and_ends_the_process()
    {
        var errors = new StringWriter();

        new CellEnd(_ended.Add, errors).Unhandled(new TimeoutException("no answer"), TimeSpan.FromMinutes(1));

        _ended.TryTake(out var code, 0).Should().BeTrue();
        code.Should().Be(CellEnd.AbortedExitCode);
        errors.ToString().Should().Contain(nameof(TimeoutException));
    }

    [Test]
    public void An_unhandled_error_ends_the_process_even_when_nothing_can_be_written()
    {
        using var release = new ManualResetEventSlim();
        var cell = new CellEnd(_ended.Add, new BlockedWriter(release));

        var handler = Task.Factory.StartNew(() => cell.Unhandled(new TimeoutException(), TimeSpan.FromMilliseconds(100)), TaskCreationOptions.LongRunning);

        _ended.TryTake(out var code, 10_000).Should().BeTrue();
        code.Should().Be(CellEnd.AbortedExitCode);
        release.Set();
        handler.Wait(10_000).Should().BeTrue();
    }

    /// <summary>A message can quote a run's data, at any depth. What is written has the types and the methods.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public void What_is_written_about_an_error_has_none_of_its_messages(bool blocked)
    {
        using var release = new ManualResetEventSlim(!blocked);
        var errors = new BlockedWriter(release);
        Exception error;
        try { FailWithInner(); throw new AssertionException("it did not fail"); }
        catch (InvalidOperationException e) { error = e; }

        var handler = Task.Factory.StartNew(() => new CellEnd(_ended.Add, errors).Unhandled(error, TimeSpan.FromMilliseconds(100)), TaskCreationOptions.LongRunning);

        _ended.TryTake(out _, 10_000).Should().BeTrue();
        release.Set();
        handler.Wait(10_000).Should().BeTrue();
        var text = errors.Given + errors;
        text.Should().NotContain("PRIVATE").And.StartWith("Unhandled exception.")
            .And.Contain(typeof(InvalidOperationException).FullName).And.Contain(typeof(AggregateException).FullName)
            .And.Contain(typeof(TimeoutException).FullName).And.Contain(typeof(FormatException).FullName)
            .And.Contain(nameof(FailWithInner)).And.Contain(nameof(FailInside));

        var other = new StringWriter();
        new CellEnd(_ended.Add, other).Unhandled("PRIVATE-TEXT", TimeSpan.FromMinutes(1));
        other.ToString().Should().Contain("System.String").And.NotContain("PRIVATE");
    }

    private static void FailWithInner()
    {
        try { FailInside(); }
        catch (Exception e) { throw new InvalidOperationException("PRIVATE-OUTER", new AggregateException("PRIVATE-MANY", e, new FormatException("PRIVATE-SECOND"))); }
    }

    private static void FailInside() => throw new TimeoutException("PRIVATE-INNER") { Data = { ["PRIVATE-KEY"] = "PRIVATE-VALUE" } };

    /// <summary>.NET gives its services 30 seconds by default; the limit must leave them that time.</summary>
    [Test]
    public void The_limit_is_longer_than_the_time_the_services_have()
        => CellEnd.StopLimit.Should().BeGreaterThan(new Microsoft.Extensions.Hosting.HostOptions().ShutdownTimeout);

    [SetUp]
    public void SetUp() => _ended = [];

    private sealed class BlockedWriter(ManualResetEventSlim release) : StringWriter
    {
        public string? Given { get; private set; }

        public override void WriteLine(string? value)
        {
            Given = value;
            release.Wait();
        }
    }
}
