using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainCell.Blocks;
using static Tamma.Activities.Tests.BrainCell.Blocks.BlockSends;
using Arr = System.Collections.Generic.List<object?>;

namespace Tamma.Activities.Tests.BrainCell.Blocks;

/// <summary>
/// The tables for runs in the form <c>blocks.v1</c> on a real PostgreSQL: what the database refuses by itself, that a change is there whole or
/// not at all, and that every message gets the answer it gets from the tables in memory, which are held to the form's example server.
/// Every test has a schema of its own.
/// </summary>
[TestFixture]
[Category("Postgres")]
public class PostgresBlockTablesTests
{
    private static readonly BlockAsker Other = new("somebody-else", true);
    private string _conn = null!, _schema = null!;
    private PostgresBlockTables _tables = null!;

    [SetUp]
    public async Task SetUp()
    {
        if (Environment.GetEnvironmentVariable(BrainCellPostgresTests.ConnEnvVar) is not { Length: > 0 } conn) { Assert.Ignore($"{BrainCellPostgresTests.ConnEnvVar} is not set."); return; }
        (_conn, _schema) = (conn, NewSchema());
        _tables = await MadeAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_schema is not null) await RunAsync($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE");
    }

    private static string NewSchema() => $"blocks_{Guid.NewGuid():N}"[..20];
    /// <summary>As another cell has them: with connections and knowledge of its own.</summary>
    private PostgresBlockTables Cell(string? schema = null, string? conn = null) => new(conn ?? _conn, NullLogger.Instance, schema ?? _schema);

    private async Task<PostgresBlockTables> MadeAsync(string? schema = null)
    {
        var cell = Cell(schema);
        await cell.EnsureAsync(default);
        cell.State.Should().Be(BlockTablesState.Ready);
        return cell;
    }

    // ── Behind the engine's back ────────────────────────────────────────────

    private async Task RunAsync(string sql, string? conn = null, params (string Name, object Value)[] values)
    {
        await using var c = new NpgsqlConnection(conn ?? _conn);
        await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(sql, c);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }

    /// <summary>One transaction; <c>{runs}</c> and so on stand for the tables.</summary>
    private Task DoAsync(string sql, params (string Name, object Value)[] values) => RunAsync(In(sql), null, values);

    private string In(string sql, string? schema = null)
        => PostgresBlockTables.Tables.Aggregate(sql, (s, t) => s.Replace("{" + t[PostgresBlockTables.Prefix.Length..] + "}", $"\"{schema ?? _schema}\".{t}")).Replace("{open}", $"\"{schema ?? _schema}\".{PostgresBlockTables.OpenRuns}");

    /// <summary>The database says no, with this code, and nothing has changed.</summary>
    private async Task NoAsync(string code, string sql, params (string Name, object Value)[] values)
    {
        var before = Kept(await NowAsync());
        var refused = await FluentActions.Awaiting(() => DoAsync(sql, values)).Should().ThrowAsync<PostgresException>(sql);
        refused.Which.SqlState.Should().Be(code, sql);
        Kept(await NowAsync()).Should().Be(before);
    }

    private async Task<List<T>> RowsAsync<T>(string sql, Func<NpgsqlDataReader, T> row, string? schema = null)
    {
        await using var c = new NpgsqlConnection(_conn);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(In(sql, schema), c);
        await using var reader = await command.ExecuteReaderAsync();
        var all = new List<T>();
        while (await reader.ReadAsync()) all.Add(row(reader));
        return all;
    }

