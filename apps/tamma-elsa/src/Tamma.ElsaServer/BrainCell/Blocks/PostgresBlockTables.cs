using System.Data;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>
/// The tables in the pool's own database, beside the engine's. The database keeps what no program may break: the halves of a run and of a
/// version are written and removed together, a key never changes, and every field is there with a value of its kind. Nothing here is
/// removed by time. An engine that doesn't know these tables leaves them as they are.
/// </summary>
internal sealed partial class PostgresBlockTables : IBlockTables
{
    public const string DefaultSchema = "Elsa";
    public const string Prefix = "tamma_brain_block_";
    /// <summary>For a backup and for whoever counts: all the tables there are.</summary>
    public static readonly IReadOnlyList<string> Tables = [Prefix + "runs", Prefix + "run_notes", Prefix + "run_ends", Prefix + "flows", Prefix + "flow_marks", Prefix + "flow_withdrawn", Prefix + "flow_openings", Prefix + "erased"];
    /// <summary>
    /// For a look from outside: the runs whose record has no end. A damaged run that says it has ended isn't among them although its person
    /// still has it in the list, because that shows only when its reports are played. <see cref="BlockTablesLook.CountOpenAsync"/> has it.
    /// </summary>
    public const string OpenRuns = "tamma_brain_open_block_runs";
    private const int MostTries = 10;

    private readonly string _connectionString, _lockConnectionString;
    private readonly string _schema;
    private readonly string _runs, _notes, _ends, _flows, _marks, _withdrawn, _openings, _erased, _open;
    private readonly bool _makes;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly BlockSettled _settled = new();
    private volatile int _state;
    private volatile bool _seen;

    /// <param name="makes">Whether <see cref="EnsureAsync"/> may make the tables. A cell in which the form is switched off only looks.</param>
    /// <param name="lockConnectionString">
    /// For what holds locks while something else is asked: the connections of <see cref="PostgresAdvisoryDistributedLockProvider"/>. From the
    /// others, as many operations as there are connections could each hold one and wait for another.
    /// </param>
    public PostgresBlockTables(string connectionString, ILogger logger, string schema = DefaultSchema, bool makes = true, string? lockConnectionString = null)
    {
        if (!SafeName().IsMatch(schema)) throw new ArgumentException("no name of a schema", nameof(schema));
        _lockConnectionString = lockConnectionString ?? PostgresAdvisoryDistributedLockProvider.BuildLockConnectionString(connectionString);
        (_connectionString, _logger, _schema, _makes) = (connectionString, logger, schema, makes);
        string In(string name) => $"\"{schema}\".{name}";
        (_runs, _notes, _ends, _flows, _marks, _withdrawn, _openings, _erased, _open) = (In(Tables[0]), In(Tables[1]), In(Tables[2]), In(Tables[3]), In(Tables[4]), In(Tables[5]), In(Tables[6]), In(Tables[7]), In(OpenRuns));
    }

    public BlockTablesState State { get => (BlockTablesState)_state; private set => _state = (int)value; }

    // ── Making them ─────────────────────────────────────────────────────

