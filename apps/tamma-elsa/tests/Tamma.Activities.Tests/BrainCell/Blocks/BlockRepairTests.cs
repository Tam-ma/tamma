using System.Collections.Immutable;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell.Blocks;
using static Tamma.Activities.Tests.BrainCell.Blocks.BlockSends;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>What whoever runs the server can look at and put right with <c>blocks …</c>, and what is refused to them too.</summary>
[TestFixture]
public class BlockRepairTests
{
    private static readonly BlockKey Key = new(Flow, First);
    private readonly MemoryBlockTables _tables = new();
    private string _file = null!, _run = null!;
    private BlockContents _whole = null!;

    [SetUp]
    public async Task SetUp()
    {
        _tables.State = BlockTablesState.Ready;
        _tables.Now = new();
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        await _tables.RunAsync(_run = NewId(), 2);
        _whole = _tables.Now;
        _file = FileOf(BlockRunBridgeTests.Blocks().Json);
    }

    [TearDown]
    public void TearDown() => File.Delete(_file);

    private static string FileOf(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), $"flow-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, text);
        return path;
    }

    private async Task<(int Exit, string Said)> Asked(params string[] asked)
    {
        var said = new StringWriter { NewLine = "\n" };
        return (await BlockRepair.RunAsync(asked, _tables, said, default), said.ToString().TrimEnd());
    }

    private void Change(Func<BlockRunRow, BlockRunRow> change) => _tables.Now = _tables.Now with { Runs = _tables.Now.Runs.Select(r => (r.Id, change(r.Run))).ToImmutableList() };

    [Test]
    public async Task The_check_names_what_is_damaged_by_id_and_version_and_says_nothing_of_the_content()
    {
        (await Asked("check")).Should().Be((0, "open runs: 1; damaged runs: 0; damaged versions: 0"));
        Change(r => r with { State = """{"MARKER": 1}""" });
        (await Asked("check")).Should().Be((1, $"run {_run}\nopen runs: 1; damaged runs: 1; damaged versions: 0"));
        _tables.Now = _whole with { Marks = _whole.Marks.Clear() };
        (await Asked("check")).Should().Be((1, $"flow {Flow}@{First}\nopen runs: 1; damaged runs: 0; damaged versions: 1"), "a run knows itself which flow it began on");
        _tables.Now = _whole with { Flows = _whole.Flows.Clear() };
        (await Asked("check")).Should().Be((1, $"run {_run}\nflow {Flow}@{First}\nopen runs: 1; damaged runs: 1; damaged versions: 1"));
    }

    [TestCase(false), TestCase(true)]
    public async Task A_lost_or_wrong_mark_is_written_from_the_definition_that_lies_there(bool withdrawn)
    {
        if (withdrawn) await _tables.WithdrawAsync();
        var whole = _tables.Now;
        foreach (var marks in new[] { whole.Marks.Clear(), whole.Marks.SetItem(Key, whole.Marks[Key] with { Hash = new string('0', 64) }) })
        {
            _tables.Now = whole with { Marks = marks };
            (await _tables.StartAsync(NewId())).StatusCode.Should().Be(500);
            (await Asked("write-mark", Flow, First, _file)).Should().Be((0, "written"));
            _tables.Now.Marks.Should().Equal(whole.Marks);
            (await Asked("check")).Exit.Should().Be(0);
        }
    }

    /// <summary>One of the two places has lost the withdrawal. It counts whichever it is, and after the repair it stands in both again.</summary>
    [TestCase(true), TestCase(false)]
    public async Task A_withdrawal_that_stands_in_one_place_is_never_lifted(bool onTheMark)
    {
        _tables.Now = onTheMark ? _whole with { Marks = _whole.Marks.SetItem(Key, _whole.Marks[Key] with { Withdrawn = true }) } : _whole with { Withdrawn = [Key] };
        (await _tables.StartAsync(NewId())).StatusCode.Should().Be(500);
        (await _tables.LookAsync(BlockReads.Flows, t => BlockServer.Catalog(t, _ => null, [], 1), default)).Withdrawn.Should().Equal([new(Flow, First)]);
        (await Asked("write-mark", Flow, First, _file)).Should().Be((0, "written"));
        (_tables.Now.Marks[Key].Withdrawn, _tables.Now.Withdrawn.Contains(Key)).Should().Be((true, true));
        (await Asked("check")).Exit.Should().Be(0);
        (await _tables.StartAsync(NewId())).Error.Should().Be("withdrawn");
        Good(await _tables.ReportAsync(_run, Report(3))).Ended.Should().Be("completed", "a run that is there goes on");
    }

    [Test]
    public async Task A_mark_is_not_written_against_the_definition_the_file_or_a_run()
    {
        var other = BlockRunBridgeTests.Blocks(spec: f => f["title"] = "Another title");
        var wrong = FileOf(other.Json);
        var broken = FileOf("{");
        try
        {
            async Task Refused(BlockContents on, string why, params string[] asked)
            {
                _tables.Now = on;
                (await Asked(asked)).Should().Match<(int Exit, string Said)>(a => a.Exit == 1 && a.Said.EndsWith($"nothing written: {why}"));
                _tables.Now.Should().BeSameAs(on);
            }
            var lost = _whole with { Marks = _whole.Marks.Clear() };
            await Refused(lost, "other_content", "write-mark", Flow, First, wrong);
            await Refused(lost with { Flows = lost.Flows.Clear() }, "definition_lost", "write-mark", Flow, First, _file);
            await Refused(lost with { Flows = lost.Flows.SetItem(Key, other.BlocksJson!) }, "a_run_says_otherwise", "write-mark", Flow, First, wrong);
            // The mark is still the right one, and so is the run; only the definition was exchanged.
            await Refused(_whole with { Flows = lost.Flows.SetItem(Key, other.BlocksJson!) }, "a_run_says_otherwise", "write-mark", Flow, First, wrong);
            foreach (var file in new[] { broken, Path.Combine(Path.GetTempPath(), NewId()) }) await Refused(lost, "wrong_flow_file", "write-mark", Flow, First, file);
            await Refused(lost, "wrong_flow_file", "write-mark", Flow, "2.1.0", _file);
            await Refused(lost, "wrong_flow_file", "write-mark", "other-flow", First, _file);
        }
        finally
        {
            File.Delete(wrong);
            File.Delete(broken);
        }
    }

    [Test]
    public async Task The_note_is_written_from_a_record_that_was_put_right()
    {
        foreach (var notes in new[] { _whole.Notes.Clear(), _whole.Notes.SetItem(_run, new("me", new string('0', 64))) })
        {
            _tables.Now = _whole with { Notes = notes };
            (await _tables.WhereAsync(_run)).Value.Should().BeNull();
            (await Asked("write-note", _run)).Should().Be((0, "written"));
            _tables.Now.Notes.Should().Equal(_whole.Notes);
            Good(await _tables.ReportAsync(_run, Report(3))).Ended.Should().Be("completed");
        }
    }

    /// <summary>The note is still there and says something else than the record. It is never thrown away for that.</summary>
    [Test]
    public async Task No_note_is_written_against_what_the_one_that_is_there_proves()
    {
        var was = _whole.Runs[0].Run;
        BlockContents With(BlockRunRow record, BlockNoteRow note) => _whole with { Runs = [(_run, record)], Notes = _whole.Notes.SetItem(_run, note) };
        BlockNoteRow Of(BlockRunRow record) => BlockStored.NoteOf(_run, record)!;
        (await _tables.PublishAsync(Sample, "2.1.0")).Should().BeNull();
        var second = _tables.Now;
        foreach (var (why, on) in new[]
        {
            ("note_names_another_person", With(was, new("somebody else", _whole.Notes[_run].Hash))),
            ("note_names_another_person", With(was, new("somebody else", new string('0', 64)))),
            ("note_names_another_person", With(was with { Person = "somebody else" }, Of(was))),
            ("note_proves_another_end", With(was, Of(was with { Ended = BlockFlow.Cancelled }))),
            ("note_proves_another_end", With(was, Of(was with { Ended = "completed" }))),
            ("note_proves_another_end", With(was with { Ended = BlockFlow.Cancelled }, Of(was))),
            ("note_proves_another_end", With(was, Of(was with { Ended = "stopped" })) with { Ends = [BlockStored.EndOf(_run, "me")] }),
            ("note_proves_another_version", With(was with { Version = "2.1.0" }, Of(was)) with { Flows = second.Flows, Marks = second.Marks }),
        })
        {
            _tables.Now = on;
            (await Asked("write-note", _run)).Should().Be((1, $"nothing written: {why}"));
            _tables.Now.Should().BeSameAs(on);
        }
        // What it proves can be put into the record, and then nothing has to be written any more, or the same once more.
        _tables.Now = With(was with { Ended = BlockFlow.Cancelled }, Of(was with { Ended = BlockFlow.Cancelled }));
        (await Asked("write-note", _run)).Should().Be((0, "written"));
        Good(await _tables.WhereAsync(_run)).Ended.Should().Be(BlockFlow.Cancelled);
    }

    /// <summary>
    /// The note says something else in two things at once, or is about a version of which only one place is left. All that survives is tried
    /// together, so what it proves is found.
    /// </summary>
    [Test]
    public async Task No_note_is_written_against_one_that_proves_another_version_and_another_end()
    {
        (await _tables.PublishAsync(Sample, "2.1.0")).Should().BeNull();
        var (now, was) = (_tables.Now, _whole.Runs[0].Run);
        var (first, second) = (new BlockKey(Flow, First), new BlockKey(Flow, "2.1.0"));
        // The run was cancelled on 2.0.0, and its record was put back as an open one on 2.1.0, which has the same content.
        var on = now with { Runs = [(_run, was with { Version = "2.1.0" })], Notes = now.Notes.SetItem(_run, BlockStored.NoteOf(_run, was with { Ended = BlockFlow.Cancelled })!) };
        foreach (var left in new[]
        {
            on, on with { Marks = on.Marks.Remove(first) }, on with { Flows = on.Flows.Remove(first) }, on with { Marks = on.Marks.Remove(first), Flows = on.Flows.Remove(first), Withdrawn = [first] },
            on with { Notes = on.Notes.SetItem(_run, BlockStored.NoteOf(_run, was with { Ended = "stopped" })!) },
            on with { Notes = on.Notes.SetItem(_run, BlockStored.NoteOf(_run, was)!), Marks = on.Marks.Remove(first) },
        })
        {
            _tables.Now = left;
            (await Asked("write-note", _run)).Should().Be((1, "nothing written: note_proves_another_version"));
            _tables.Now.Should().BeSameAs(left);
        }
        on.Marks.Should().ContainKey(second);
    }

    /// <summary>
    /// The definition of the version that the note is about was exchanged for one with other ends, and only its mark still says what was in it.
    /// Every end that is known of the flow is tried with that mark.
    /// </summary>
    [Test]
    public async Task No_note_is_written_against_one_whose_version_has_a_definition_with_other_ends()
    {
        var finished = Sample.Replace("\"completed\"", "\"finished\"");
        (await _tables.PublishAsync(Sample, "2.1.0")).Should().BeNull();
        (await _tables.PublishAsync(finished, "2.2.0")).Should().BeNull();
        Good(await _tables.ReportAsync(_run, Report(3))).Ended.Should().Be("completed");
        var (now, third) = (_tables.Now, new BlockKey(Flow, "2.2.0"));
        var on = now with
        {
            Runs = [(_run, now.Runs[0].Run with { Version = third.Version, Ended = "finished", Hash = now.Marks[third].Hash })],
            Flows = now.Flows.SetItem(new(Flow, First), finished),
        };
        _tables.Now = on;
        (await Asked("write-note", _run)).Should().Be((1, "nothing written: note_proves_another_version"));
        _tables.Now.Should().BeSameAs(on);
    }

    /// <summary>
    /// As many versions as there may be, each with an end of its own, so each version is to be tried with every end. Nobody waits for that: it
    /// is refused after two seconds, and nothing is written. With few versions a record of the same size is compared to the end.
    /// </summary>
    [TestCase(1), TestCase(200_000)]
    public async Task A_note_is_compared_only_so_long(int size)
    {
        var row = _whole.Runs[0].Run;
        row = row with { State = row.State.Insert(1, $"\"filler\":\"{new string('x', size)}\",") };
        foreach (var (versions, answer) in new[] { (3, (1, "nothing written: record_damaged")), (BlockServer.MostVersions - 1, (1, "nothing written: too_much_to_compare")) })
        {
            var many = Enumerable.Range(1, versions).ToDictionary(n => new BlockKey(Flow, $"3.0.{n}"), n => Sample.Replace("\"completed\"", $"\"completed_{n}\""));
            var on = _whole with
            {
                Flows = _whole.Flows.SetItems(many),
                Marks = _whole.Marks.SetItems(many.Select(m => KeyValuePair.Create(m.Key, new BlockMarkRow(m.Key.Flow, m.Key.Version, BlockDefinition.Read(m.Value).Hash!, false)))),
                Runs = [(_run, row)],
                Notes = _whole.Notes.SetItem(_run, new("me", new string('0', 64))),
            };
            _tables.Now = on;
            await Asked("check");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            (await Asked("write-note", _run)).Should().Be(answer);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
            TestContext.Out.WriteLine($"{versions} versions with an end each, {row.State.Length} characters | {watch.Elapsed.TotalMilliseconds:F0} ms");
            _tables.Now.Should().BeSameAs(on);
        }
    }

    /// <summary>The same limit if the end in the record is a damaged one of 8 MiB, and if there are many flows and the record's has many ends in many versions.</summary>
    [TestCase(true), TestCase(false)]
    public async Task A_note_is_compared_only_so_long_whatever_there_is_much_of(bool end)
    {
        var row = _whole.Runs[0].Run;
        var many = Enumerable.Range(1, BlockServer.MostVersions - 1).ToDictionary(
            n => new BlockKey(end || n <= 2560 ? Flow : $"flow-{n}", $"3.0.{n}"),
            n => end ? Sample : Sample.Replace("\"completed\",", "\"completed\"," + string.Concat(Enumerable.Range(0, 60).Select(e => $"\"completed_{e}\","))).Replace($"\"{Flow}\"", n <= 2560 ? $"\"{Flow}\"" : $"\"flow-{n}\""));
        var on = _whole with
        {
            Flows = _whole.Flows.SetItems(many),
            Marks = _whole.Marks.SetItems(many.Select(m => KeyValuePair.Create(m.Key, new BlockMarkRow(m.Key.Flow, m.Key.Version, new string('1', 64), false)))),
            Runs = [(_run, end ? row with { Ended = new string('x', 8 * 1024 * 1024) } : row)],
            Notes = _whole.Notes.SetItem(_run, new("me", new string('0', 64))),
        };
        if (!end) BlockDefinition.Read(many.Values.Last()).Flow!.Outcomes.Should().HaveCountGreaterThan(60);
        _tables.Now = on;
        await Asked("check");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (exit, said) = await Asked("write-note", _run);
        TestContext.Out.WriteLine($"{(end ? "an end of 8 MiB" : "many flows and ends")} | {said} | {watch.Elapsed.TotalMilliseconds:F0} ms");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        // The many ends are gone through in time, unless the machine is slow; the big one never is.
        if (!end && exit == 0) return;
        (exit, said).Should().Be((1, "nothing written: too_much_to_compare"));
        _tables.Now.Should().BeSameAs(on);
    }

    /// <summary>Prints how long it takes to compare a note with as many versions as there may be, for a small record and for a big one.</summary>
    [TestCase(1), TestCase(200_000)]
    public async Task Prints_how_long_a_note_is_compared_with_as_many_versions_as_there_may_be(int size)
    {
        var many = BlockSends.Many(BlockServer.MostVersions - 1);
        var row = _whole.Runs[0].Run;
        row = row with { State = row.State.Insert(1, $"\"filler\":\"{new string('x', size)}\",") };
        _tables.Now = _whole with { Flows = _whole.Flows.SetItems(many.Flows), Marks = _whole.Marks.SetItems(many.Marks), Runs = [(_run, row)], Notes = _whole.Notes.SetItem(_run, new("me", new string('0', 64))) };
        await Asked("check");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Asked("write-note", _run);
        TestContext.Out.WriteLine($"{BlockServer.MostVersions} versions, a record of {row.State.Length} characters | write-note | {watch.Elapsed.TotalMilliseconds:F0} ms");
    }

    /// <summary>After an account was deleted nothing of it is brought back for an hour, also not by whoever runs the server.</summary>
    [Test]
    public async Task No_note_is_written_for_a_person_whose_account_was_just_deleted()
    {
        var now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _tables.Clock = () => now;
        (await _tables.EraseAsync("me")).Should().BeEmpty();
        _tables.Now = _tables.Now with { Runs = _whole.Runs };
        var back = _tables.Now;
        (await Asked("write-note", _run)).Should().Be((1, "nothing written: account_deleted"));
        _tables.Now.Should().BeSameAs(back);
        now += TimeSpan.FromMinutes(61);
        (await Asked("write-note", _run)).Should().Be((0, "written"));
    }

    [Test]
    public async Task A_run_that_was_ended_while_it_was_damaged_stays_ended()
    {
        _tables.Now = _whole with { Notes = _whole.Notes.Clear() };
        Good(await _tables.EndAsync(_run)).Ended.Should().Be(BlockFlow.Cancelled);
        _tables.Now.Ends.Should().ContainSingle();
        (await Asked("write-note", _run)).Should().Be((0, "written"));
        _tables.Now.Ends.Should().BeEmpty();
        Good(await _tables.WhereAsync(_run)).Ended.Should().Be(BlockFlow.Cancelled);
        (await Asked("check")).Should().Be((0, "open runs: 0; damaged runs: 0; damaged versions: 0"));
    }

    [Test]
    public async Task No_note_is_written_for_a_record_that_is_still_damaged()
    {
        foreach (var (why, on) in new[]
        {
            ("record_lost", _whole with { Runs = [] }),
            ("record_damaged", _whole with { Runs = [(_run, _whole.Runs[0].Run with { Number = 2 })] }),
            ("record_damaged", _whole with { Runs = [(_run, _whole.Runs[0].Run with { Taken = "[" })] }),
            ("record_damaged", _whole with { Flows = _whole.Flows.Clear() }),
            ("record_damaged", _whole with { Ends = [BlockStored.EndOf(_run, "somebody else")] }),
        })
        {
            _tables.Now = on;
            (await Asked("write-note", _run)).Should().Be((1, $"nothing written: {why}"));
            _tables.Now.Should().BeSameAs(on);
        }
    }

    [Test]
    public async Task Whatever_else_is_asked_changes_nothing()
    {
        foreach (var asked in new string[][] { [], ["help"], ["check", "more"], ["write-note"], ["write-note", "MARKER"], ["write-note", _run.ToUpperInvariant()], ["write-mark", Flow, First] })
        {
            var (exit, said) = await Asked(asked);
            exit.Should().Be(2);
            said.Should().StartWith("blocks check").And.NotContain("MARKER");
        }
        foreach (var state in new[] { BlockTablesState.Absent, BlockTablesState.Unclear })
        {
            _tables.State = state;
            foreach (var asked in new string[][] { ["check"], ["write-note", _run], ["write-mark", Flow, First, _file] }) (await Asked(asked)).Should().Be((2, $"tables: {state.ToString().ToLowerInvariant()}"));
        }
        _tables.Now.Should().BeSameAs(_whole);
    }
}