    /// <summary>Everything in the tables, read without the engine.</summary>
    private async Task<BlockContents> NowAsync(string? schema = null) => new()
    {
        Flows = (await RowsAsync("SELECT name, version, definition::text FROM {flows}", r => (Key: new BlockKey(r.GetString(0), r.GetString(1)), Json: r.GetString(2)), schema)).ToImmutableDictionary(f => f.Key, f => f.Json),
        Marks = (await RowsAsync("SELECT name, version, flow, flow_version, hash, withdrawn FROM {flow_marks}", r => (Key: new BlockKey(r.GetString(0), r.GetString(1)), Mark: new BlockMarkRow(r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5))), schema)).ToImmutableDictionary(m => m.Key, m => m.Mark),
        Withdrawn = (await RowsAsync("SELECT name, version FROM {flow_withdrawn}", r => new BlockKey(r.GetString(0), r.GetString(1)), schema)).ToImmutableHashSet(),
        Runs = (await RowsAsync("SELECT run_id::text, person, computer::text, flow, version, hash, inputs::text, number, block, ended, loops::text, taken::text, state::text FROM {runs} ORDER BY begun_at, run_id",
            r => (r.GetString(0), new BlockRunRow(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetInt32(7), r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9), r.GetString(10), r.GetString(11), r.GetString(12))), schema)).ToImmutableList(),
        Notes = (await RowsAsync("SELECT run_id::text, person, hash FROM {run_notes}", r => (Id: r.GetString(0), Note: new BlockNoteRow(r.GetString(1), r.GetString(2))), schema)).ToImmutableDictionary(n => n.Id, n => n.Note, StringComparer.Ordinal),
        Ends = (await RowsAsync("SELECT run_key::text, run::text, person, hash FROM {run_ends} ORDER BY id", r => new BlockEndRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)), schema)).ToImmutableList(),
        Openings = (await RowsAsync("SELECT flow, open, since, index_seq FROM {flow_openings}", r => (Flow: r.GetString(0), Row: (Open: r.GetBoolean(1), Since: r.GetFieldValue<DateTimeOffset>(2), Seq: r.GetInt64(3))), schema)).ToImmutableDictionary(o => o.Flow, o => o.Row, StringComparer.Ordinal),
        Erased = (await RowsAsync("SELECT person_hash, erased_at FROM {erased}", r => (Hash: r.GetString(0), At: r.GetFieldValue<DateTimeOffset>(1)), schema)).ToImmutableDictionary(e => e.Hash, e => e.At, StringComparer.Ordinal),
    };

    /// <summary>All that is stored, to be compared. Whose account was deleted is in it; when, only where <see cref="ErasedAsync"/> is asked too.</summary>
    private static string Kept(BlockContents c) => $"{BlockStoresTests.Pack.Kept(c)} {string.Join(' ', c.Erased.Keys.Order(StringComparer.Ordinal))} "
        + string.Join(' ', c.Openings.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => $"{o.Key} {o.Value.Open} {o.Value.Since:O} {o.Value.Seq}"));
    private async Task<string> ErasedAsync() => string.Join('\n', await RowsAsync("SELECT person_hash || ' ' || erased_at FROM {erased} ORDER BY 1", r => r.GetString(0)));

    /// <summary>Ends the session that holds this lock and waits until the lock is free. <paramref name="name"/>: as <see cref="PostgresAdvisoryDistributedLockProvider"/> takes it.</summary>
    internal static async Task EndHolderAsync(string conn, string name)
    {
        const string held = "FROM pg_locks WHERE locktype = 'advisory' AND granted AND objsubid = 1 AND (classid::bigint << 32) | objid::bigint = @k";
        await using var c = new NpgsqlConnection(conn);
        await c.OpenAsync();
        async Task<long> Ask(string sql)
        {
            await using var command = new NpgsqlCommand(sql, c);
            command.Parameters.AddWithValue("k", PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(name));
            return (long)(await command.ExecuteScalarAsync())!;
        }
        (await Ask($"SELECT count(pg_terminate_backend(pid)) {held}")).Should().Be(1, "exactly one session holds it");
        for (var n = 0; await Ask($"SELECT count(*) {held}") > 0; n++) { n.Should().BeLessThan(500); await Task.Delay(20); }
    }

    /// <summary>These contents and nothing else, also such as no write of the engine leaves: keys between tables and triggers are off. Null, or the code of the refusal.</summary>
    private async Task<string?> LayAsync(BlockContents c, string schema)
    {
        await using var conn = new NpgsqlConnection(_conn);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var all = new NpgsqlBatch(conn);
        void Add(string sql, params object?[] values)
        {
            var command = new NpgsqlBatchCommand(In(sql, schema));
            foreach (var v in values) command.Parameters.Add(v is null ? new NpgsqlParameter { Value = DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text } : new NpgsqlParameter { Value = v });
            all.BatchCommands.Add(command);
        }
        Add("SET LOCAL session_replication_role = replica");
        foreach (var t in PostgresBlockTables.Tables) Add($"DELETE FROM {{{t[PostgresBlockTables.Prefix.Length..]}}}");
        foreach (var (k, json) in c.Flows) Add("INSERT INTO {flows} (name, version, definition) VALUES ($1, $2, $3::json)", k.Flow, k.Version, json);
        foreach (var (k, m) in c.Marks) Add("INSERT INTO {flow_marks} (name, version, flow, flow_version, hash, withdrawn) VALUES ($1, $2, $3, $4, $5, $6)", k.Flow, k.Version, m.Flow, m.Version, m.Hash, m.Withdrawn);
        foreach (var k in c.Withdrawn) Add("INSERT INTO {flow_withdrawn} (name, version) VALUES ($1, $2)", k.Flow, k.Version);
        var began = 0;
        foreach (var (id, r) in c.Runs)
            Add("""
                INSERT INTO {runs} (run_id, person, computer, flow, version, hash, inputs, number, block, ended, loops, taken, state, begun_at)
                VALUES ($1::uuid, $2, $3::uuid, $4, $5, $6, $7::json, $8, $9, $10, $11::json, $12::json, $13::json, 'epoch'::timestamptz + $14 * interval '1 second')
                """, id, r.Person, r.Computer, r.Flow, r.Version, r.Hash, r.Inputs, r.Number, r.Block, r.Ended, r.Loops, r.Taken, r.State, began++);
        foreach (var (id, n) in c.Notes) Add("INSERT INTO {run_notes} (run_id, person, hash) VALUES ($1::uuid, $2, $3)", id, n.Person, n.Hash);
        foreach (var e in c.Ends) Add("INSERT INTO {run_ends} (run_key, run, person, hash) VALUES ($1::uuid, $2::uuid, $3, $4)", e.Key, e.Run, e.Person, e.Hash);
        foreach (var (flow, o) in c.Openings) Add("INSERT INTO {flow_openings} (flow, open, since, index_seq) VALUES ($1, $2, $3, $4)", flow, o.Open, o.Since, o.Seq);
        foreach (var (hash, at) in c.Erased) Add("INSERT INTO {erased} (person_hash, erased_at) VALUES ($1, $2)", hash, at);
        try
        {
            await all.ExecuteNonQueryAsync();
            await tx.CommitAsync();
            return null;
        }
        catch (PostgresException ex) { return ex.SqlState; }
        catch (Exception ex) when (ex is EncoderFallbackException || ex.InnerException is EncoderFallbackException) { return "half a character"; }
    }

    /// <summary>Each table of the list, and there is no other one, changes what is compared when its rows are gone.</summary>
    [Test]
    public async Task Every_table_is_in_what_is_compared()
    {
        var run = await RunOfSampleAsync();
        await _tables.WorkAsync(BlockReads.FlowsAlone, t => (true, BlockServer.Open(t, 1, [(Flow, true)])), default);
        var now = await NowAsync();
        var whole = now with { Withdrawn = [new(Flow, First)], Ends = [BlockStored.EndOf(run, Me.Person)], Erased = now.Erased.SetItem(BlockErased.HashOf(Me.Person), now.Openings[Flow].Since) };
        (await RowsAsync($"SELECT tablename::text FROM pg_tables WHERE schemaname = '{_schema}'", r => r.GetString(0))).Should().BeEquivalentTo(PostgresBlockTables.Tables);
        foreach (var table in PostgresBlockTables.Tables)
        {
            (await LayAsync(whole, _schema)).Should().BeNull();
            Kept(await NowAsync()).Should().Be(Kept(whole));
            await RunAsync($"SET LOCAL session_replication_role = replica; DELETE FROM \"{_schema}\".{table}");
            Kept(await NowAsync()).Should().NotBe(Kept(whole), table);
        }
    }

    /// <summary>The fields of a new run and its note; each can be exchanged for another piece of SQL. The rest is as in a run that is there.</summary>
    private string AnotherRun(string like, string id, string field = "", string value = "", bool note = true)
    {
        var fields = new[] { "run_id", "person", "computer", "flow", "version", "hash", "inputs", "number", "block", "ended", "loops", "taken", "state" };
        var values = fields.Select(f => f == field ? value : f == "run_id" ? $"'{id}'" : f);
        return $"INSERT INTO {{runs}} ({string.Join(", ", fields)}) SELECT {string.Join(", ", values)} FROM {{runs}} WHERE run_id = '{like}';"
            + (note ? $" INSERT INTO {{run_notes}} (run_id, person, hash) SELECT '{id}', person, hash FROM {{run_notes}} WHERE run_id = '{like}';" : "");
    }

    private async Task<string> RunOfSampleAsync(int reports = 2)
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        var run = NewId();
        await _tables.RunAsync(run, reports);
        return run;
    }

    /// <summary>The form has no limit on the number of fields and inputs, only on the size of the file.</summary>
    [TestCase(257, 257)]
    [TestCase(4500, 0)]
    [TestCase(0, 4500)]
    [TestCase(3500, 3500)]
    public async Task A_run_with_very_many_fields_is_kept_whole(int fields, int inputs)
    {
        (await _tables.PublishAsync(Wide(fields, inputs))).Should().BeNull();
        var (run, state) = (NewId(), Object(WideState(fields).ToJsonString()));
        Good(await _tables.StartAsync(run, inputs: Object(WideInputs(inputs).ToJsonString())));
        var first = new BlockReport(Computer, Flow, First, "look", 1, "ready", state);
        for (var n = 0; n < 2; n++) Good(await _tables.ReportAsync(run, first)).Number.Should().Be(2);
        Good(await _tables.ReportAsync(run, Report(2)));
        Good(await _tables.ReportAsync(run, Report(3))).Ended.Should().Be("completed");
        Good(await _tables.WhereAsync(run)).State.Should().HaveCount(fields + 3);
        (await _tables.CountOpenAsync(default)).Should().Be(0);
    }

    // ── What the database refuses by itself ─────────────────────────────────

    [Test]
    public async Task A_field_that_is_missing_or_of_another_kind_is_refused()
    {
        var run = await RunOfSampleAsync();
        await DoAsync(AnotherRun(run, NewId()));
        foreach (var no in new[] { "''", "'word'", "'3f0c8a52-1b7e-4a53-9f0e-2f6f5d0a7c1'", "'3f0c8a52-1b7e-4a53-9f0e-2f6f5d0a7c112'" })
            foreach (var field in new[] { "run_id", "computer" }) await NoAsync("22P02", AnotherRun(run, NewId(), field, $"{no}::uuid"));
        foreach (var field in new[] { "run_id", "person", "computer", "flow", "version", "hash", "inputs", "number", "block", "loops", "taken", "state" }) await NoAsync("23502", AnotherRun(run, NewId(), field, "NULL"));
        foreach (var field in new[] { "person", "block", "ended" }) await NoAsync("23514", AnotherRun(run, NewId(), field, "''"));
        foreach (var no in new[] { "0", "-1" }) await NoAsync("23514", AnotherRun(run, NewId(), "number", no));
        await NoAsync("22003", AnotherRun(run, NewId(), "number", "3000000000"));
        foreach (var no in new[] { "''", "repeat('0', 63)", "repeat('0', 65)", "repeat('F', 64)", "repeat('0', 64) || chr(10)" }) await NoAsync("23514", AnotherRun(run, NewId(), "hash", no));
        foreach (var field in new[] { "inputs", "loops", "taken", "state" })
            foreach (var no in new[] { "''", "'{'", "'nothing'", "'NaN'" }) await NoAsync("22P02", AnotherRun(run, NewId(), field, $"{no}::json"));

        foreach (var no in new[] { "2.0", "02.0.0", "2.0.0.0", "2.0.0-a", " 2.0.0", "2.0.0\n", "", "1234567890.0.0" })
            await NoAsync("23514", "INSERT INTO {flows} VALUES ('x', @v, '{}'); INSERT INTO {flow_marks} VALUES ('x', @v, 'x', @v, repeat('0', 64), false)", ("v", no));
        const string mark = "INSERT INTO {flows} VALUES ('x', '1.0.0', '{}'); INSERT INTO {flow_marks} ";
        await NoAsync("23514", mark + "VALUES ('x', '1.0.0', 'y', '1.0.0', repeat('0', 64), false)");
        await NoAsync("23514", mark + "VALUES ('x', '1.0.0', 'x', '1.0.1', repeat('0', 64), false)");
        await NoAsync("23514", mark + "VALUES ('x', '1.0.0', 'x', '1.0.0', 'short', false)");
        await NoAsync("23502", mark + "VALUES ('x', '1.0.0', 'x', '1.0.0', repeat('0', 64), NULL)");
        await NoAsync("23502", mark + "(name, version, flow, flow_version, hash) VALUES ('x', '1.0.0', 'x', '1.0.0', repeat('0', 64))");
        await NoAsync("42601", mark + "VALUES ('x', '1.0.0', 'x', '1.0.0', repeat('0', 64), false, 1)");
        await NoAsync("23514", "INSERT INTO {flows} VALUES ('', '1.0.0', '{}'); INSERT INTO {flow_marks} VALUES ('', '1.0.0', '', '1.0.0', repeat('0', 64), false)");
        await NoAsync("23514", $"INSERT INTO {{run_ends}} (run_key, run, person, hash) VALUES ('{run}', '{NewId()}', 'me', repeat('0', 64))");
        await NoAsync("23514", $"INSERT INTO {{run_ends}} (run_key, run, person, hash) VALUES ('{run}', '{run}', '', repeat('0', 64))");
    }

    [Test]
    public async Task An_id_in_capitals_is_the_same_id()
    {
        var run = await RunOfSampleAsync();
        await NoAsync("23505", AnotherRun(run, run.ToUpperInvariant()));
        (await NowAsync()).Runs.Single().Id.Should().Be(run);
        (await RowsAsync($"SELECT 1 FROM {{runs}} WHERE run_id = '{run.ToUpperInvariant()}'", r => r.GetInt32(0))).Should().HaveCount(1);
    }

    [Test]
    public async Task What_belongs_together_is_written_and_removed_together()
    {
        var run = await RunOfSampleAsync();
        // Both halves in one transaction, in either order; one alone is refused at its end.
        await NoAsync("23503", AnotherRun(run, NewId(), note: false));
        await NoAsync("23503", $"INSERT INTO {{run_notes}} VALUES ('{NewId()}', 'me', repeat('0', 64))");
        await NoAsync("23503", $"DELETE FROM {{runs}} WHERE run_id = '{run}'");
        await NoAsync("23503", $"DELETE FROM {{run_notes}} WHERE run_id = '{run}'");
        const string flow = "INSERT INTO {flows} VALUES ('x', '1.0.0', '{}');", mark = "INSERT INTO {flow_marks} VALUES ('x', '1.0.0', 'x', '1.0.0', repeat('0', 64), false);";
        await NoAsync("23503", flow);
        await NoAsync("23503", mark);
        await DoAsync(mark + flow);
        await NoAsync("23503", "DELETE FROM {flows} WHERE name = 'x'");
        await NoAsync("23503", "DELETE FROM {flow_marks} WHERE name = 'x'");
        await DoAsync("DELETE FROM {flow_marks} WHERE name = 'x'; DELETE FROM {flows} WHERE name = 'x'");

        // A run keeps its version, and the content of it.
        await NoAsync("23503", "DELETE FROM {flows}; DELETE FROM {flow_marks}");
        await NoAsync("23503", "UPDATE {flow_marks} SET hash = repeat('0', 64)");
        await NoAsync("23503", AnotherRun(run, NewId(), "version", "'2.1.0'"));
        await NoAsync("23503", AnotherRun(run, NewId(), "flow", "'other-flow'"));
        await NoAsync("23503", AnotherRun(run, NewId(), "hash", "repeat('0', 64)"));

        // A withdrawal stands in both places or in none.
        await NoAsync("23000", "UPDATE {flow_marks} SET withdrawn = true");
        await NoAsync("23000", "INSERT INTO {flow_withdrawn} SELECT name, version FROM {flow_marks}");
        await NoAsync("23503", "INSERT INTO {flow_withdrawn} VALUES ('x', '1.0.0')");
        await DoAsync("INSERT INTO {flow_withdrawn} SELECT name, version FROM {flow_marks}; UPDATE {flow_marks} SET withdrawn = true");
        await NoAsync("23000", "DELETE FROM {flow_withdrawn}");
        await NoAsync("23000", "UPDATE {flow_marks} SET withdrawn = false");
        Good(await _tables.ReportAsync(run, Report(3))).Ended.Should().Be("completed");
    }

    [Test]
    public async Task A_key_never_changes_also_not_with_both_halves_at_once()
    {
        var run = await RunOfSampleAsync();
        var (free, taken) = (NewId(), NewId());
        await _tables.RunAsync(taken, 1);
        (await _tables.PublishAsync(Sample, "2.1.0")).Should().BeNull();
        (await _tables.WithdrawAsync("2.1.0")).Should().BeNull();
        await DoAsync($"INSERT INTO {{run_ends}} (run_key, run, person, hash) VALUES ('{free}', '{free}', 'me', repeat('0', 64))");
        foreach (var to in new[] { free, taken })
        {
            await NoAsync("23000", $"UPDATE {{runs}} SET run_id = '{to}' WHERE run_id = '{run}'");
            await NoAsync("23000", $"UPDATE {{run_notes}} SET run_id = '{to}' WHERE run_id = '{run}'");
            await NoAsync("23000", $"UPDATE {{runs}} SET run_id = '{to}' WHERE run_id = '{run}'; UPDATE {{run_notes}} SET run_id = '{to}' WHERE run_id = '{run}'");
        }
        await NoAsync("23000", $"UPDATE {{run_ends}} SET run_key = '{run}', run = '{run}'");
        await NoAsync("428C9", "UPDATE {run_ends} SET id = 7");
        foreach (var to in new[] { "version = '9.0.0'", "version = '2.0.0'", "name = 'x'" })
        {
            await NoAsync("23000", $"UPDATE {{flows}} SET {to} WHERE version = '2.1.0'");
            await NoAsync("23000", $"UPDATE {{flow_marks}} SET {to}, flow_{(to.StartsWith("name") ? "version = flow_version" : to)} WHERE version = '2.1.0'");
            await NoAsync("23000", $"UPDATE {{flow_withdrawn}} SET {to} WHERE version = '2.1.0'");
        }
        await NoAsync("23000", "UPDATE {flows} SET version = '9.0.0' WHERE version = '2.1.0'; UPDATE {flow_marks} SET version = '9.0.0', flow_version = '9.0.0' WHERE version = '2.1.0'");
    }

    // ── The same answers as in memory ───────────────────────────────────────

    private static bool IsJson(string text)
    {
        try { using var _ = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 10_000 }); return true; }
        catch (JsonException) { return false; }
    }

    private static bool IsText(string? text)
    {
        try { return text is null || !text.Contains('\0') && new UTF8Encoding(false, throwOnInvalidBytes: true).GetByteCount(text) >= 0; }
        catch (EncoderFallbackException) { return false; }
    }

    /// <summary>What the database takes, apart from what belongs together. Said here a second time and in other words, to be compared with what it does.</summary>
    private static bool Fits(BlockContents c)
    {
        static bool Id(string x) => Guid.TryParseExact(x, "D", out var g) && g.ToString() == x;
        static bool Hash(string x) => x.Length == 64 && x.All(ch => char.IsAsciiDigit(ch) || ch is >= 'a' and <= 'f');
        static bool Version(string x) => x.Split('.') is { Length: 3 } parts && parts.All(p => p.Length is > 0 and < 10 && p.All(char.IsAsciiDigit) && (p.Length == 1 || p[0] != '0'));
        return c.Flows.All(f => Version(f.Key.Version) && IsJson(f.Value) && NamesItself(f.Key.Flow, f.Value))
            && c.Marks.All(m => m.Key == new BlockKey(m.Value.Flow, m.Value.Version) && m.Key.Flow != "" && Version(m.Key.Version) && Hash(m.Value.Hash))
            && c.Runs.All(r => r.Run is var x && Id(r.Id) && Id(x.Computer) && x.Person != "" && x.Block != "" && x.Ended != "" && x.Number > 0 && Hash(x.Hash)
                && new[] { x.Person, x.Flow, x.Version, x.Block, x.Ended }.All(IsText) && new[] { x.Inputs, x.Loops, x.Taken, x.State }.All(IsJson))
            && c.Notes.All(n => Id(n.Key) && n.Value.Person != "" && IsText(n.Value.Person) && Hash(n.Value.Hash))
            && c.Ends.All(e => Id(e.Key) && e.Run == e.Key && e.Person != "" && IsText(e.Person) && Hash(e.Hash));
    }

    /// <summary>A definition that says of itself which flow it is says the name it stands under. To find that out the database reads every text in it.</summary>
    private static bool NamesItself(string name, string json)
    {
        static bool AllTexts(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().All(p => !p.Name.Contains('\0') && AllTexts(p.Value)),
            JsonValueKind.Array => e.EnumerateArray().All(AllTexts),
            JsonValueKind.String => !e.GetString()!.Contains('\0'),
            _ => true,
        };
        using var read = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 10_000 });
        try
        {
            return AllTexts(read.RootElement)
                && (read.RootElement.ValueKind != JsonValueKind.Object || !read.RootElement.TryGetProperty("workflow_id", out var said) || said.ValueKind == JsonValueKind.Null || said.ToString() == name);
        }
        // Half a character is no text.
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>All that a message was given to see.</summary>
    private static string Seen(BlockStore t) => string.Join('\n',
        new[] { string.Join(' ', t.RunIds) }
            .Concat(t.Runs.Select(r => $"{r.Key} {r.Value}").Order(StringComparer.Ordinal)).Concat(t.Notes.Select(n => $"{n.Key} {n.Value}").Order(StringComparer.Ordinal)).Concat(t.Ends.Select(e => $"{e}"))
            .Concat(t.Flows.Select(f => $"{f.Key} {f.Value.Json}").Order(StringComparer.Ordinal)).Concat(t.Marks.Select(m => $"{m.Key} {m.Value}").Order(StringComparer.Ordinal)).Concat(t.Withdrawn.Select(w => $"{w}").Order(StringComparer.Ordinal))
            .Append(string.Join(' ', t.Asked?.Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>())));

    /// <summary>
    /// The damaged stores of <see cref="BlockStoresTests"/>, laid into the database as far as it takes them. What a message sees there, what it
    /// is answered, what is stored after it and how many runs are open is the same as in memory.
    /// </summary>
    [Test]
    public async Task On_a_damaged_store_the_database_and_the_memory_say_the_same()
    {
        var pack = new BlockStoresTests.Pack(BlockContract.Lines("stores.jsonl"));
        var schemas = new ConcurrentBag<string>();
        var (wrong, refused) = (new ConcurrentBag<string>(), new ConcurrentBag<string>());
        var stores = pack.Stores().Select((s, n) => (Store: s, Number: n)).ToList();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(async part =>
            {
                var schema = NewSchema();
                schemas.Add(schema);
                var tables = await MadeAsync(schema);
                foreach (var (store, number) in stores.Where(s => s.Number % 4 == part))
                {
                    try
                    {
                        var code = await LayAsync(store.Contents, schema);
                        if (code is null != Fits(store.Contents)) wrong.Add($"{store.Name}: {code ?? "taken"}");
                        if (code is not null) { refused.Add(store.Name); continue; }
                        var memory = new MemoryBlockTables { Now = store.Contents };
                        var run = store.Contents.Runs.Select(r => r.Id).FirstOrDefault() ?? NewId();
                        foreach (var reads in new[] { BlockReads.All, BlockReads.Flows, BlockReads.FlowsAlone, BlockReads.List("p"), BlockReads.Run(run), new BlockReads([run], Shop: true), BlockReads.Erase("q") })
                            if (await tables.LookAsync(reads, t => Seen(t), default) != await memory.LookAsync(reads, t => Seen(t), default)) wrong.Add($"{store.Name}: sees something else with {reads}");
                        if (await tables.CountOpenAsync(default) != await memory.CountOpenAsync(default)) wrong.Add($"{store.Name}: counts other open runs");
                        var open = await tables.LookAsync(BlockReads.Open, BlockServer.NotOver, default);
                        if ((await RowsAsync("SELECT run_id::text FROM {open}", r => r.GetString(0), schema)).Except(open).Any()) wrong.Add($"{store.Name}: the view has a run that isn't counted");
                        // Another beginning each time, so that all of them come up many times.
                        foreach (Arr? op in store.Ways[number % store.Ways.Count])
                            if (await pack.AnswerAsync(tables, op!) is var here && await pack.AnswerAsync(memory, op!) is var there && here != there) wrong.Add($"{store.Name}: {BlockJson.Said(op)}\n  {here}\n  {there}");
                        if (Kept(await NowAsync(schema)) != Kept(memory.Now)) wrong.Add($"{store.Name}: stored something else");
                    }
                    catch (Exception ex) when (ex is not AssertionException) { wrong.Add($"{store.Name}: {ex.GetType().Name} {(ex as PostgresException)?.SqlState}"); }
                }
            }));
        }
        finally
        {
            foreach (var schema in schemas) await RunAsync($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
        }
        TestContext.Out.WriteLine($"{refused.Count} of {stores.Count} stores can't lie in the database:\n{string.Join('\n', refused.Order(StringComparer.Ordinal))}");
        wrong.Order(StringComparer.Ordinal).Take(20).Should().BeEmpty($"{wrong.Count} differ");
        (stores.Count - refused.Count).Should().BeGreaterThan(500);
    }

    [Test]
    public async Task Json_comes_back_as_it_was_written_and_what_no_program_can_read_is_damage_of_this_run_only()
    {
        var (run, healthy) = (await RunOfSampleAsync(), NewId());
        await _tables.RunAsync(healthy, 1);
        foreach (var json in new[]
        {
            "{ \"b\" : 1,\n \"a\":1, \"a\":2 }", "1e999", "\"\\ud800\"", "\"\\u0000\"", new string('9', 5000), "-" + new string('9', 5000), new string('[', 3001) + new string(']', 3001), "\"é😀\"",
        })
        {
            await DoAsync($"UPDATE {{runs}} SET state = @j::json WHERE run_id = '{run}'", ("j", json));
            (await _tables.LookAsync(BlockReads.Run(run), t => t.Run(run)!.State, default)).Should().Be(json);
            (await _tables.WhereAsync(run)).StatusCode.Should().Be(500);
            Good(await _tables.WhereAsync(healthy)).Number.Should().Be(2);
        }
    }

    [Test]
    public async Task A_run_with_many_reports_is_read_back_whole()
    {
        var flow = BlockJson.Read(BlockContract.Text("valid.jsonl").Split('\n').First(l => l.Contains("\"outer-limit\"")));
        var json = BlockJson.Said(BlockContract.Put(((Dictionary<string, object?>)flow!)["flow"], ["settings", "rounds", "default"], (System.Numerics.BigInteger)100));
        (await _tables.PublishAsync(json, "1.0.0", "outer-limit")).Should().BeNull();
        var run = NewId();
        Good(await _tables.StartAsync(run, flow: "outer-limit", inputs: []));
        BlockReport At(int n) => new(Computer, "outer-limit", "1.0.0", n % 2 == 1 ? "write" : "check", n, n % 2 == 1 ? "written" : "not_good", []);
        for (var n = 1; n <= 120; n++)
        {
            Good(await _tables.ReportAsync(run, At(n))).Number.Should().Be(n + 1);
            if (n is 1 or 10 or 11 or 120) Good(await (await Cell().ReadyAsync()).WhereAsync(run)).Should().BeEquivalentTo(new { Number = n + 1, Block = n % 2 == 1 ? "check" : "write" });
        }
        foreach (var n in new[] { 1, 10, 60, 120 }) Good(await _tables.ReportAsync(run, At(n))).Number.Should().Be(121, "it was taken already");
        (await _tables.ReportAsync(run, At(60) with { Result = "good" })).Error.Should().Be("already_answered");
    }

    // ── Two at once ─────────────────────────────────────────────────────────

    [Test]
    public async Task Many_cells_at_once_make_the_tables_once_and_a_later_start_changes_nothing()
    {
        var schema = NewSchema();
        try
        {
            var cells = Enumerable.Range(0, 8).Select(_ => Cell(schema)).ToList();
            await Task.WhenAll(cells.Select(c => c.EnsureAsync(default)));
            cells.Should().OnlyContain(c => c.State == BlockTablesState.Ready);
            var run = NewId();
            (await cells[0].PublishAsync(Sample)).Should().BeNull();
            await cells[1].RunAsync(run, 1);
            var made = await RowsAsync($"SELECT c.oid::text || ' ' || relname FROM pg_class c JOIN pg_namespace n ON n.oid = relnamespace WHERE nspname = '{schema}' ORDER BY 1", r => r.GetString(0));
            Good(await (await Cell(schema).ReadyAsync()).WhereAsync(run)).Number.Should().Be(2);
            (await RowsAsync($"SELECT c.oid::text || ' ' || relname FROM pg_class c JOIN pg_namespace n ON n.oid = relnamespace WHERE nspname = '{schema}' ORDER BY 1", r => r.GetString(0))).Should().Equal(made);
        }
        finally
        {
            await RunAsync($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
        }
    }

    [Test]
    public async Task Two_processes_that_start_at_once_make_the_tables_once()
    {
        var schema = NewSchema();
        try
        {
            var workers = Enumerable.Range(0, 2).Select(_ => BrainCellPostgresTests.StartWorkerProcess(_conn, "blocks", $"ensure|{schema}")).ToList();
            foreach (var worker in workers)
            {
                await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
                worker.ExitCode.Should().Be(0);
            }
            var cell = Cell(schema);
            await cell.LookOnlyAsync(default);
            cell.State.Should().Be(BlockTablesState.Ready);
        }
        finally
        {
            await RunAsync($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
        }
    }

    /// <summary>The moment at which a flow became startable is the database's and one for all cells: neither another cell nor a later look moves it.</summary>
    [Test]
    public async Task The_moment_a_flow_opens_is_written_once_for_all_cells()
    {
        static Task<bool> Open(PostgresBlockTables cell, long seq, bool open) => cell.WorkAsync(BlockReads.FlowsAlone, t => BlockServer.Open(t, seq, [(Flow, open)]) is var c ? (c is not null, c) : default, default);
        static Task<BlockOpening?> Seen(PostgresBlockTables cell) => cell.LookAsync(BlockReads.Flows, t => t.Openings.GetValueOrDefault(Flow), default);
        Task<List<string>> Rows() => RowsAsync("SELECT flow || ' ' || open || ' ' || since || ' ' || index_seq FROM {flow_openings}", r => r.GetString(0));

        (await Seen(_tables)).Should().BeNull();
        var cells = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => MadeAsync()));
        (await Task.WhenAll(cells.Select(c => Open(c, 3, true)))).Count(wrote => wrote).Should().Be(1);
        var first = (await Rows()).Should().ContainSingle().Subject;
        await DoAsync("UPDATE {flow_openings} SET since = since - interval '4 minutes'");
        foreach (var cell in cells.Append(await MadeAsync()))
        {
            (await Open(cell, 3, true)).Should().BeFalse();
            (await Open(cell, 2, false)).Should().BeFalse("an older index changes nothing");
            (await Seen(cell))!.For.Should().BeGreaterThan(TimeSpan.FromMinutes(4)).And.BeLessThan(BlockServer.Pause);
        }
        (await Open(cells[0], 4, true)).Should().BeTrue();
        ((await Seen(cells[1]))!.For, (await Seen(cells[1]))!.Seq).Should().Match<(TimeSpan For, long Seq)>(o => o.For > TimeSpan.FromMinutes(4) && o.Seq == 4);
        (await Open(cells[0], 5, false)).Should().BeTrue();
        (await Open(cells[1], 6, true)).Should().BeTrue();
        (await Seen(cells[2]))!.For.Should().BeLessThan(TimeSpan.FromMinutes(1));
        first.Should().StartWith($"{Flow} true ");

        await NoAsync("23514", "UPDATE {flow_openings} SET since = 'infinity'");
        await NoAsync("23502", "UPDATE {flow_openings} SET since = NULL");
        await NoAsync("23000", "UPDATE {flow_openings} SET flow = 'another'");
    }

    /// <summary>The view only sees that there is an end. The count and the list judge the run.</summary>
    [Test]
    public async Task The_view_leaves_out_a_damaged_run_that_says_it_has_ended_and_the_count_has_it()
    {
        var run = await RunOfSampleAsync(3);
        async Task<(int View, long Count, int Listed)> Now(PostgresBlockTables cell)
            => ((await RowsAsync("SELECT 1 FROM {open}", r => r.GetInt32(0))).Count, await cell.CountOpenAsync(default), (await cell.LookAsync(BlockReads.List(Me.Person), t => BlockServer.Active(t, Me.Person, Computer), default))!.Value.Runs.Count);
        var other = await Cell().ReadyAsync();
        foreach (var cell in new[] { _tables, other }) (await Now(cell)).Should().Be((0, 0, 0));
        foreach (var (there, back) in new[]
        {
            ("UPDATE {runs} SET number = 7", "UPDATE {runs} SET number = 3"), ("UPDATE {runs} SET ended = 'stopped'", "UPDATE {runs} SET ended = 'completed'"), ("UPDATE {runs} SET state = '{}'", $"UPDATE {{runs}} SET state = '{(await NowAsync()).Runs[0].Run.State}'"),
            ("UPDATE {run_notes} SET hash = repeat('0', 64)", $"UPDATE {{run_notes}} SET hash = '{(await NowAsync()).Notes[run].Hash}'"),
        })
        {
            await DoAsync(there);
            foreach (var cell in new[] { _tables, other }) (await Now(cell)).Should().Be((0, 1, 1), there);
            await DoAsync(back);
            foreach (var cell in new[] { _tables, other }) (await Now(cell)).Should().Be((0, 0, 0), back);
        }
        await DoAsync("UPDATE {runs} SET ended = NULL");
        (await Now(_tables)).Should().Be((1, 1, 1));
    }

    /// <summary>Also prints how long it takes, for whoever looks at the run on GitHub: the database hashes every record each time.</summary>
    [Test]
    public async Task Many_ended_runs_are_looked_into_once([Values(1000, 10000)] int ended, [Values(1, 500)] int people)
    {
        var (contents, open, next) = await BlockManyRunsTests.ManyAsync(ended, people, 60);
        (await LayAsync(contents, _schema)).Should().BeNull();
        await RunAsync($"ANALYZE \"{_schema}\".{PostgresBlockTables.Tables[0]}");
        async Task<T> Timed<T>(string what, Func<Task<T>> ask)
        {
            var watch = Stopwatch.StartNew();
            var got = await ask();
            TestContext.Out.WriteLine($"{ended} ended of {people} | {what} | {watch.Elapsed.TotalMilliseconds:F1} ms");
            return got;
        }
        foreach (var time in new[] { "first", "again", "third" })
            (await Timed($"active, {time}", () => _tables.LookAsync(BlockReads.List(Me.Person), t => BlockServer.Active(t, Me.Person, Computer), default)))!.Value.Runs.Should().ContainSingle(r => r.RunId == open);
        var cell = await Cell().ReadyAsync();
        foreach (var time in new[] { "first", "again", "third" }) (await Timed($"health, {time}", () => cell.CountOpenAsync(default))).Should().Be(1);
        Good(await Timed("report", () => _tables.ReportAsync(open, next))).Number.Should().Be(3);
        Good(await Timed("start", () => _tables.StartAsync(NewId()))).Number.Should().Be(1);
        (await Timed("health, one more run", () => cell.CountOpenAsync(default))).Should().Be(2);
    }

    /// <summary>A start is written and not yet committed when a cell hears that the flow is switched off. That is only written once the start is surely there, so "there is none" is never said of a start that is under way.</summary>
    [Test]
    public async Task A_flow_is_not_switched_off_while_a_start_is_being_saved()
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        static Task<bool> Opens(PostgresBlockTables cell, long seq, bool open) => cell.WorkAsync(BlockReads.FlowsAlone, t => BlockServer.Open(t, seq, [(Flow, open)]) is var c ? (c is not null, c) : default, default);
        (await Opens(_tables, 1, true)).Should().BeTrue();
        await DoAsync("UPDATE {flow_openings} SET since = since - interval '10 minutes'");
        var hash = (await NowAsync()).Marks.Single().Value.Hash;
        async Task<BrainCellResult<BlockRunResponse>> Begins(PostgresBlockTables cell, string run)
        {
            var m = new BlockStartRequest { Caller = BrainCellCatalogFlowTests.Caller(CellPool.Desktop), RunId = run, Computer = Computer, MayBegin = true, Flow = Flow, Inputs = Object("""{"mode":"file_and_link"}""") };
            return (await cell.WorkAsync(BlockReads.Start(m, Me.Person), t => BlockServer.Start(t, Me, m, new(First, hash, null), 1) is var r ? (r, r.Change) : default, default)).Answer;
        }

        var other = await Cell().ReadyAsync();
        var (run, waits, go) = (NewId(), new TaskCompletionSource(), new TaskCompletionSource());
        _tables.BeforeCommit = async () => { waits.TrySetResult(); await go.Task; };
        var start = Task.Run(() => Begins(_tables, run));
        await waits.Task;
        var off = Task.Run(() => Opens(other, 2, false));
        await Task.WhenAny(off, Task.Delay(1000));
        off.IsCompleted.Should().BeFalse();
        (await other.LookAsync(BlockReads.Flows, t => t.Openings[Flow].Open, default)).Should().BeTrue("so another cell still says that nothing is clear");
        go.SetResult();
        Good(await start).Number.Should().Be(1);
        (await off).Should().BeTrue();
        _tables.BeforeCommit = null;

        // The other way round: it was switched off after this start had looked. It decides again and begins none.
        (await Opens(other, 3, true)).Should().BeTrue();
        await DoAsync("UPDATE {flow_openings} SET since = since - interval '10 minutes'");
        var (late, looked) = (NewId(), 0);
        var message = new BlockStartRequest { Caller = BrainCellCatalogFlowTests.Caller(CellPool.Desktop), RunId = late, Computer = Computer, MayBegin = true, Flow = Flow, Inputs = Object("""{"mode":"file_and_link"}""") };
        var answer = await _tables.WorkAsync(BlockReads.Start(message, Me.Person), t =>
        {
            if (looked++ == 0) Task.Run(() => Opens(other, 4, false)).GetAwaiter().GetResult();
            return BlockServer.Start(t, Me, message, new(First, hash, null), 1) is var r ? (r, r.Change) : default;
        }, default);
        (answer.Answer.StatusCode, answer.Why, looked).Should().Be((503, "flow_differs", 2));
        (await NowAsync()).Runs.Should().NotContain(r => r.Id == late);
    }

    /// <summary>A start gives up while the database is still at its commit. Whether it was saved or not, the same start afterwards leads to one whole run.</summary>
    [Test]
    public async Task A_start_that_gives_up_during_the_commit_is_there_whole_or_not_at_all()
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        await DoAsync($$"""
            CREATE FUNCTION "{{_schema}}".slow() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN PERFORM pg_sleep(0.3); RETURN NULL; END $f$;
            CREATE CONSTRAINT TRIGGER slow AFTER INSERT ON {runs} DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION "{{_schema}}".slow();
            """);
        foreach (var after in new[] { 1, 50, 150, 250, 290, 300, 310, 350, 2000 })
        {
            var run = NewId();
            var m = new BlockStartRequest { Caller = BrainCellCatalogFlowTests.Caller(CellPool.Desktop), RunId = run, Computer = Computer, MayBegin = true, Flow = Flow, Inputs = Object("""{"mode":"file_and_link"}""") };
            using var soon = new CancellationTokenSource(after);
            var answered = true;
            try { await _tables.WorkAsync(BlockReads.Start(m, Me.Person), t => BlockServer.Start(t, Me, m, null, 1) is var r ? (r, r.Change) : default, soon.Token); }
            catch (Exception) { answered = false; }
            var now = await NowAsync();
            var there = now.Runs.Count(r => r.Id == run);
            there.Should().Be(now.Notes.ContainsKey(run) ? 1 : 0);
            if (answered) there.Should().Be(1);
            Good(await _tables.StartAsync(run)).Number.Should().Be(1);
            (await NowAsync()).Runs.Count(r => r.Id == run).Should().Be(1);
        }
    }

    [Test]
    public async Task Of_the_publications_of_two_cells_at_once_only_one_gets_the_last_place()
    {
        var cells = new[] { _tables, await Cell().ReadyAsync() };
        (await LayAsync(BlockSends.Many(4_095), _schema)).Should().BeNull();
        var said = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(() => cells[n % 2].PublishAsync(Sample, $"2.0.{n}"))));
        said.Count(no => no is null).Should().Be(1);
        said.Where(no => no is not null).Should().HaveCount(7).And.OnlyContain(no => no == "too_many_versions");
        (await RowsAsync("SELECT count(*) FROM {flows}", r => r.GetInt64(0))).Should().Equal(4_096);
        (await _tables.WithdrawAsync("1.0.4")).Should().BeNull();
    }

    [Test]
    public async Task Whatever_two_cells_do_at_once_counts_once()
    {
        var other = await Cell().ReadyAsync();
        var cells = new[] { _tables, other };
        async Task<T[]> AtOnce<T>(int many, Func<PostgresBlockTables, int, Task<T>> what) => await Task.WhenAll(Enumerable.Range(0, many).Select(n => Task.Run(() => what(cells[n % 2], n))));

        (await AtOnce(8, (c, _) => c.PublishAsync(Sample))).Should().OnlyContain(no => no == null, "it is the same version with the same content");
        var titles = await AtOnce(8, (c, n) => c.PublishAsync(Sample.Replace("\"Sample\"", $"\"Sample {n}\""), "2.1.0"));
        titles.Count(no => no is null).Should().Be(1);
        for (var round = 0; round < 10; round++)
        {
            var version = $"3.0.{round}";
            (await _tables.PublishAsync(Sample, version)).Should().BeNull();
            await AtOnce(4, (c, n) => n < 2 ? c.WithdrawAsync(version) : c.PublishAsync(Sample, $"3.1.{round}"));
            (await _tables.LookAsync(BlockReads.Flows, t => BlockServer.Damaged(t).Versions, default)).Should().BeEmpty();

            // One id: one person gets the run, and it begins once.
            var run = NewId();
            var starts = await AtOnce(8, (c, n) => c.StartAsync(run, n % 4 < 2 ? Me : Other));
            starts.Count(a => a.StatusCode == 200).Should().Be(4);
            starts.Where(a => a.StatusCode != 200).Should().OnlyContain(a => a.Error == "unknown_run");
            var mine = starts[0].StatusCode == 200 ? Me : Other;
            var on = starts.First(a => a.Value is not null).Value!.Version!;

            // One report many times moves it once; of two different ones, one counts.
            (await AtOnce(8, (c, _) => c.ReportAsync(run, Report(1, on), mine))).Should().OnlyContain(a => a.StatusCode == 200 && a.Value!.Number == 2);
            var two = await AtOnce(8, (c, n) => c.ReportAsync(run, n % 4 < 2 ? Report(2, on) : Report(2, on) with { Result = "stopped", State = [] }, mine));
            two.Count(a => a.StatusCode == 200).Should().Be(4);
            two.Where(a => a.StatusCode != 200).Should().OnlyContain(a => a.Error == "already_answered");

            // The end against a report: whatever came first, the run is over for good.
            var ended = NewId();
            await _tables.RunAsync(ended, 0);
            await AtOnce(2, (c, n) => n == 0 ? c.EndAsync(ended) : c.ReportAsync(ended, Report(1, on)));
            Good(await other.WhereAsync(ended)).Ended.Should().Be(BlockFlow.Cancelled);
        }
        (await _tables.LookAsync(BlockReads.All, t => BlockServer.Damaged(t).Runs, default)).Should().BeEmpty();
    }

    [Test]
    public async Task A_run_whose_account_is_deleted_meanwhile_is_never_made_again()
    {
        for (var round = 0; round < 10; round++)
        {
            var run = await RunOfSampleAsync(1);
            var cell = await Cell().ReadyAsync();
            var report = Task.Run(() => cell.ReportAsync(run, Report(2)));
            var left = await _tables.EraseAsync(Me.Person);
            var answer = await report;
            left.Should().BeEmpty();
            (answer.StatusCode == 200 || answer.Error == "unknown_run").Should().BeTrue();
            var now = await NowAsync();
            (now.Runs.Count, now.Notes.Count, now.Ends.Count).Should().Be((0, 0, 0));
            await DoAsync("DELETE FROM {erased}");
        }
    }

    // ── A person whose account is deleted ───────────────────────────────────

    /// <summary>A start is written and not yet committed when the account is deleted. The deletion waits for it and takes its run too.</summary>
    [Test]
    public async Task Deleting_an_account_waits_for_a_start_that_is_being_saved_and_takes_its_run_too()
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        var other = await Cell().ReadyAsync();
        var (run, waits, go) = (NewId(), new TaskCompletionSource(), new TaskCompletionSource());
        _tables.BeforeCommit = async () => { waits.TrySetResult(); await go.Task; };
        var start = Task.Run(() => _tables.StartAsync(run));
        await waits.Task;
        var erase = Task.Run(() => other.EraseAsync(Me.Person));
        await Task.WhenAny(erase, Task.Delay(1000));
        var early = erase.IsCompleted;
        go.SetResult();
        Good(await start).Number.Should().Be(1);
        (await erase).Should().BeEmpty();
        early.Should().BeFalse("a start was under way");
        await NothingOfAnybodyAsync();
    }

    /// <summary>The other way round: while the deletion is being saved, a start of that person in another cell begins nothing. Everybody else starts as always.</summary>
    [TestCase(true), TestCase(false)]
    public async Task While_the_deletion_of_an_account_is_being_saved_only_that_person_starts_nothing(bool hasRuns)
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        if (hasRuns) await _tables.RunAsync(NewId(), 1);
        var other = await Cell().ReadyAsync();
        var (waits, go, theirs) = (new TaskCompletionSource(), new TaskCompletionSource(), NewId());
        _tables.BeforeCommit = async () => { waits.TrySetResult(); await go.Task; };
        var erase = Task.Run(() => _tables.EraseAsync(Me.Person));
        await Task.WhenAny(waits.Task, erase);
        var mine = await other.WhyAsync(NewId());
        Good(await other.StartAsync(theirs, Other)).Number.Should().Be(1);
        go.SetResult();
        (await erase).Should().BeEmpty();
        mine.Should().Be((503, nameof(PersonBusyException)));
        (await NowAsync()).Runs.Select(r => r.Id).Should().Equal(theirs);
    }

    /// <summary>A start was signed in before the account was deleted and arrives after it, at the same cell or another one. Nothing of the person is there afterwards.</summary>
    [TestCase(true), TestCase(false)]
    public async Task After_a_deletion_the_same_person_starts_nothing_for_an_hour(bool hadRuns)
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        if (hadRuns) await _tables.RunAsync(NewId(), 1);
        var other = await Cell().ReadyAsync();
        (await _tables.EraseAsync(Me.Person)).Should().BeEmpty();
        foreach (var cell in new[] { _tables, other, await Cell().ReadyAsync() })
        {
            (await cell.WhyAsync(NewId())).Should().Be((503, "account_deleted"));
            await NothingOfAnybodyAsync();
        }

        // What is kept of it is a hash and the moment, and not longer than it is needed.
        async Task<List<string>> Rows() => await RowsAsync("SELECT array_to_string(ARRAY(SELECT json_object_keys(row_to_json(e))), ' ') || ' ' || person_hash FROM {erased} e", r => r.GetString(0));
        (await Rows()).Should().Equal($"person_hash erased_at {BlockStored.Sha256Of(Me.Person)}");
        await DoAsync("UPDATE {erased} SET erased_at = erased_at - interval '59 minutes'");
        (await other.WhyAsync(NewId())).Should().Be((503, "account_deleted"));
        (await other.EraseAsync(Me.Person)).Should().BeEmpty();
        await DoAsync("UPDATE {erased} SET erased_at = erased_at - interval '59 minutes'");
        (await other.WhyAsync(NewId())).Should().Be((503, "account_deleted"), "it was deleted once more, and the time counts from there");
        await DoAsync("UPDATE {erased} SET erased_at = erased_at - interval '2 minutes'");
        Good(await other.StartAsync(NewId(), Other)).Number.Should().Be(1);
        (await Rows()).Should().BeEmpty("whoever starts takes away what is no longer needed");
        Good(await other.StartAsync(NewId())).Number.Should().Be(1);
    }

    /// <summary>A start has written, and its connection ends before the commit. So its person is free, the account is deleted, and nothing of the start is there afterwards.</summary>
    [Test]
    public async Task A_start_whose_connection_ends_stores_nothing_for_a_person_who_is_deleted_then()
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        var other = await Cell().ReadyAsync();
        IReadOnlyList<string>? left = null;
        _tables.BeforeCommit = async () =>
        {
            await EndHolderAsync(_conn, PostgresBlockTables.PersonLock(_schema, Me.Person));
            left = await other.EraseAsync(Me.Person);
        };
        await FluentActions.Awaiting(() => _tables.StartAsync(NewId())).Should().ThrowAsync<Exception>();
        _tables.BeforeCommit = null;
        left.Should().BeEmpty();
        await NothingOfAnybodyAsync();
        (await _tables.WhyAsync(NewId())).Should().Be((503, "account_deleted"));
    }

    /// <summary>Starts and deletions of the same person in four cells at once, many times over: when the last deletion is through, nothing is there.</summary>
    [Test]
    public async Task Starts_and_deletions_at_once_end_with_nothing_stored()
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        var cells = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Cell().ReadyAsync()));
        for (var round = 0; round < 10; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, 12).Select(n => Task.Run(async () =>
            {
                if (n % 6 == 5) (await cells[n % 4].EraseAsync(Me.Person)).Should().BeEmpty();
                else (await cells[n % 4].WhyAsync(NewId())).Should().Match<(int Status, string? Why)>(a => a.Status == 200 || a.Status == 503 && (a.Why == "account_deleted" || a.Why == nameof(PersonBusyException)));
            })));
            await NothingOfAnybodyAsync();
            await DoAsync("DELETE FROM {erased}");
        }
    }

    private async Task NothingOfAnybodyAsync()
    {
        var now = await NowAsync();
        (now.Runs.Count, now.Notes.Count, now.Ends.Count).Should().Be((0, 0, 0));
    }

    // ── Whether there are tables ────────────────────────────────────────────

    /// <summary>The connection that was kept for the next question has ended on the server's side. The question is asked once more on a new one.</summary>
    [Test]
    public async Task Whether_there_are_tables_is_asked_once_more_when_the_kept_connection_has_ended()
    {
        var name = $"kept-{Guid.NewGuid():N}"[..20];
        var conn = new NpgsqlConnectionStringBuilder(_conn) { ApplicationName = name, MaxPoolSize = 1 }.ConnectionString;
        foreach (var (schema, there) in new[] { (NewSchema(), false), (_schema, true) })
        {
            var cell = Cell(schema, conn);
            (await cell.AskAsync(BlockReads.Run(NewId()), _ => true, default)).Should().Be((there, there));
            (await RowsAsync($"SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE application_name = '{name}'", r => r.GetInt64(0))).Should().Equal(1);
            for (var n = 0; (await RowsAsync($"SELECT 1 FROM pg_stat_activity WHERE application_name = '{name}'", r => r.GetInt32(0))).Count > 0; n++) { n.Should().BeLessThan(500); await Task.Delay(20); }
            (await cell.AskAsync(BlockReads.Run(NewId()), _ => true, default)).Should().Be((there, there));
        }
    }

    // ── Under locks ─────────────────────────────────────────────────────────

    /// <summary>Each start holds its locks while the other form's store is asked over another connection. There are four for the one and four for the other, and all of forty starts end.</summary>
    [Test]
    public async Task More_starts_under_locks_than_there_are_connections_all_end()
    {
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        var few = new NpgsqlConnectionStringBuilder(_conn) { MaxPoolSize = 4, Timeout = 5, ApplicationName = $"few-{Guid.NewGuid():N}"[..20] }.ConnectionString;
        var cell = await new PostgresBlockTables(few, NullLogger.Instance, _schema, lockConnectionString: PostgresAdvisoryDistributedLockProvider.BuildLockConnectionString(few, 4)).ReadyAsync();
        var same = NewId();
        var got = await Task.WhenAll(Enumerable.Range(0, 40).Select(n => Task.Run(async () =>
        {
            var m = StartOf(n % 4 == 0 ? same : NewId());
            return await cell.WorkAsync<BrainCellResult<BlockRunResponse>>(BlockReads.Start(m, Me.Person), [$"{_schema}:run:{m.RunId}", $"{_schema}:start:{m.RunId}"], async ct =>
            {
                await using var c = new NpgsqlConnection(few);
                await c.OpenAsync(ct);
                await using var ask = new NpgsqlCommand("SELECT pg_sleep(0.02)", c);
                await ask.ExecuteNonQueryAsync(ct);
                return t => BlockServer.Start(t, Me, m, null, 1) is var r ? (r.Answer, r.Change) : default;
            }, default);
        })));
        got.Should().OnlyContain(a => a.StatusCode == 200);
        (await NowAsync()).Runs.Should().HaveCount(31);
        (await RowsAsync("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND pid IN (SELECT pid FROM pg_stat_activity WHERE application_name = '" + new NpgsqlConnectionStringBuilder(few).ApplicationName + "-locks')", r => r.GetInt64(0))).Should().Equal(0);
    }

    /// <summary>A name with a zero byte is no name of a flow. The database is never asked for it, so whose the id is still comes first.</summary>
    [TestCase(0), TestCase(0xD800)]
    public async Task A_flow_name_that_cannot_be_stored_gets_the_same_answers_as_one_that_is_not_there(int odd)
    {
        var flow = $"no{(char)odd}flow";
        var run = await RunOfSampleAsync(1);
        foreach (var (id, who) in new[] { (run, Me), (run, Other), (NewId(), Me) })
        {
            var (here, usual) = (await _tables.StartAsync(id, who, flow), await _tables.StartAsync(id, who, "no-such-flow"));
            here.Value.Should().BeNull();
            (here.StatusCode, here.Error).Should().Be((usual.StatusCode, usual.Error));
        }
    }

    // ── What belongs to one flow ────────────────────────────────────────────

    /// <summary>A moment that no cell can have written, in the row of one flow. That flow gets no new run where nobody can tell how long it has been open; every other flow starts, and the list is there.</summary>
    [TestCase("infinity", false), TestCase("-infinity", false), TestCase("294276-12-31 23:59:59+00", false), TestCase("4713-01-01 00:00:00+00 BC", true), TestCase("0001-01-01 00:00:00+00", true)]
    public async Task A_damaged_moment_in_the_row_of_one_flow_stops_no_other_flow(string moment, bool starts)
    {
        const string second = "other-flow";
        (await _tables.PublishAsync(Sample)).Should().BeNull();
        (await _tables.PublishAsync(BlockContract.Text("other-flow.json"), "1.0.0", second)).Should().BeNull();
        await _tables.WorkAsync(BlockReads.FlowsAlone, t => (true, BlockServer.Open(t, 1, [(Flow, true), (second, true)])), default);
        await DoAsync("UPDATE {flow_openings} SET since = since - interval '10 minutes'; ALTER TABLE {flow_openings} DROP CONSTRAINT tamma_brain_block_flow_openings_since_check");
        var marks = (await NowAsync()).Marks;
        await DoAsync($"UPDATE {{flow_openings}} SET since = '{moment}' WHERE flow = '{second}'");
        BlockPublished Said(string flow) => marks.Values.Single(m => m.Flow == flow) is var m ? new(m.Version, m.Hash, null) : null!;

        (await _tables.WhyAsync(NewId(), said: Said(Flow))).Should().Be((200, null));
        (await _tables.WhyAsync(NewId(), flow: second, inputs: [], said: Said(second))).Should().Be(starts ? (200, null) : (503, BlockServer.Opening));
        var (flows, _) = await _tables.LookAsync(BlockReads.Flows, t => BlockServer.Catalog(t, Said, [], 1), default);
        flows.ToDictionary(f => f.Flow, f => f.Available).Should().BeEquivalentTo(new Dictionary<string, bool> { [Flow] = true, [second] = starts });
    }

    /// <summary>Prints how long one start takes with as many versions as may be stored, of two flows and of many, for whoever compares two runs on GitHub.</summary>
    [TestCase(2), TestCase(512)]
    public async Task Prints_how_long_one_start_takes_with_as_many_versions_as_there_may_be(int flows)
    {
        (await LayAsync(BlockSends.Many(BlockServer.MostVersions, flows), _schema)).Should().BeNull();
        foreach (var table in PostgresBlockTables.Tables) await RunAsync($"ANALYZE \"{_schema}\".{table}");
        foreach (var time in new[] { "first in this cell", "second", "third", "fourth" })
        {
            var watch = Stopwatch.StartNew();
            Good(await _tables.StartAsync(NewId())).Number.Should().Be(1);
            TestContext.Out.WriteLine($"{BlockServer.MostVersions} versions of {flows} flows | start, {time} | {watch.Elapsed.TotalMilliseconds:F1} ms");
        }
    }

    // ── All of it or nothing ────────────────────────────────────────────────

    public enum Op { Publish, PutBack, Withdraw, Open, Start, Report, End, EndOfDamaged, Erase }

    /// <summary>What the operation needs, and the operation.</summary>
    private async Task<Func<PostgresBlockTables, Task>> ReadyFor(Op op)
    {
        var run = await RunOfSampleAsync();
        if (op is Op.PutBack or Op.EndOfDamaged)
        {
            var now = await NowAsync();
            (await LayAsync(op == Op.PutBack ? now with { Flows = now.Flows.Clear() } : now with { Runs = now.Runs.SetItem(0, (run, now.Runs[0].Run with { Number = 9 })) }, _schema)).Should().BeNull();
        }
        // It was deleted before, so what is written anew is the moment.
        if (op == Op.Erase) await DoAsync("INSERT INTO {erased} VALUES (@h, clock_timestamp() - interval '10 minutes')", ("h", BlockErased.HashOf(Me.Person)));
        return op switch
        {
            Op.Publish => async t => (await t.PublishAsync(Sample, "2.1.0")).Should().BeNull(),
            Op.PutBack => async t => (await t.PublishAsync(Sample)).Should().BeNull(),
            Op.Withdraw => async t => (await t.WithdrawAsync()).Should().BeNull(),
            Op.Open => async t => (await t.WorkAsync(BlockReads.FlowsAlone, s => BlockServer.Open(s, 1, [(Flow, true)]) is var c ? (c is not null, c) : default, default)).Should().BeTrue(),
            Op.Start when NewId() is var id => async t => Good(await t.StartAsync(id)).Number.Should().Be(1),
            Op.Report => async t => Good(await t.ReportAsync(run, Report(3))).Ended.Should().Be("completed"),
            Op.End or Op.EndOfDamaged => async t => Good(await t.EndAsync(run)).Ended.Should().Be(BlockFlow.Cancelled),
            Op.Erase => async t => (await t.EraseAsync(Me.Person)).Should().BeEmpty(),
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
    }

    /// <summary>The write fails at each table that it touches, before its end, and with a connection that is cut. Nothing of it is there, and the same message again does all of it.</summary>
    [Test]
    public async Task A_write_that_breaks_off_leaves_nothing_and_the_same_again_does_all_of_it([Values] Op op)
    {
        var act = await ReadyFor(op);
        async Task<string> AllAsync() => Kept(await NowAsync()) + await ErasedAsync();
        var before = await AllAsync();
        async Task BreaksAsync(PostgresBlockTables cell, string where)
        {
            await FluentActions.Awaiting(() => act(cell)).Should().ThrowAsync<Exception>(where);
            (await AllAsync()).Should().Be(before, where);
        }

        await DoAsync($"CREATE FUNCTION \"{_schema}\".breaks() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'broken' USING ERRCODE = 'P0001'; END $f$");
        var touched = 0;
        foreach (var table in PostgresBlockTables.Tables)
        {
            var name = "{" + table[PostgresBlockTables.Prefix.Length..] + "}";
            await DoAsync($"CREATE TRIGGER breaks AFTER INSERT OR UPDATE OR DELETE ON {name} FOR EACH ROW EXECUTE FUNCTION \"{_schema}\".breaks()");
            var hit = false;
            _tables.BeforeCommit = () => throw new InvalidOperationException("no table was touched");
            try { await act(_tables); }
            catch (PostgresException ex) when (ex.SqlState == "P0001") { hit = true; }
            catch (InvalidOperationException) { }
            _tables.BeforeCommit = null;
            (await AllAsync()).Should().Be(before, table);
            if (hit) touched++;
            await DoAsync($"DROP TRIGGER breaks ON {name}");
        }
        touched.Should().Be(op switch { Op.PutBack or Op.Open or Op.EndOfDamaged => 1, Op.Erase => 3, _ => 2 });

        _tables.BeforeCommit = () => throw new IOException("stopped");
        await BreaksAsync(_tables, "before the end");
        _tables.BeforeCommit = null;

        var named = $"cut-{Guid.NewGuid():N}";
        var cut = await Cell(conn: new NpgsqlConnectionStringBuilder(_conn) { ApplicationName = named }.ConnectionString).ReadyAsync();
        cut.BeforeCommit = async () =>
        {
            await RunAsync("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = @n AND state = 'idle in transaction'", null, ("n", named));
            while ((await RowsAsync($"SELECT 1 FROM pg_stat_activity WHERE application_name = '{named}' AND state = 'idle in transaction'", r => r.GetInt32(0))).Count > 0) await Task.Delay(20);
        };
        await BreaksAsync(cut, "the connection is cut");

        await act(_tables);
        (await AllAsync()).Should().NotBe(before);
    }

    [Test]
    public async Task Somebody_who_reads_meanwhile_sees_the_run_before_or_after_and_nothing_between([Values] Op op)
    {
        var act = await ReadyFor(op);
        async Task<string> AllAsync() => Kept(await NowAsync()) + await ErasedAsync();
        var (before, meanwhile) = (await AllAsync(), "");
        _tables.BeforeCommit = async () => meanwhile = await AllAsync();
        await act(_tables);
        meanwhile.Should().Be(before);
        (await AllAsync()).Should().NotBe(before);
    }

    /// <summary>A cell that is killed before its write is done has done nothing; one that is killed after it and before its answer has done all of it.</summary>
    [TestCase("before", 2), TestCase("after", 3)]
    public async Task A_cell_that_is_killed_leaves_the_run_before_or_after_the_report_and_the_same_report_counts_once(string when, int number)
    {
        var run = await RunOfSampleAsync(1);
        var marker = Path.Combine(Path.GetTempPath(), $"blocks-{Guid.NewGuid():N}");
        using var worker = BrainCellPostgresTests.StartWorkerProcess(_conn, "blocks", $"report|{_schema}|{run}|{when}|{marker}");
        try
        {
            await BrainCellPostgresTests.WaitForFileAsync(marker, worker, TimeSpan.FromSeconds(60));
            // The process that has the connection is the one that wrote its number; the one started here only holds it.
            Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(marker))).Kill();
            Good(await _tables.WhereAsync(run)).Number.Should().Be(number);
            Good(await _tables.ReportAsync(run, Report(2))).Number.Should().Be(3);
            Good(await _tables.ReportAsync(run, Report(2))).Number.Should().Be(3);
            Good(await _tables.ReportAsync(run, Report(3))).Ended.Should().Be("completed");
        }
        finally
        {
            if (!worker.HasExited) worker.Kill(entireProcessTree: true);
            File.Delete(marker);
        }
    }

    /// <summary>What <see cref="BrainCellKillWorker"/> does in a process of its own.</summary>
    internal static async Task WorkAsync(string conn, string[] asked)
    {
        var tables = await new PostgresBlockTables(conn, NullLogger.Instance, asked[1]).ReadyAsync();
        if (asked is ["ensure", _]) return;
        async Task HangAsync()
        {
            await File.WriteAllTextAsync(asked[4] + ".new", $"{Environment.ProcessId}");
            File.Move(asked[4] + ".new", asked[4]);
            await Task.Delay(Timeout.Infinite);
        }
        if (asked[3] == "before") tables.BeforeCommit = HangAsync;
        Good(await tables.ReportAsync(asked[2], Report(2)));
        await HangAsync();
    }

    // ── Without the tables, and whoever runs the server ─────────────────────

    [Test]
    public async Task A_role_that_may_not_make_tables_uses_those_that_are_there_and_says_whether_they_are()
    {
        var (role, word, empty) = ($"blocks_{Guid.NewGuid():N}"[..20], Guid.NewGuid().ToString("N"), NewSchema());
        var conn = new NpgsqlConnectionStringBuilder(_conn) { Username = role, Password = word, Pooling = false }.ConnectionString;
        await RunAsync($"CREATE ROLE {role} LOGIN PASSWORD '{word}'; CREATE SCHEMA \"{empty}\"; GRANT USAGE ON SCHEMA \"{empty}\", \"{_schema}\" TO {role}");
        try
        {
            async Task<PostgresBlockTables> StateAsync(BlockTablesState state, string schema)
            {
                var cell = Cell(schema, conn);
                await cell.EnsureAsync(default);
                cell.State.Should().Be(state);
                if (state != BlockTablesState.Ready) await FluentActions.Awaiting(() => cell.WhereAsync(NewId())).Should().ThrowAsync<InvalidOperationException>();
                return cell;
            }
            await StateAsync(BlockTablesState.Absent, empty);
            var without = await StateAsync(BlockTablesState.Unclear, _schema);
            await FluentActions.Awaiting(() => without.AskAsync(BlockReads.Run(NewId()), _ => true, default)).Should().ThrowAsync<BlockTablesUnreadableException>("they are there, and this role may not read them");
            await RunAsync($"GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA \"{_schema}\" TO {role}");
            var cell = await StateAsync(BlockTablesState.Ready, _schema);
            (await cell.PublishAsync(Sample)).Should().BeNull();
            var (run, ended) = (NewId(), NewId());
            await cell.RunAsync(run, 3);
            await cell.RunAsync(ended, 1);
            Good(await cell.EndAsync(ended)).Ended.Should().Be(BlockFlow.Cancelled);
            (await cell.EraseAsync(Me.Person)).Should().BeEmpty();
        }
        finally
        {
            await RunAsync($"DROP OWNED BY {role}; DROP SCHEMA \"{empty}\" CASCADE; DROP ROLE {role}");
        }
    }

    /// <summary>A cell in which the form is switched off makes no tables. It looks each time, and says whether its role could make them.</summary>
    [Test]
    public async Task A_cell_with_the_form_switched_off_only_looks()
    {
        var (role, word, empty) = ($"blocks_{Guid.NewGuid():N}"[..20], Guid.NewGuid().ToString("N"), NewSchema());
        var conn = new NpgsqlConnectionStringBuilder(_conn) { Username = role, Password = word, Pooling = false }.ConnectionString;
        await RunAsync($"CREATE ROLE {role} LOGIN PASSWORD '{word}'; CREATE SCHEMA \"{empty}\"; GRANT USAGE ON SCHEMA \"{empty}\" TO {role}");
        try
        {
            var cell = new PostgresBlockTables(conn, NullLogger.Instance, empty, makes: false);
            foreach (var may in new[] { false, true })
            {
                if (may) await RunAsync($"GRANT CREATE ON SCHEMA \"{empty}\" TO {role}");
                await cell.EnsureAsync(default);
                (await cell.LookOnlyAsync(default), cell.State).Should().Be((may, BlockTablesState.Absent));
            }
            (await RowsAsync($"SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = relnamespace WHERE nspname = '{empty}'", r => r.GetInt64(0))).Should().Equal(0);
            (await cell.AskAsync(BlockReads.Run(NewId()), _ => true, default)).Should().Be((false, false));
            // Another cell makes them.
            var other = Cell(empty, conn);
            await other.EnsureAsync(default);
            await cell.EnsureAsync(default);
            (other.State, cell.State).Should().Be((BlockTablesState.Ready, BlockTablesState.Ready));
            var nowhere = new PostgresBlockTables(new NpgsqlConnectionStringBuilder(_conn) { Port = 1, Timeout = 2 }.ConnectionString, NullLogger.Instance, empty, makes: false);
            (await nowhere.LookOnlyAsync(default), nowhere.State).Should().Be((null, BlockTablesState.Unclear));
            await FluentActions.Awaiting(() => nowhere.AskAsync(BlockReads.Run(NewId()), _ => true, default)).Should().ThrowAsync<NpgsqlException>("not even whether they are there can be asked");
        }
        finally
        {
            await RunAsync($"DROP SCHEMA \"{empty}\" CASCADE; DROP OWNED BY {role}; DROP ROLE {role}");
        }
    }

    [Test]
    public async Task With_a_part_of_the_tables_nothing_is_made_and_nothing_is_said()
    {
        foreach (var gone in PostgresBlockTables.Tables)
        {
            var schema = NewSchema();
            try
            {
                await MadeAsync(schema);
                await RunAsync($"DROP TABLE \"{schema}\".{gone} CASCADE");
                var cell = Cell(schema);
                await cell.EnsureAsync(default);
                cell.State.Should().Be(BlockTablesState.Unclear);
                (await RowsAsync($"SELECT to_regclass('\"{schema}\".{gone}') IS NULL", r => r.GetBoolean(0))).Should().Equal(true);
            }
            finally
            {
                await RunAsync($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
            }
        }
        // Without a database nobody knows anything.
        var nowhere = Cell(conn: new NpgsqlConnectionStringBuilder(_conn) { Port = 1, Timeout = 2 }.ConnectionString);
        await nowhere.EnsureAsync(default);
        nowhere.State.Should().Be(BlockTablesState.Unclear);
    }

    [Test]
    public async Task Whoever_runs_the_server_sees_and_puts_right_what_is_damaged()
    {
        var run = await RunOfSampleAsync();
        var whole = await NowAsync();
        async Task<(int, string)> Asked(params string[] asked)
        {
            var (said, cell) = (new StringWriter { NewLine = "\n" }, Cell());
            await cell.LookOnlyAsync(default);
            return (await BlockRepair.RunAsync(asked, cell, said, default), said.ToString().TrimEnd());
        }
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, BlockRunBridgeTests.Blocks().Json);
            (await Asked("check")).Should().Be((0, "open runs: 1; damaged runs: 0; damaged versions: 0"));
            (await LayAsync(whole with { Marks = whole.Marks.Clear() }, _schema)).Should().BeNull();
            (await Asked("check")).Should().Be((1, $"flow {Flow}@{First}\nopen runs: 1; damaged runs: 0; damaged versions: 1"));
            (await Asked("write-mark", Flow, First, file)).Should().Be((0, "written"));
            Kept(await NowAsync()).Should().Be(Kept(whole));

            // Withdrawn in one place is withdrawn, and then it stands in both.
            var (key, mark) = whole.Marks.Single();
            var off = whole with { Marks = whole.Marks.SetItem(key, mark with { Withdrawn = true }), Withdrawn = [key] };
            foreach (var half in new[] { off with { Withdrawn = [] }, off with { Marks = whole.Marks } })
            {
                (await LayAsync(half, _schema)).Should().BeNull();
                (await Asked("write-mark", Flow, First, file)).Should().Be((0, "written"));
                Kept(await NowAsync()).Should().Be(Kept(off));
            }

            (await LayAsync(whole with { Notes = whole.Notes.Clear() }, _schema)).Should().BeNull();
            Good(await _tables.EndAsync(run)).Ended.Should().Be(BlockFlow.Cancelled);
            (await Asked("check")).Should().Be((1, $"run {run}\nopen runs: 0; damaged runs: 1; damaged versions: 0"));
            (await Asked("write-note", run)).Should().Be((0, "written"));
            (await Asked("check")).Should().Be((0, "open runs: 0; damaged runs: 0; damaged versions: 0"));
            Good(await _tables.WhereAsync(run)).Ended.Should().Be(BlockFlow.Cancelled);
        }
        finally
        {
            File.Delete(file);
        }
    }
}

internal static class PostgresBlockTablesReady
{
    public static async Task<PostgresBlockTables> ReadyAsync(this PostgresBlockTables tables)
    {
        await tables.EnsureAsync(default);
        return tables.State == BlockTablesState.Ready ? tables : throw new InvalidOperationException($"the tables are {tables.State}");
    }
}