    public async Task EnsureAsync(CancellationToken ct)
    {
        if (State == BlockTablesState.Ready) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State == BlockTablesState.Ready) return;
            State = _makes ? await LookOrMakeAsync(ct).ConfigureAwait(false) : (await LookAgainAsync(ct).ConfigureAwait(false)).State;
            if (State == BlockTablesState.Unclear && _seen) _logger.LogError("Brain cell: the tables for runs in blocks are there and can't be used now, or not all of them; no such run starts or goes on");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            State = (await LookAgainAsync(ct).ConfigureAwait(false)).State;
            _logger.LogError("Brain cell could not make the tables for runs in blocks: {Kind} {Code}; they are {State}", ex.GetType().Name, (ex as PostgresException)?.SqlState ?? "", State);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool?> LookOnlyAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            (State, var mayMake) = await LookAgainAsync(ct).ConfigureAwait(false);
            return mayMake;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<BlockTablesState> LookOrMakeAsync(CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        // First a look, so a role that may not make tables is fine with those that are there.
        if ((await StateInAsync(conn, ct).ConfigureAwait(false)).State is var there and not BlockTablesState.Absent) return there;
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RunAsync(conn, "SELECT pg_advisory_xact_lock(@k)", ct, ("k", PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey($"tamma:brain-cell:block-tables:{_schema}"))).ConfigureAwait(false);
        // Another cell may have made them while this one waited.
        if ((await StateInAsync(conn, ct).ConfigureAwait(false)).State is var meanwhile and not BlockTablesState.Absent) return meanwhile;
        await using (var schema = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = @s)", conn))
        {
            schema.Parameters.AddWithValue("s", _schema);
            if (await schema.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) await RunAsync(conn, $"CREATE SCHEMA \"{_schema}\"", ct).ConfigureAwait(false);
        }
        await RunAsync(conn, Definition, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        _seen = true;
        return BlockTablesState.Ready;
    }

    private async Task<(BlockTablesState State, bool? MayMake)> LookAgainAsync(CancellationToken ct)
    {
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            return await StateInAsync(conn, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return (BlockTablesState.Unclear, null);
        }
    }

    private async Task<(BlockTablesState State, bool? MayMake)> StateInAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        await using var look = new NpgsqlCommand("""
            SELECT count(t), count(*) FILTER (WHERE t IS NOT NULL AND has_table_privilege(t, 'SELECT')
                AND (n = @open OR has_table_privilege(t, 'INSERT') AND has_table_privilege(t, 'UPDATE') AND has_table_privilege(t, 'DELETE'))), count(*),
                COALESCE((SELECT has_schema_privilege(oid, 'CREATE') AND has_schema_privilege(oid, 'USAGE') FROM pg_namespace WHERE nspname = @schema), has_database_privilege(current_database(), 'CREATE'))
            FROM (SELECT n, to_regclass(format('%I.%I', @schema, n))::oid AS t FROM unnest(@names) AS n) AS x
            """, conn);
        look.Parameters.AddWithValue("schema", _schema);
        look.Parameters.AddWithValue("open", OpenRuns);
        look.Parameters.AddWithValue("names", Tables.Append(OpenRuns).ToArray());
        await using var row = await look.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await row.ReadAsync(ct).ConfigureAwait(false);
        var (there, usable, all) = (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2));
        if (there > 0) _seen = true;
        return (there == 0 ? BlockTablesState.Absent : usable == all ? BlockTablesState.Ready : BlockTablesState.Unclear, row.GetBoolean(3));
    }

    private const string IsVersion = "'^(0|[1-9][0-9]{0,8})([.](0|[1-9][0-9]{0,8})){2}$'";
    private const string IsHash = "'^[0-9a-f]{64}$'";

    /// <summary>
    /// What stands as JSON is kept as <c>json</c>, so the text stays as it was written. A run and its note, a definition and its mark, and the
    /// two places of a withdrawal need each other at the end of every transaction. No key follows another one's change, because none changes.
    /// A definition stands under the name of its own flow, so whoever asks for one flow finds all that names it by the key.
    /// </summary>
    private string Definition => $$"""
        CREATE TABLE {{_marks}} (
            name text NOT NULL, version text NOT NULL CHECK (version ~ {{IsVersion}}),
            flow text NOT NULL, flow_version text NOT NULL, hash text NOT NULL CHECK (hash ~ {{IsHash}}), withdrawn boolean NOT NULL,
            PRIMARY KEY (name, version), UNIQUE (name, version, hash), CHECK (name <> ''), CHECK (flow = name AND flow_version = version));
        CREATE TABLE {{_flows}} (
            name text NOT NULL, version text NOT NULL CHECK (version ~ {{IsVersion}}), definition json NOT NULL, PRIMARY KEY (name, version),
            CONSTRAINT tamma_brain_block_flow_names_itself CHECK (definition ->> 'workflow_id' = name),
            CONSTRAINT tamma_brain_block_flow_has_mark FOREIGN KEY (name, version) REFERENCES {{_marks}} (name, version) DEFERRABLE INITIALLY DEFERRED);
        ALTER TABLE {{_marks}} ADD CONSTRAINT tamma_brain_block_mark_has_flow FOREIGN KEY (name, version) REFERENCES {{_flows}} (name, version) DEFERRABLE INITIALLY DEFERRED;
        CREATE TABLE {{_withdrawn}} (
            name text NOT NULL, version text NOT NULL, PRIMARY KEY (name, version),
            CONSTRAINT tamma_brain_block_withdrawn_has_mark FOREIGN KEY (name, version) REFERENCES {{_marks}} (name, version) DEFERRABLE INITIALLY DEFERRED);
        CREATE TABLE {{_openings}} (
            flow text PRIMARY KEY CHECK (flow <> ''), open boolean NOT NULL, since timestamptz NOT NULL CHECK (isfinite(since)), index_seq bigint NOT NULL CHECK (index_seq >= 0));
        CREATE TABLE {{_erased}} (person_hash text PRIMARY KEY CHECK (person_hash ~ {{IsHash}}), erased_at timestamptz NOT NULL CHECK (isfinite(erased_at)));
        CREATE TABLE {{_runs}} (
            run_id uuid PRIMARY KEY, person text NOT NULL CHECK (person <> ''), computer uuid NOT NULL,
            flow text NOT NULL, version text NOT NULL, hash text NOT NULL CHECK (hash ~ {{IsHash}}),
            inputs json NOT NULL, number integer NOT NULL CHECK (number > 0), block text NOT NULL CHECK (block <> ''), ended text CHECK (ended <> ''),
            loops json NOT NULL, taken json NOT NULL, state json NOT NULL, begun_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT tamma_brain_block_run_has_mark FOREIGN KEY (flow, version, hash) REFERENCES {{_marks}} (name, version, hash));
        CREATE TABLE {{_notes}} (
            run_id uuid PRIMARY KEY, person text NOT NULL CHECK (person <> ''), hash text NOT NULL CHECK (hash ~ {{IsHash}}),
            CONSTRAINT tamma_brain_block_note_has_run FOREIGN KEY (run_id) REFERENCES {{_runs}} (run_id) DEFERRABLE INITIALLY DEFERRED);
        ALTER TABLE {{_runs}} ADD CONSTRAINT tamma_brain_block_run_has_note FOREIGN KEY (run_id) REFERENCES {{_notes}} (run_id) DEFERRABLE INITIALLY DEFERRED;
        CREATE TABLE {{_ends}} (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, run_key uuid NOT NULL, run uuid NOT NULL, person text NOT NULL CHECK (person <> ''), hash text NOT NULL CHECK (hash ~ {{IsHash}}),
            CONSTRAINT tamma_brain_block_end_names_its_run CHECK (run = run_key));
        CREATE INDEX tamma_brain_block_runs_person ON {{_runs}} (person);
        CREATE INDEX tamma_brain_block_runs_flow ON {{_runs}} (flow, version, hash);
        CREATE INDEX tamma_brain_block_runs_open ON {{_runs}} (run_id) WHERE ended IS NULL;
        CREATE INDEX tamma_brain_block_run_notes_person ON {{_notes}} (person);
        CREATE INDEX tamma_brain_block_run_ends_key ON {{_ends}} (run_key);
        CREATE INDEX tamma_brain_block_run_ends_run ON {{_ends}} (run);
        CREATE INDEX tamma_brain_block_run_ends_hash ON {{_ends}} (hash);
        CREATE VIEW {{_open}} AS
            SELECT x.run_id FROM (
                SELECT run_id FROM {{_runs}} WHERE ended IS NULL
                UNION ALL SELECT n.run_id FROM {{_notes}} n WHERE NOT EXISTS (SELECT 1 FROM {{_runs}} r WHERE r.run_id = n.run_id)) x
            WHERE NOT EXISTS (SELECT 1 FROM {{_ends}} e WHERE e.run_key = x.run_id AND e.run = x.run_id);

        CREATE FUNCTION "{{_schema}}".tamma_brain_block_key_stays() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
            RAISE EXCEPTION 'a key never changes' USING ERRCODE = 'integrity_constraint_violation';
        END $f$;
        CREATE TRIGGER tamma_brain_block_key_stays BEFORE UPDATE ON {{_runs}} FOR EACH ROW WHEN (OLD.run_id IS DISTINCT FROM NEW.run_id) EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_key_stays();
        CREATE TRIGGER tamma_brain_block_key_stays BEFORE UPDATE ON {{_notes}} FOR EACH ROW WHEN (OLD.run_id IS DISTINCT FROM NEW.run_id) EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_key_stays();
        CREATE TRIGGER tamma_brain_block_key_stays BEFORE UPDATE ON {{_ends}} FOR EACH ROW WHEN ((OLD.id, OLD.run_key, OLD.run) IS DISTINCT FROM (NEW.id, NEW.run_key, NEW.run)) EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_key_stays();
        CREATE TRIGGER tamma_brain_block_key_stays BEFORE UPDATE ON {{_flows}} FOR EACH ROW WHEN ((OLD.name, OLD.version) IS DISTINCT FROM (NEW.name, NEW.version)) EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_key_stays();
        CREATE TRIGGER tamma_brain_block_key_stays BEFORE UPDATE ON {{_marks}} FOR EACH ROW WHEN ((OLD.name, OLD.version) IS DISTINCT FROM (NEW.name, NEW.version)) EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_key_stays();
        CREATE TRIGGER tamma_brain_block_key_stays BEFORE UPDATE ON {{_withdrawn}} FOR EACH ROW WHEN ((OLD.name, OLD.version) IS DISTINCT FROM (NEW.name, NEW.version)) EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_key_stays();
        CREATE TRIGGER tamma_brain_block_key_stays BEFORE UPDATE ON {{_openings}} FOR EACH ROW WHEN (OLD.flow IS DISTINCT FROM NEW.flow) EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_key_stays();
        CREATE TRIGGER tamma_brain_block_key_stays BEFORE UPDATE ON {{_erased}} FOR EACH ROW WHEN (OLD.person_hash IS DISTINCT FROM NEW.person_hash) EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_key_stays();

        CREATE FUNCTION "{{_schema}}".tamma_brain_block_withdrawal_agrees() RETURNS trigger LANGUAGE plpgsql AS $f$
        DECLARE k record;
        BEGIN
            IF TG_OP = 'DELETE' THEN k := OLD; ELSE k := NEW; END IF;
            IF EXISTS (SELECT 1 FROM {{_marks}} m WHERE m.name = k.name AND m.version = k.version
                       AND m.withdrawn IS DISTINCT FROM EXISTS (SELECT 1 FROM {{_withdrawn}} w WHERE w.name = k.name AND w.version = k.version)) THEN
                RAISE EXCEPTION 'a withdrawal stands in both places' USING ERRCODE = 'integrity_constraint_violation';
            END IF;
            RETURN NULL;
        END $f$;
        CREATE CONSTRAINT TRIGGER tamma_brain_block_withdrawal_agrees AFTER INSERT OR UPDATE ON {{_marks}} DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_withdrawal_agrees();
        CREATE CONSTRAINT TRIGGER tamma_brain_block_withdrawal_agrees AFTER INSERT OR DELETE ON {{_withdrawn}} DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION "{{_schema}}".tamma_brain_block_withdrawal_agrees();
        """;

    // ── One operation ───────────────────────────────────────────────────

    /// <summary>Test seam: runs before the change is committed, with everything written.</summary>
    internal Func<Task>? BeforeCommit { get; set; }

    public Task<T> WorkAsync<T>(BlockReads what, Func<BlockStore, (T Answer, BlockChange? Change)> decide, CancellationToken ct) => WorkAsync(what, [], _ => Task.FromResult(decide), ct);

    /// <summary>So long <see cref="AskAsync"/> reads tables that are there. A gateway waits five seconds for a cell, so the answer that nobody can tell still gets there.</summary>
    internal static readonly TimeSpan AsksFor = TimeSpan.FromSeconds(2);

    public async Task<(bool There, T? Found)> AskAsync<T>(BlockReads what, Func<BlockStore, T> look, CancellationToken ct)
    {
        var (asked, there) = await BlockTablesLook.OnceMoreAsync(() => WithAnyTableAsync(ct), ct).ConfigureAwait(false);
        await using var conn = asked;
        if (!there) return (false, default);
        using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
        soon.CancelAfter(AsksFor);
        try { return (true, await InOneAsync<T>(conn, what, t => (look(t), null), soon.Token).ConfigureAwait(false)); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { throw new BlockTablesUnreadableException(ex); }
    }

    /// <summary>A new connection, and whether any of the tables is there. This waits for no lock on a table, and it takes as long as any other question to this database does.</summary>
    private async Task<(NpgsqlConnection Conn, bool There)> WithAnyTableAsync(CancellationToken ct)
    {
        var conn = new NpgsqlConnection(_connectionString);
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var look = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = ANY(@names))", conn);
            look.Parameters.Add(Parameter("schema", _schema));
            look.Parameters.Add(Parameter("names", Tables.ToArray()));
            return (conn, await look.ExecuteScalarAsync(ct).ConfigureAwait(false) is true);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<T> WorkAsync<T>(BlockReads what, IReadOnlyList<string> locks, Func<CancellationToken, Task<Func<BlockStore, (T Answer, BlockChange? Change)>>> held, CancellationToken ct)
    {
        if (State != BlockTablesState.Ready) throw new InvalidOperationException("the tables can't be used");
        for (var tries = 1; ; tries++)
        {
            try
            {
                return await OnceAsync(what, locks, held, ct).ConfigureAwait(false);
            }
            // Somebody else changed what was read: read it again and decide again.
            catch (PostgresException ex) when (tries < MostTries && ex.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.UniqueViolation)
            {
                await Task.Delay(Random.Shared.Next(5, 20 * tries), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The lock for a person, by the name <see cref="PostgresAdvisoryDistributedLockProvider"/> would take it by.</summary>
    internal static string PersonLock(string schema, string person) => $"tamma:brain-cell:block-person:{schema}:{person}";

    // Every lock is held by the session that writes. If it ends, so does what it was writing, and nobody who takes the lock then can miss it.
    private async Task<T> OnceAsync<T>(BlockReads what, IReadOnlyList<string> locks, Func<CancellationToken, Task<Func<BlockStore, (T Answer, BlockChange? Change)>>> held, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(locks.Count > 0 ? _lockConnectionString : _connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        if (locks.Count == 0 && what.Holds is null) return await InOneAsync(conn, what, await held(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        // Before the transaction, because its first question of any kind fixes the moment it sees, also one for a lock.
        try
        {
            foreach (var name in locks)
            {
                await using var take = new NpgsqlCommand("SELECT pg_try_advisory_lock(@k)", conn) { Parameters = { Parameter("k", PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(name)) } };
                while (await take.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) await Task.Delay(50, ct).ConfigureAwait(false);
            }
            var decide = await held(ct).ConfigureAwait(false);
            if (what.Holds is not { } person) return await InOneAsync(conn, what, decide, ct).ConfigureAwait(false);
            var key = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(PersonLock(_schema, person));
            if (!what.Erases)
            {
                // Also not free while a deletion waits, so starts can't hold one up for ever.
                await using var hold = new NpgsqlCommand("SELECT pg_try_advisory_lock_shared(@k)", conn) { Parameters = { Parameter("k", key) } };
                if (await hold.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) throw new PersonBusyException();
            }
            else
            {
                await RunAsync(conn, "SELECT set_config('lock_timeout', @t, false)", ct, ("t", $"{(int)EraseWaits.TotalMilliseconds}")).ConfigureAwait(false);
                await RunAsync(conn, "SELECT pg_advisory_lock(@k)", ct, ("k", key)).ConfigureAwait(false);
                await RunAsync(conn, "RESET lock_timeout", ct).ConfigureAwait(false);
            }
            var answer = await InOneAsync(conn, what, decide, ct).ConfigureAwait(false);
            await TidyAsync(conn).ConfigureAwait(false);
            return answer;
        }
        finally
        {
            await LetGoAsync(conn, what.Erases).ConfigureAwait(false);
        }
    }

    /// <summary>How long a deletion waits for the starts of this person that are under way. Whoever asks for it asks again after a while.</summary>
    internal TimeSpan EraseWaits { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The session holds nothing else. If that can't be done, no connection is used again: a session that goes on would keep the person.</summary>
    private static async Task LetGoAsync(NpgsqlConnection conn, bool erases)
    {
        try
        {
            if (conn.State == ConnectionState.Open) await RunAsync(conn, erases ? "RESET lock_timeout; SELECT pg_advisory_unlock_all()" : "SELECT pg_advisory_unlock_all()", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            NpgsqlConnection.ClearPool(conn);
        }
    }

    /// <summary>
    /// Takes away the deleted accounts that are no longer needed. After the operation and by itself, passing over those that somebody else is
    /// at, so no start waits for another one or fails because of it. What stays is taken by the next one.
    /// </summary>
    private async Task TidyAsync(NpgsqlConnection conn)
    {
        try
        {
            await RunAsync(conn, $"DELETE FROM {_erased} WHERE person_hash IN (SELECT person_hash FROM {_erased} WHERE erased_at <= clock_timestamp() - @f FOR UPDATE SKIP LOCKED)",
                CancellationToken.None, ("f", BlockErased.For)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Brain cell could not take away old deleted accounts in blocks: {Kind}", ex.GetType().Name);
        }
    }

    private async Task<T> InOneAsync<T>(NpgsqlConnection conn, BlockReads what, Func<BlockStore, (T Answer, BlockChange? Change)> decide, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        // Before the first look, which fixes the moment this operation sees.
        if (what.Alone != BlockAlone.Nothing) await RunAsync(conn, $"LOCK TABLE {(what.Alone == BlockAlone.Flows ? _marks : _ends)} IN SHARE ROW EXCLUSIVE MODE", ct).ConfigureAwait(false);
        var store = await BlockLoad.ReadAsync(new Rows(this, conn), what, _settled, ct).ConfigureAwait(false);
        var (answer, change) = decide(store);
        if (change is not null) await WriteAsync(conn, store, change, ct).ConfigureAwait(false);
        if (change is not null && BeforeCommit is { } before) await before().ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return answer;
    }

    private async Task WriteAsync(NpgsqlConnection conn, BlockStore read, BlockChange change, CancellationToken ct)
    {
        await using var all = new NpgsqlBatch(conn);
        void Add(string sql, params (string Name, object? Value)[] values)
        {
            var command = new NpgsqlBatchCommand(sql);
            foreach (var (name, value) in values) command.Parameters.Add(Parameter(name, value));
            all.BatchCommands.Add(command);
        }
        if (change.Published is var (key, json, mark))
        {
            Add($"INSERT INTO {_flows} (name, version, definition) VALUES (@n, @v, @d::json)", ("n", key.Flow), ("v", key.Version), ("d", json));
            if (mark is not null)
                Add($"INSERT INTO {_marks} (name, version, flow, flow_version, hash, withdrawn) VALUES (@n, @v, @f, @fv, @h, @w)",
                    ("n", key.Flow), ("v", key.Version), ("f", mark.Flow), ("fv", mark.Version), ("h", mark.Hash), ("w", mark.Withdrawn));
        }
        if (change.Withdrawn is { } off)
        {
            Add($"UPDATE {_marks} SET withdrawn = true WHERE name = @n AND version = @v", ("n", off.Flow), ("v", off.Version));
            Add($"INSERT INTO {_withdrawn} (name, version) VALUES (@n, @v) ON CONFLICT DO NOTHING", ("n", off.Flow), ("v", off.Version));
        }
        if (change.Repaired is var (at, right))
        {
            Add($"""
                INSERT INTO {_marks} (name, version, flow, flow_version, hash, withdrawn) VALUES (@n, @v, @f, @fv, @h, @w)
                ON CONFLICT (name, version) DO UPDATE SET flow = EXCLUDED.flow, flow_version = EXCLUDED.flow_version, hash = EXCLUDED.hash, withdrawn = EXCLUDED.withdrawn
                """, ("n", at.Flow), ("v", at.Version), ("f", right.Flow), ("fv", right.Version), ("h", right.Hash), ("w", right.Withdrawn));
            if (right.Withdrawn) Add($"INSERT INTO {_withdrawn} (name, version) VALUES (@n, @v) ON CONFLICT DO NOTHING", ("n", at.Flow), ("v", at.Version));
        }
        // The moment is the database's own. It moves only when the flow begins or ceases to be startable.
        foreach (var (flow, open, seq, now) in change.Openings)
            Add(now ? $"""
                INSERT INTO {_openings} (flow, open, since, index_seq) VALUES (@f, @o, clock_timestamp(), @s)
                ON CONFLICT (flow) DO UPDATE SET open = EXCLUDED.open, since = EXCLUDED.since, index_seq = EXCLUDED.index_seq
                """ : $"UPDATE {_openings} SET index_seq = @s WHERE flow = @f AND open = @o", ("f", flow), ("o", open), ("s", seq));
        if (change.Saved is var (id, run, note))
        {
            // One that was read is only changed: if somebody removed it meanwhile it is never made again. What a run begins with is written once.
            if (read.Run(id) is null)
            {
                // A new run holds on to the word that its flow is startable: nobody can take it back before this write is surely done or not
                // done, and if it was taken back meanwhile, this start decides again. So whoever hears that there is none hears it of no run.
                Add($"SELECT 1 FROM {_openings} WHERE flow = @f FOR SHARE", ("f", run.Flow));
                Add($"""
                    INSERT INTO {_runs} (run_id, person, computer, flow, version, hash, inputs, number, block, ended, loops, taken, state)
                    VALUES (@id::uuid, @p, @c::uuid, @f, @v, @h, @i::json, @n, @b, @e, @l::json, @t::json, @s::json)
                    """, ("id", id), ("p", run.Person), ("c", run.Computer), ("f", run.Flow), ("v", run.Version), ("h", run.Hash), ("i", run.Inputs), ("n", run.Number), ("b", run.Block),
                    ("e", run.Ended), ("l", run.Loops), ("t", run.Taken), ("s", run.State));
            }
            else
                Add($"UPDATE {_runs} SET number = @n, block = @b, ended = @e, loops = @l::json, taken = @t::json, state = @s::json WHERE run_id = @id::uuid",
                    ("id", id), ("n", run.Number), ("b", run.Block), ("e", run.Ended), ("l", run.Loops), ("t", run.Taken), ("s", run.State));
            Add(read.Note(id) is null ? $"INSERT INTO {_notes} (run_id, person, hash) VALUES (@id::uuid, @p, @h)" : $"UPDATE {_notes} SET person = @p, hash = @h WHERE run_id = @id::uuid",
                ("id", id), ("p", note.Person), ("h", note.Hash));
        }
        if (change.End is { } end)
        {
            // Nothing of it is written over, so the lock is what shows that it is still as it was read.
            Add($"SELECT 1 FROM {_runs} WHERE run_id = @id::uuid FOR UPDATE", ("id", end.Key));
            Add($"SELECT 1 FROM {_notes} WHERE run_id = @id::uuid FOR UPDATE", ("id", end.Key));
            Add($"INSERT INTO {_ends} (run_key, run, person, hash) VALUES (@k::uuid, @r::uuid, @p, @h)", ("k", end.Key), ("r", end.Run), ("p", end.Person), ("h", end.Hash));
        }
        if (change.RemovedRuns.Count > 0)
        {
            Add($"DELETE FROM {_runs} WHERE run_id = ANY(@ids::uuid[])", ("ids", change.RemovedRuns.ToArray()));
            Add($"DELETE FROM {_notes} WHERE run_id = ANY(@ids::uuid[])", ("ids", change.RemovedRuns.ToArray()));
        }
        foreach (var gone in change.RemovedEnds)
            Add($"DELETE FROM {_ends} WHERE run_key = @k::uuid AND run = @r::uuid AND person = @p AND hash = @h", ("k", gone.Key), ("r", gone.Run), ("p", gone.Person), ("h", gone.Hash));
        if (change.Erased is { } person)
            Add($"INSERT INTO {_erased} (person_hash, erased_at) VALUES (@h, clock_timestamp()) ON CONFLICT (person_hash) DO UPDATE SET erased_at = EXCLUDED.erased_at", ("h", BlockErased.HashOf(person)));
        if (all.BatchCommands.Count > 0) await all.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task RunAsync(NpgsqlConnection conn, string sql, CancellationToken ct, params (string Name, object? Value)[] values)
    {
        await using var command = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in values) command.Parameters.Add(Parameter(name, value));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static NpgsqlParameter Parameter(string name, object? value) => value switch
    {
        null => new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = DBNull.Value },
        string text => new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = text },
        string[] texts => new NpgsqlParameter(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = texts },
        _ => new NpgsqlParameter(name, value),
    };

    /// <summary>The single questions, all in the transaction of the operation.</summary>
    private sealed class Rows(PostgresBlockTables t, NpgsqlConnection conn) : IBlockRows
    {
        private async Task<List<T>> ReadAsync<T>(string sql, Func<NpgsqlDataReader, T> row, CancellationToken ct, params (string Name, object? Value)[] values)
        {
            await using var command = new NpgsqlCommand(sql, conn);
            foreach (var (name, value) in values) command.Parameters.Add(Parameter(name, value));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var all = new List<T>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) all.Add(row(reader));
            return all;
        }

        public async Task<IReadOnlyCollection<string>> RunIdsAsync(string? person, CancellationToken ct)
        {
            var whose = person is null ? "" : " WHERE person = @p";
            return await ReadAsync($"SELECT run_id::text FROM {t._runs}{whose} UNION SELECT run_id::text FROM {t._notes}{whose}", r => r.GetString(0), ct, person is null ? [] : [("p", person)]).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<(string Id, BlockKey? Flow, string? Run, string? Note)>> PrintsAsync(string? person, CancellationToken ct)
        {
            var whose = person is null ? "" : " WHERE person = @p";
            // The text of a whole row tells every field apart, also one that is empty from one that isn't there.
            return await ReadAsync($"""
                SELECT i.run_id::text, r.flow, r.version, encode(sha256(convert_to(r::text, 'UTF8')), 'hex'), encode(sha256(convert_to(n::text, 'UTF8')), 'hex')
                FROM (SELECT run_id FROM {t._runs}{whose} UNION SELECT run_id FROM {t._notes}{whose}) i
                LEFT JOIN {t._runs} r ON r.run_id = i.run_id LEFT JOIN {t._notes} n ON n.run_id = i.run_id
                """, r => (r.GetString(0), r.IsDBNull(1) ? null : (BlockKey?)new BlockKey(r.GetString(1), r.GetString(2)), r.IsDBNull(1) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)),
                ct, person is null ? [] : [("p", person)]).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<(string Id, BlockRunRow Run)>> RunsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
            => ids.Count == 0 ? [] : await ReadAsync($"""
                SELECT run_id::text, person, computer::text, flow, version, hash, inputs::text, number, block, ended, loops::text, taken::text, state::text
                FROM {t._runs} WHERE run_id = ANY(@ids::uuid[]) ORDER BY begun_at, run_id
                """, r => (r.GetString(0), new BlockRunRow(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetInt32(7), r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetString(9), r.GetString(10), r.GetString(11), r.GetString(12))), ct, ("ids", ids.ToArray())).ConfigureAwait(false);

        public async Task<IReadOnlyList<(string Id, BlockNoteRow Note)>> NotesAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
            => ids.Count == 0 ? [] : await ReadAsync($"SELECT run_id::text, person, hash FROM {t._notes} WHERE run_id = ANY(@ids::uuid[])",
                r => (r.GetString(0), new BlockNoteRow(r.GetString(1), r.GetString(2))), ct, ("ids", ids.ToArray())).ConfigureAwait(false);

        public async Task<IReadOnlyList<BlockEndRow>> EndsAsync(CancellationToken ct)
            => await ReadAsync($"SELECT run_key::text, run::text, person, hash FROM {t._ends} ORDER BY id", r => new BlockEndRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)), ct).ConfigureAwait(false);

        public async Task<IReadOnlyCollection<string>> RunsAgainstMarksAsync(string? flow, CancellationToken ct)
            => await ReadAsync($"SELECT run_id::text FROM {t._runs} r WHERE {(flow is null ? "" : "r.flow = @f AND ")}NOT EXISTS (SELECT 1 FROM {t._marks} m WHERE m.name = r.flow AND m.version = r.version AND m.hash = r.hash)",
                r => r.GetString(0), ct, One(flow)).ConfigureAwait(false);

        public Task<IReadOnlyList<(BlockKey Key, string Digest)>> DefinitionsOfAsync(string? flow, CancellationToken ct) => DigestsAsync(flow is null ? "" : " WHERE name = @f", One(flow), ct);
        public async Task<IReadOnlyList<(BlockKey Key, string Digest)>> DefinitionsAsync(IReadOnlyCollection<BlockKey> keys, CancellationToken ct)
            => keys.Count == 0 ? [] : await DigestsAsync(OfThese, Named(keys), ct).ConfigureAwait(false);
        private async Task<IReadOnlyList<(BlockKey Key, string Digest)>> DigestsAsync(string which, (string, object?)[] values, CancellationToken ct)
            => await ReadAsync($"SELECT name, version, encode(sha256(convert_to(definition::text, 'UTF8')), 'hex') FROM {t._flows}{which}",
                r => (new BlockKey(r.GetString(0), r.GetString(1)), r.GetString(2)), ct, values).ConfigureAwait(false);

        public async Task<IReadOnlyList<(BlockKey Key, string Json)>> TextsAsync(IReadOnlyCollection<BlockKey> keys, CancellationToken ct)
            => keys.Count == 0 ? [] : await ReadAsync($"SELECT name, version, definition::text FROM {t._flows}{OfThese}",
                r => (new BlockKey(r.GetString(0), r.GetString(1)), r.GetString(2)), ct, Named(keys)).ConfigureAwait(false);

        public async Task<IReadOnlyList<(BlockKey Key, BlockMarkRow Mark)>> MarksAsync(string? flow, CancellationToken ct)
            => await ReadAsync($"SELECT name, version, flow, flow_version, hash, withdrawn FROM {t._marks}{(flow is null ? "" : " WHERE name = @f")}",
                r => (new BlockKey(r.GetString(0), r.GetString(1)), new BlockMarkRow(r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5))), ct, One(flow)).ConfigureAwait(false);

        public async Task<IReadOnlyList<BlockKey>> WithdrawnAsync(string? flow, CancellationToken ct)
            => await ReadAsync($"SELECT name, version FROM {t._withdrawn}{(flow is null ? "" : " WHERE name = @f")}", r => new BlockKey(r.GetString(0), r.GetString(1)), ct, One(flow)).ConfigureAwait(false);

        public async Task<IReadOnlyList<(string Flow, BlockOpening Opening)>> OpeningsAsync(string? flow, CancellationToken ct)
            => await ReadAsync($"""
                SELECT flow, open, CASE WHEN NOT isfinite(since) OR since > clock_timestamp() THEN -86400 WHEN since < clock_timestamp() - interval '1 day' THEN 86400
                    ELSE extract(epoch FROM clock_timestamp() - since) END::float8, index_seq
                FROM {t._openings}{(flow is null ? "" : " WHERE flow = @f")}
                """, r => (r.GetString(0), new BlockOpening(r.GetBoolean(1), TimeSpan.FromSeconds(r.GetDouble(2)), r.GetInt64(3))), ct, One(flow)).ConfigureAwait(false);

        public async Task<bool> JustErasedAsync(string person, CancellationToken ct)
            => (await ReadAsync($"SELECT 1 FROM {t._erased} WHERE person_hash = @h AND erased_at > clock_timestamp() - @f", r => r.GetInt32(0), ct, ("h", BlockErased.HashOf(person)), ("f", BlockErased.For)).ConfigureAwait(false)).Count > 0;

        private const string OfThese = " WHERE (name, version) IN (SELECT * FROM unnest(@names, @versions))";
        private static (string, object?)[] One(string? flow) => flow is null ? [] : [("f", flow)];
        private static (string, object?)[] Named(IReadOnlyCollection<BlockKey> keys)
            => [("names", keys.Select(k => k.Flow).ToArray()), ("versions", keys.Select(k => k.Version).ToArray())];
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*\\z")]
    private static partial Regex SafeName();
}
